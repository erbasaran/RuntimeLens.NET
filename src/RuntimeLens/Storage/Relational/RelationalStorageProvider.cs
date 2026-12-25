#if NET8_0_OR_GREATER
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;
using RuntimeLens.Exporters;
using RuntimeLens.Tracing;

namespace RuntimeLens.Storage.Relational;

/// <summary>
/// Stores telemetry in a database server that several application instances can share. Queries, retention, and the catalog are
/// implemented once here; the providers contribute their SQL dialect and their fastest bulk insert.
/// </summary>
/// <remarks>
/// The schema is created on first use, not during startup, so an unreachable database never prevents the application from
/// starting. All access happens on background threads and is excluded from the recorded telemetry.
/// </remarks>
public abstract partial class RelationalStorageProvider :
    IRuntimeLensStore, ISpanRollupStore, IServiceLinkStore, IMetricNameStore, ITelemetryRollupStore, IRuntimeLensUserStore, INotificationConfigStore, ILeaseStore, IDisposable, IAsyncDisposable
{
    private const int InsertChunkSize = 1000;

    /// <summary>Rows are counted up to this number. Counting further would scan large tables on every page view.</summary>
    private const int MaxCountedRows = 100_000;

    private const int MaxLinkSpans = 20_000;
    private static readonly TimeSpan SchemaRetryDelay = TimeSpan.FromSeconds(5);
    private const int MaxCachedMetricScopes = 100;
    private static readonly TimeSpan MetricNameCacheLifetime = TimeSpan.FromMinutes(1);

    private readonly RelationalStorageOptions _options;
    private readonly SpanRollupBuffer _rollups = new();
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private readonly SemaphoreSlim _rollupLock = new(1, 1);
    private volatile bool _schemaReady;
    private volatile bool _disposed;
    private DateTime _nextSchemaAttemptUtc;
    private Exception? _schemaError;
    private readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, IReadOnlyList<string> Names)> _metricNames = new(StringComparer.OrdinalIgnoreCase);

    internal RelationalStorageProvider(RelationalStorageOptions options, SqlDialect dialect)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        Dialect = dialect;
    }

    /// <inheritdoc />
    public abstract string ProviderName { get; }

    internal SqlDialect Dialect { get; }

    internal int CommandTimeoutSeconds => _options.CommandTimeoutSeconds;

    internal abstract DbConnection CreateConnection();

    /// <summary>Serializes schema creation between application instances that start at the same time.</summary>
    internal abstract Task LockSchemaAsync(DbConnection connection, CancellationToken cancellationToken);

    internal abstract Task UnlockSchemaAsync(DbConnection connection, CancellationToken cancellationToken);

    /// <summary>Returns idempotent statements that create the schema, one command each.</summary>
    internal abstract IEnumerable<string> GetSchemaStatements();

    /// <summary>Returns <c>true</c> when a DDL statement failed only because the object exists already.</summary>
    internal virtual bool IsAlreadyExists(DbException exception) => false;

    /// <summary>Inserts rows in one round trip and skips rows whose key exists already.</summary>
    /// <returns>Whether all rows were inserted. <c>false</c> means that at least one existed already.</returns>
    internal abstract Task<bool> InsertAsync(DbConnection connection, DbTransaction transaction, SqlTable table, IReadOnlyList<object?[]> rows, CancellationToken cancellationToken);

    /// <summary>Returns the approximate number of rows and bytes of every table from the statistics of the server.</summary>
    internal abstract Task<Dictionary<string, (long Rows, long Bytes)>> ReadTableSizesAsync(DbConnection connection, CancellationToken cancellationToken);

    internal virtual void SetParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    /// <summary>Quoted or plain name of a table including its schema.</summary>
    internal virtual string TableName(SqlTable table) => (_options.Schema.Length > 0 ? _options.Schema + "." : string.Empty) + _options.TablePrefix + table.Name;

    internal string UnqualifiedName(string name) => _options.TablePrefix + name;

    /// <summary>
    /// Returns the DDL script of the schema, for environments in which the application login may not create tables.
    /// </summary>
    public string GetSchemaScript()
    {
        var script = new StringBuilder();
        foreach (var statement in GetSchemaStatements()) script.Append(statement.Trim()).AppendLine(ScriptTerminator).AppendLine();
        return script.ToString();
    }

    internal virtual string ScriptTerminator => ";";

    #region Connections and schema

    private async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_schemaReady) await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        var connection = CreateConnection();
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        await _schemaLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_schemaReady) return;
            if (_schemaError != null && DateTime.UtcNow < _nextSchemaAttemptUtc)
            {
                // Fail fast while the server is down instead of letting every caller wait for a connection timeout.
                throw new InvalidOperationException($"The {ProviderName} telemetry database is not available: {_schemaError.Message}", _schemaError);
            }

            try
            {
                await InitializeAsync(cancellationToken).ConfigureAwait(false);
                _schemaError = null;
                _schemaReady = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _schemaError = ex;
                _nextSchemaAttemptUtc = DateTime.UtcNow + SchemaRetryDelay;
                throw;
            }
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await LockSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        try
        {
            if (_options.AutoCreateSchema)
            {
                foreach (var statement in GetSchemaStatements())
                {
                    try
                    {
                        await ExecuteAsync(connection, null, statement, null, cancellationToken).ConfigureAwait(false);
                    }
                    catch (DbException ex) when (IsAlreadyExists(ex))
                    {
                        // Created by an earlier start
                    }
                }
            }

            if ((await ReadDocumentsAsync(connection, DocumentKinds.Dashboard, RuntimeLensJsonContext.Default.DashboardDefinition, cancellationToken).ConfigureAwait(false)).Count == 0)
            {
                foreach (var dashboard in TraceQueryEngine.CreateDefaultDashboards())
                {
                    await WriteDocumentAsync(connection, DocumentKinds.Dashboard, dashboard.Id, dashboard, RuntimeLensJsonContext.Default.DashboardDefinition, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await UnlockSchemaAsync(connection, CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal async Task<int> ExecuteAsync(DbConnection connection, DbTransaction? transaction, string sql, SqlFilter? filter, CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, sql, filter, transaction);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal DbCommand CreateCommand(DbConnection connection, string sql, SqlFilter? filter = null, DbTransaction? transaction = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = _options.CommandTimeoutSeconds;
        command.Transaction = transaction;
        if (filter != null)
        {
            foreach (var parameter in filter.Parameters) SetParameter(command, parameter.Key, parameter.Value);
        }
        return command;
    }

    #endregion

    #region Writes

    public ValueTask StoreAsync(TraceSnapshot snapshot, CancellationToken cancellationToken = default)
        => snapshot is null ? default : StoreTracesBatchAsync([snapshot], cancellationToken);

    public async ValueTask StoreTracesBatchAsync(IReadOnlyList<TraceSnapshot> snapshots, CancellationToken cancellationToken = default)
    {
        if (snapshots is null || snapshots.Count == 0) return;
        var valid = snapshots.Where(TelemetryNormalizer.TryPrepareForStorage).ToList();
        if (valid.Count == 0) return;

        // Spans of a repeated delivery are stored already and must not be counted again.
        foreach (var span in await WriteAsync(RelationalSchema.Traces, valid, ToRow, cancellationToken).ConfigureAwait(false)) _rollups.Add(span);
        await FlushRollupsAsync(force: false, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask StoreLogsBatchAsync(IReadOnlyList<LogRecord> logs, CancellationToken cancellationToken = default)
    {
        if (logs is { Count: > 0 }) await WriteAsync(RelationalSchema.Logs, logs.Where(static l => l is not null).ToList(), ToRow, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask StoreMetricsBatchAsync(IReadOnlyList<MetricPoint> metrics, CancellationToken cancellationToken = default)
    {
        if (metrics is { Count: > 0 }) await WriteAsync(RelationalSchema.Metrics, metrics.Where(static m => m is not null && !string.IsNullOrWhiteSpace(m.Name)).ToList(), ToRow, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask StoreRuntimeSnapshotsBatchAsync(IReadOnlyList<RuntimeMetricsSnapshot> snapshots, CancellationToken cancellationToken = default)
    {
        if (snapshots is { Count: > 0 }) await WriteAsync(RelationalSchema.RuntimeSnapshots, snapshots.Where(static s => s is not null).ToList(), ToRow, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stores items in one transaction. For spans, only those that did not exist before are returned.</summary>
    private async Task<IReadOnlyCollection<T>> WriteAsync<T>(SqlTable table, List<T> items, Func<T, object?[]> toRow, CancellationToken cancellationToken)
    {
        if (items.Count == 0) return items;
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();

        // A batch can contain the same key twice when an ingested batch was repeated by its sender.
        var added = new Dictionary<string, T>(items.Count, StringComparer.Ordinal);
        var rows = new List<object?[]>(items.Count);
        foreach (var item in items)
        {
            var row = toRow(item);
            if (added.TryAdd((string)row[table.KeyIndex]!, item)) rows.Add(row);
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        if (await TryInsertAllAsync(rows, commitPartial: table != RelationalSchema.Traces).ConfigureAwait(false)) return added.Values;

        // Repeated deliveries are rare, so the existing keys are only read after an insert has skipped a row.
        foreach (var key in await ReadExistingKeysAsync(connection, table, rows, cancellationToken).ConfigureAwait(false)) added.Remove(key);
        await TryInsertAllAsync(rows.Where(row => added.ContainsKey((string)row[table.KeyIndex]!)), commitPartial: true).ConfigureAwait(false);
        return added.Values;

        async Task<bool> TryInsertAllAsync(IEnumerable<object?[]> pending, bool commitPartial)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            foreach (var chunk in pending.Chunk(InsertChunkSize))
            {
                if (await InsertAsync(connection, transaction, table, chunk, cancellationToken).ConfigureAwait(false) || commitPartial) continue;
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
    }

    private async Task<List<string>> ReadExistingKeysAsync(DbConnection connection, SqlTable table, List<object?[]> rows, CancellationToken cancellationToken)
    {
        var existing = new List<string>();
        foreach (var chunk in rows.Chunk(Dialect.MaxParameters))
        {
            var filter = new SqlFilter(Dialect);
            filter.Add($"{table.Key} IN ({string.Join(", ", chunk.Select(row => filter.Bind(row[table.KeyIndex]!)))})");
            await using var command = CreateCommand(connection, $"SELECT {table.Key} FROM {TableName(table)}{filter.Sql}", filter);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) existing.Add(reader.GetString(0));
        }
        return existing;
    }

    /// <summary>Replaces rows by key within one transaction.</summary>
    private async Task ReplaceAsync(DbConnection connection, SqlTable table, IReadOnlyList<object?[]> rows, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var chunk in rows.Chunk(Math.Min(InsertChunkSize, Dialect.MaxParameters)))
        {
            var filter = new SqlFilter(Dialect);
            filter.Add($"{table.Key} IN ({string.Join(", ", chunk.Select(row => filter.Bind(row[table.KeyIndex]!)))})");
            await ExecuteAsync(connection, transaction, $"DELETE FROM {TableName(table)}{filter.Sql}", filter, cancellationToken).ConfigureAwait(false);
            await InsertAsync(connection, transaction, table, chunk, cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes changed rollups. Rows that cannot be written are kept for the next attempt, so a failure affects neither the spans that
    /// have just been stored nor the query that asked for current numbers.
    /// </summary>
    private async Task FlushRollupsAsync(bool force, CancellationToken cancellationToken)
    {
        // Rows are taken and written under one lock. Otherwise a slower flush could overwrite the numbers of a later one.
        await _rollupLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_rollups.TryTake(DateTime.UtcNow, force, out var rows)) return;
            try
            {
                await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
                await ReplaceAsync(connection, RelationalSchema.Rollups, rows.Select(ToRow).ToList(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _rollups.Restore(rows);
                if (ex is OperationCanceledException) throw;
            }
        }
        finally
        {
            _rollupLock.Release();
        }
    }

    private object?[] ToRow(TraceSnapshot s) => Row(RelationalSchema.Traces,
        string.IsNullOrEmpty(s.SpanId) ? s.TraceId : s.SpanId, s.TraceId, s.ParentSpanId, s.ServiceName, s.Environment, s.InstanceId, s.OperationName, s.Category, s.Endpoint,
        s.HttpStatusCode, s.StartTimestampUtc, s.DurationMs, s.MemoryAllocatedBytes, s.IsError() ? 1 : 0, s.Exception?.Message,
        PayloadCodec.BuildSearchText(s, Dialect.MaxTextLength), (int)s.Kind, s.IsEntrySpan() ? 1 : 0, s.Dependency?.System, s.Dependency?.Target,
        Encode(s, RuntimeLensJsonContext.Default.TraceSnapshot));

    private object?[] ToRow(LogRecord l) => Row(RelationalSchema.Logs,
        IdOrNew(l.Id), l.TimestampUtc, (int)l.Severity, l.Category, l.ServiceName, l.Environment, l.InstanceId, l.TraceId, l.CorrelationId, l.Endpoint, l.Message,
        l.Exception != null || l.Severity >= LogSeverity.Error ? 1 : 0, l.Exception?.Type, l.Exception?.Message, PayloadCodec.BuildSearchText(l, Dialect.MaxTextLength),
        Encode(l, RuntimeLensJsonContext.Default.LogRecord));

    private object?[] ToRow(MetricPoint m) => Row(RelationalSchema.Metrics,
        IdOrNew(m.Id), m.TimestampUtc, m.Name, m.ServiceName, m.Environment, m.InstanceId, Encode(m, RuntimeLensJsonContext.Default.MetricPoint));

    private object?[] ToRow(RuntimeMetricsSnapshot r) => Row(RelationalSchema.RuntimeSnapshots,
        IdOrNew(r.Id), r.TimestampUtc, r.ServiceName, r.Environment, r.InstanceId, Encode(r, RuntimeLensJsonContext.Default.RuntimeMetricsSnapshot));

    private object?[] ToRow(DiagnosticAlert a) => Row(RelationalSchema.Alerts,
        a.Id, a.TimestampUtc, a.RuleId, (int)a.Severity, (int)a.State, a.ServiceName, a.Environment, a.InstanceId, Encode(a, RuntimeLensJsonContext.Default.DiagnosticAlert));

    private object?[] ToRow(SpanRollup r) => Row(RelationalSchema.Rollups,
        r.Id, r.ResolutionSeconds, r.BucketUtc, r.ServiceName, r.Environment, r.InstanceId, r.IsEntry ? 1 : 0, (int)r.Kind, r.Category, r.Name,
        r.DependencyType, r.DependencySystem, r.DependencyTarget, r.DependencyName, r.StatusCode, r.ErrorType, r.Count, r.ErrorCount, r.SumDurationMs, r.MaxDurationMs,
        r.SumMemoryBytes, Encoding.ASCII.GetBytes(r.Histogram.Encode()));

    private object?[] ToRow(DashboardAuditEntry e) => Row(RelationalSchema.Audit,
        e.Id, e.TimestampUtc, e.Username, e.Role, e.Action, e.Target, e.Details, e.IpAddress, e.Success ? 1 : 0);

    /// <summary>Converts values to the column types: cleans and limits text, normalizes timestamps, and maps missing text to NULL.</summary>
    private object?[] Row(SqlTable table, params object?[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            var column = table.Columns[i];
            values[i] = column.Type switch
            {
                SqlColumnType.Id or SqlColumnType.Text => SqlText.Clean(values[i] as string, Math.Min(column.Length, Dialect.MaxTextLength)) is { Length: > 0 } text ? text : column.Nullable ? null : "-",
                SqlColumnType.Timestamp => Dialect.Timestamp((DateTime)values[i]!),
                SqlColumnType.Double => (double)values[i]! is var number && double.IsFinite(number) ? number : 0.0,
                _ => values[i]
            };
        }
        return values;
    }

    private byte[] Encode<T>(T value, JsonTypeInfo<T> typeInfo) => PayloadCodec.Encode(value, typeInfo, _options.EnablePayloadCompression);

    private static string IdOrNew(string? id) => string.IsNullOrEmpty(id) ? TelemetryId.New() : id;

    #endregion

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        try
        {
            if (_schemaReady)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();
                await FlushRollupsAsync(force: true, timeout.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // The database is no longer reachable: shutdown must continue.
        }
        _disposed = true;
        await DisposeProviderAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    public void Dispose() => Task.Run(async () => await DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();

    internal virtual ValueTask DisposeProviderAsync() => default;
}
#endif
