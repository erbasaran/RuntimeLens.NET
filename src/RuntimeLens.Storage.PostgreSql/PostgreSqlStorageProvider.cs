using System.Data.Common;
using Npgsql;
using RuntimeLens.Storage.Relational;

namespace RuntimeLens.Storage.PostgreSql;

/// <summary>
/// Options of the PostgreSQL storage provider.
/// </summary>
public sealed class PostgreSqlStorageOptions : RelationalStorageOptions
{
    /// <summary>
    /// Existing data source to use instead of <see cref="RelationalStorageOptions.ConnectionString"/>, for example one that is
    /// configured with periodic passwords or custom certificates. The provider does not dispose it.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; set; }
}

/// <summary>
/// Stores telemetry in PostgreSQL 12 or later and compatible databases. Batches are written in one round trip with array
/// parameters.
/// </summary>
public sealed class PostgreSqlStorageProvider : RelationalStorageProvider
{
    private const long SchemaLockKey = 0x52_4C_45_4E_53; // "RLENS"

    private readonly PostgreSqlStorageOptions _options;
    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;

    public PostgreSqlStorageProvider(PostgreSqlStorageOptions options)
        : base(options, PostgreSqlDialect.Instance)
    {
        _options = options;
        if (options.DataSource != null)
        {
            _dataSource = options.DataSource;
            return;
        }

        if (string.IsNullOrWhiteSpace(options.ConnectionString)) throw new ArgumentException("A PostgreSQL connection string or data source is required.", nameof(options));
        _dataSource = new NpgsqlSlimDataSourceBuilder(options.ConnectionString) { Name = "RuntimeLens" }.EnableArrays().EnableTransportSecurity().EnableIntegratedSecurity().Build();
        _ownsDataSource = true;
    }

    public PostgreSqlStorageProvider(string connectionString)
        : this(new PostgreSqlStorageOptions { ConnectionString = connectionString })
    {
    }

    /// <inheritdoc />
    public override string ProviderName => "PostgreSQL";

    internal override DbConnection CreateConnection() => _dataSource.CreateConnection();

    internal override async Task LockSchemaAsync(DbConnection connection, CancellationToken cancellationToken)
        => await ExecuteAsync(connection, null, $"SELECT pg_advisory_lock({SchemaLockKey})", null, cancellationToken).ConfigureAwait(false);

    internal override async Task UnlockSchemaAsync(DbConnection connection, CancellationToken cancellationToken)
        => await ExecuteAsync(connection, null, $"SELECT pg_advisory_unlock({SchemaLockKey})", null, cancellationToken).ConfigureAwait(false);

    internal override IEnumerable<string> GetSchemaStatements()
    {
        if (_options.Schema.Length > 0) yield return $"CREATE SCHEMA IF NOT EXISTS {_options.Schema}";

        foreach (var table in RelationalSchema.All)
        {
            var columns = table.Columns.Select(c => $"    {c.Name} {Dialect.ColumnType(c.Type, c.Length)}{(c.Name == table.Key ? " PRIMARY KEY" : c.Nullable ? string.Empty : " NOT NULL")}");
            yield return $"CREATE TABLE IF NOT EXISTS {TableName(table)} (\n{string.Join(",\n", columns)}\n)";

            // Payloads are compressed already. Compressing them again only costs CPU time.
            if (table.Columns.Any(static c => c.Name == "payload_json")) yield return $"ALTER TABLE {TableName(table)} ALTER COLUMN payload_json SET STORAGE EXTERNAL";

            foreach (var index in table.Indexes)
            {
                var keys = index.TextColumn is null ? index.Columns : [$"lower({index.TextColumn})", .. index.Columns];
                yield return $"CREATE INDEX IF NOT EXISTS {UnqualifiedName("ix_" + index.Name)} ON {TableName(table)} ({string.Join(", ", keys)})";
            }
        }
    }

    // CREATE ... IF NOT EXISTS can still fail when another session creates the object at the same moment.
    internal override bool IsAlreadyExists(DbException exception)
        => exception.SqlState is PostgresErrorCodes.DuplicateTable or PostgresErrorCodes.DuplicateObject or PostgresErrorCodes.DuplicateSchema or PostgresErrorCodes.UniqueViolation;

    internal override async Task<bool> InsertAsync(DbConnection connection, DbTransaction transaction, SqlTable table, IReadOnlyList<object?[]> rows, CancellationToken cancellationToken)
    {
        var columns = table.Columns;
        await using var command = CreateCommand(
            connection,
            $"""
            INSERT INTO {TableName(table)} ({string.Join(", ", columns.Select(static c => c.Name))})
            SELECT * FROM unnest({string.Join(", ", columns.Select((c, i) => $"@c{i}::{Dialect.ColumnType(c.Type, c.Length)}[]"))})
            ON CONFLICT ({table.Key}) DO NOTHING
            """,
            transaction: transaction);

        for (var i = 0; i < columns.Length; i++) command.Parameters.Add(CreateArray("c" + i, columns[i], rows, i));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == rows.Count;
    }

    private static NpgsqlParameter CreateArray(string name, SqlColumn column, IReadOnlyList<object?[]> rows, int index)
    {
        return column.Type switch
        {
            SqlColumnType.Integer when column.Nullable => Parameter(static v => (int?)v),
            SqlColumnType.Integer => Parameter(static v => (int)v!),
            SqlColumnType.BigInteger => Parameter(static v => (long)v!),
            SqlColumnType.Double => Parameter(static v => (double)v!),
            SqlColumnType.Timestamp => Parameter(static v => (DateTime)v!),
            SqlColumnType.Binary => Parameter(static v => (byte[])v!),
            _ => Parameter(static v => (string?)v)
        };

        NpgsqlParameter Parameter<T>(Func<object?, T> convert)
        {
            var values = new T[rows.Count];
            for (var i = 0; i < values.Length; i++) values[i] = convert(rows[i][index]);
            return new NpgsqlParameter<T[]>(name, values);
        }
    }

    internal override async Task<Dictionary<string, (long Rows, long Bytes)>> ReadTableSizesAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        // Live tuple statistics are maintained continuously, whereas reltuples only changes when the table is analyzed.
        await using var command = CreateCommand(connection, $"""
            SELECT relname, GREATEST(n_live_tup, 0), pg_total_relation_size(relid)
            FROM pg_stat_user_tables
            WHERE schemaname = {(_options.Schema.Length > 0 ? "@schema" : "current_schema()")} AND relname LIKE @prefix
            """);
        if (_options.Schema.Length > 0) SetParameter(command, "schema", _options.Schema.ToLowerInvariant());
        SetParameter(command, "prefix", Dialect.ContainsPattern(_options.TablePrefix.ToLowerInvariant()).Substring(1));

        var result = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) result[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2));
        return result;
    }

    internal override ValueTask DisposeProviderAsync() => _ownsDataSource ? _dataSource.DisposeAsync() : default;
}
