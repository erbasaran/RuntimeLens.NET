using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using RuntimeLens.Storage.Relational;

namespace RuntimeLens.Storage.SqlServer;

/// <summary>
/// Options of the SQL Server storage provider.
/// </summary>
public sealed class SqlServerStorageOptions : RelationalStorageOptions
{
}

/// <summary>
/// Stores telemetry in SQL Server 2016 or later and Azure SQL. Batches are written with the bulk copy protocol, and rows are
/// clustered by time so that inserts append and time ranges are read sequentially.
/// </summary>
public sealed class SqlServerStorageProvider : RelationalStorageProvider
{
    /// <summary>"Duplicate key was ignored."</summary>
    private const int DuplicateKeyIgnored = 3604;

    private readonly SqlServerStorageOptions _options;
    private readonly string _connectionString;
    private readonly string _schema;

    public SqlServerStorageProvider(SqlServerStorageOptions options)
        : base(options, SqlServerDialect.Instance)
    {
        if (string.IsNullOrWhiteSpace(options.ConnectionString)) throw new ArgumentException("A SQL Server connection string is required.", nameof(options));
        _options = options;
        _schema = options.Schema.Length > 0 ? options.Schema : "dbo";

        var builder = new SqlConnectionStringBuilder(options.ConnectionString);
        // A separate application name gives telemetry its own connection pool, apart from the connections of the application.
        if (!builder.ShouldSerialize("Application Name")) builder.ApplicationName = "RuntimeLens";
        builder.Enlist = false;
        _connectionString = builder.ConnectionString;
    }

    public SqlServerStorageProvider(string connectionString)
        : this(new SqlServerStorageOptions { ConnectionString = connectionString })
    {
    }

    /// <inheritdoc />
    public override string ProviderName => "SQL Server";

    internal override DbConnection CreateConnection() => new SqlConnection(_connectionString);

    internal override string TableName(SqlTable table) => $"[{_schema}].[{UnqualifiedName(table.Name)}]";

    internal override string ScriptTerminator => "\nGO";

    internal override async Task LockSchemaAsync(DbConnection connection, CancellationToken cancellationToken)
        => await ExecuteAsync(connection, null, "EXEC sp_getapplock @Resource = N'RuntimeLens.Schema', @LockMode = N'Exclusive', @LockOwner = N'Session', @LockTimeout = 30000", null, cancellationToken).ConfigureAwait(false);

    internal override async Task UnlockSchemaAsync(DbConnection connection, CancellationToken cancellationToken)
        => await ExecuteAsync(connection, null, "EXEC sp_releaseapplock @Resource = N'RuntimeLens.Schema', @LockOwner = N'Session'", null, cancellationToken).ConfigureAwait(false);

    internal override IEnumerable<string> GetSchemaStatements()
    {
        if (_schema != "dbo") yield return $"IF SCHEMA_ID(N'{_schema}') IS NULL EXEC(N'CREATE SCHEMA [{_schema}]')";

        foreach (var table in RelationalSchema.All)
        {
            var name = UnqualifiedName(table.Name);
            var columns = table.Columns.Select(c => $"    [{c.Name}] {Dialect.ColumnType(c.Type, c.Length)} {(c.Nullable ? "NULL" : "NOT NULL")}");
            // Repeated rows are skipped instead of failing the batch.
            var key = $"    CONSTRAINT [pk_{name}] PRIMARY KEY {(table.TimeColumn is null ? "CLUSTERED" : "NONCLUSTERED")} ([{table.Key}]) WITH (IGNORE_DUP_KEY = ON)";
            yield return $"IF OBJECT_ID(N'{TableName(table)}', N'U') IS NULL\nCREATE TABLE {TableName(table)} (\n{string.Join(",\n", columns)},\n{key}\n)";

            foreach (var index in table.Indexes)
            {
                string[] keys = index.TextColumn is null ? index.Columns : [index.TextColumn, .. index.Columns];
                var indexName = "ix_" + UnqualifiedName(index.Name);
                var clustered = keys.Length == 1 && keys[0] == table.TimeColumn ? "CLUSTERED " : string.Empty;
                yield return $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{indexName}' AND object_id = OBJECT_ID(N'{TableName(table)}'))\nCREATE {clustered}INDEX [{indexName}] ON {TableName(table)} ({string.Join(", ", keys.Select(static k => $"[{k}]"))})";
            }
        }
    }

    // 2714: object exists, 1913: index exists. Both occur when another instance does not use the application lock.
    internal override bool IsAlreadyExists(DbException exception) => exception is SqlException { Number: 2714 or 1913 or 2759 };

    internal override void SetParameter(DbCommand command, string name, object value)
    {
        var parameter = value switch
        {
            // The default mapping rounds to 1/300 s, which would exclude rows at the edge of a range.
            DateTime => new SqlParameter("@" + name, SqlDbType.DateTime2) { Value = value },
            // A constant length lets the server reuse one plan for all values.
            string text => new SqlParameter("@" + name, SqlDbType.NVarChar, text.Length <= 400 ? 400 : 4000) { Value = value },
            _ => new SqlParameter("@" + name, value)
        };
        command.Parameters.Add(parameter);
    }

    internal override async Task<bool> InsertAsync(DbConnection connection, DbTransaction transaction, SqlTable table, IReadOnlyList<object?[]> rows, CancellationToken cancellationToken)
    {
        using var data = new DataTable();
        foreach (var column in table.Columns) data.Columns.Add(CreateColumn(column));
        foreach (var row in rows) data.Rows.Add(row);

        var complete = true;
        void OnMessage(object sender, SqlInfoMessageEventArgs args) => complete &= !args.Errors.Cast<SqlError>().Any(static e => e.Number == DuplicateKeyIgnored);

        var target = (SqlConnection)connection;
        using var bulk = new SqlBulkCopy(target, SqlBulkCopyOptions.Default, (SqlTransaction)transaction)
        {
            DestinationTableName = TableName(table),
            BulkCopyTimeout = CommandTimeoutSeconds
        };
        foreach (var column in table.Columns) bulk.ColumnMappings.Add(column.Name, column.Name);
        target.InfoMessage += OnMessage;
        try
        {
            await bulk.WriteToServerAsync(data, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            target.InfoMessage -= OnMessage;
        }
        return complete;
    }

    private static DataColumn CreateColumn(SqlColumn column) => column.Type switch
    {
        SqlColumnType.Integer => new DataColumn(column.Name, typeof(int)),
        SqlColumnType.BigInteger => new DataColumn(column.Name, typeof(long)),
        SqlColumnType.Double => new DataColumn(column.Name, typeof(double)),
        SqlColumnType.Timestamp => new DataColumn(column.Name, typeof(DateTime)),
        SqlColumnType.Binary => new DataColumn(column.Name, typeof(byte[])),
        _ => new DataColumn(column.Name, typeof(string))
    };

    internal override async Task<Dictionary<string, (long Rows, long Bytes)>> ReadTableSizesAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, """
            SELECT t.name, SUM(CASE WHEN p.index_id IN (0, 1) AND a.type = 1 THEN p.rows ELSE 0 END), SUM(a.total_pages) * 8192
            FROM sys.tables t
            JOIN sys.partitions p ON p.object_id = t.object_id
            JOIN sys.allocation_units a ON a.container_id = CASE WHEN a.type = 2 THEN p.partition_id ELSE p.hobt_id END
            WHERE t.schema_id = SCHEMA_ID(@schema)
            GROUP BY t.name
            """);
        SetParameter(command, "schema", _schema);

        var result = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            if (name.StartsWith(_options.TablePrefix, StringComparison.OrdinalIgnoreCase)) result[name] = (reader.GetInt64(1), reader.GetInt64(2));
        }
        return result;
    }
}
