using System.Data.Common;
using Oracle.ManagedDataAccess.Client;
using RuntimeLens.Storage.Relational;

namespace RuntimeLens.Storage.Oracle;

/// <summary>
/// Options of the Oracle storage provider.
/// </summary>
public sealed class OracleStorageOptions : RelationalStorageOptions
{
}

/// <summary>
/// Stores telemetry in Oracle Database 12.2 or later. Batches are written in one round trip with array binding.
/// </summary>
public sealed class OracleStorageProvider : RelationalStorageProvider
{
    private readonly OracleStorageOptions _options;

    public OracleStorageProvider(OracleStorageOptions options)
        : base(options, OracleDialect.Instance)
    {
        if (string.IsNullOrWhiteSpace(options.ConnectionString)) throw new ArgumentException("An Oracle connection string is required.", nameof(options));
        _options = options;
    }

    public OracleStorageProvider(string connectionString)
        : this(new OracleStorageOptions { ConnectionString = connectionString })
    {
    }

    /// <inheritdoc />
    public override string ProviderName => "Oracle";

    internal override DbConnection CreateConnection() => new OracleConnection(_options.ConnectionString);

    // DDL commits implicitly and DBMS_LOCK needs an extra grant, so concurrent creation is resolved by ignoring ORA-00955.
    internal override Task LockSchemaAsync(DbConnection connection, CancellationToken cancellationToken) => Task.CompletedTask;

    internal override Task UnlockSchemaAsync(DbConnection connection, CancellationToken cancellationToken) => Task.CompletedTask;

    internal override IEnumerable<string> GetSchemaStatements()
    {
        foreach (var table in RelationalSchema.All)
        {
            var columns = table.Columns.Select(c => $"    {c.Name} {Dialect.ColumnType(c.Type, c.Length)}{(c.Name == table.Key ? " PRIMARY KEY" : c.Nullable ? string.Empty : " NOT NULL")}");
            yield return $"CREATE TABLE {TableName(table)} (\n{string.Join(",\n", columns)}\n)";

            foreach (var index in table.Indexes)
            {
                string[] keys = index.TextColumn is null ? index.Columns : [$"LOWER({index.TextColumn})", .. index.Columns];
                var schema = _options.Schema.Length > 0 ? _options.Schema + "." : string.Empty;
                yield return $"CREATE INDEX {schema}{UnqualifiedName("ix_" + index.Name)} ON {TableName(table)} ({string.Join(", ", keys)})";
            }
        }
    }

    // ORA-00955: name is already used by an existing object. ORA-01408: such column list is already indexed.
    internal override bool IsAlreadyExists(DbException exception) => exception is OracleException { Number: 955 or 1408 };

    internal override void SetParameter(DbCommand command, string name, object value)
    {
        var parameters = ((OracleCommand)command).Parameters;
        ((OracleCommand)command).BindByName = true;
        if (value is DateTime) parameters.Add(new OracleParameter(name, OracleDbType.TimeStamp) { Value = value });
        else parameters.Add(new OracleParameter(name, value));
    }

    internal override async Task<bool> InsertAsync(DbConnection connection, DbTransaction transaction, SqlTable table, IReadOnlyList<object?[]> rows, CancellationToken cancellationToken)
    {
        var columns = table.Columns;
        await using var command = (OracleCommand)CreateCommand(
            connection,
            $"""
            INSERT /*+ IGNORE_ROW_ON_DUPKEY_INDEX({UnqualifiedName(table.Name)}({table.Key})) */
            INTO {TableName(table)} ({string.Join(", ", columns.Select(static c => c.Name))})
            VALUES ({string.Join(", ", columns.Select(static (_, i) => ":c" + i))})
            """,
            transaction: transaction);
        command.BindByName = true;
        command.ArrayBindCount = rows.Count;

        for (var i = 0; i < columns.Length; i++)
        {
            var values = new object[rows.Count];
            for (var row = 0; row < values.Length; row++) values[row] = rows[row][i] ?? DBNull.Value;
            command.Parameters.Add(new OracleParameter("c" + i, GetDbType(columns[i].Type)) { Value = values });
        }
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == rows.Count;
    }

    private static OracleDbType GetDbType(SqlColumnType type) => type switch
    {
        SqlColumnType.Integer => OracleDbType.Int32,
        SqlColumnType.BigInteger => OracleDbType.Int64,
        SqlColumnType.Double => OracleDbType.BinaryDouble,
        SqlColumnType.Timestamp => OracleDbType.TimeStamp,
        SqlColumnType.Binary => OracleDbType.Blob,
        _ => OracleDbType.Varchar2
    };

    internal override async Task<Dictionary<string, (long Rows, long Bytes)>> ReadTableSizesAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        // Optimizer statistics are refreshed by the nightly maintenance window, which is sufficient for a capacity overview.
        await using var command = (OracleCommand)CreateCommand(connection, """
            SELECT table_name, NVL(num_rows, 0), NVL(num_rows, 0) * NVL(avg_row_len, 0)
            FROM all_tables
            WHERE owner = NVL(:owner, SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA'))
            """);
        command.BindByName = true;
        command.Parameters.Add(new OracleParameter("owner", OracleDbType.Varchar2) { Value = _options.Schema.Length > 0 ? _options.Schema.ToUpperInvariant() : DBNull.Value });

        var result = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            if (name.StartsWith(_options.TablePrefix, StringComparison.OrdinalIgnoreCase)) result[name] = (Convert.ToInt64(reader.GetValue(1)), Convert.ToInt64(reader.GetValue(2)));
        }
        return result;
    }
}
