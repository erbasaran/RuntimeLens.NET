using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Data.Sqlite;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;
using RuntimeLens.Exporters;
using RuntimeLens.Storage.Relational;
using RuntimeLens.Utils;
using SQLitePCL;

namespace RuntimeLens.Storage.SQLite;

/// <summary>
/// Embedded SQLite storage provider designed for sustained high-throughput workloads retained for up to a year:
/// <list type="bullet">
/// <item>Daily partitions, so that expired days are removed by deleting a file instead of rows.</item>
/// <item>WAL mode, memory-mapped I/O, and prepared, transactional batch inserts.</item>
/// <item>GZip payload compression.</item>
/// <item>Multi-resolution span rollups with mergeable latency histograms, so that dashboards never scan individual spans.</item>
/// <item>Disk budget enforcement without VACUUM stalls.</item>
/// </list>
/// </summary>
public sealed partial class SqliteStorageProvider :
    IRuntimeLensStore, ITelemetryRollupStore, ISpanRollupStore, IServiceLinkStore, IMetricNameStore, IRuntimeLensUserStore, INotificationConfigStore, IDisposable
{
    /// <summary>Files with random ids as the first index column. They are read and written until they expire, but never created.</summary>
    private const int LegacyTelemetrySchemaVersion = 2;
    private const int TelemetrySchemaVersion = 3;
    private const string DayFormat = "yyyy-MM-dd";

    /// <summary>
    /// Shorter slots keep inserts fast at higher rates, longer ones make lookups by id cheaper. Ten seconds hold 100,000 rows at
    /// 10,000 rows per second, and a lookup of all slots of a day takes about ten milliseconds.
    /// </summary>
    private static readonly TimeSpan SlotLength = TimeSpan.FromSeconds(10);
    private static readonly int LastSlot = (int)(TimeSpan.TicksPerDay / SlotLength.Ticks) - 1;

    /// <summary>
    /// Pages of 4 KB collected in the write-ahead log before they are copied to the database file. Pages changed by many
    /// transactions are then copied once, which matters most for index pages.
    /// </summary>
    private const int CheckpointPages = 8000;

    private static int s_batteriesInitialized;

    private readonly SqliteStorageOptions _options;
    private readonly string _metaFilePath;
    private readonly string _metaConnectionString;
    private readonly string _partitionDir;
    private readonly string _partitionBaseName;
    private readonly string _partitionExt;
    private readonly bool _partitioned;

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SpanRollupBuffer _rollups = new();
    private readonly ConcurrentDictionary<string, PartitionEntry> _partitions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _traceDayCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Telemetry tables inside the primary file: all data when partitioning is off, otherwise data from before it was enabled.</summary>
    private readonly PartitionEntry _primaryTelemetry;

    /// <summary>Keeps in-memory databases alive between pooled connections.</summary>
    private readonly SqliteConnection? _keepAlive;
    private volatile bool _hasLegacyMetaTelemetry;
    private volatile bool _disposed;

    private sealed class PartitionEntry
    {
        public string DayKey { get; set; } = string.Empty;
        public DateTime DayUtc { get; set; }
        public string FilePath { get; set; } = string.Empty;
        public string ConnectionString { get; set; } = string.Empty;
        /// <summary>The id indexes start with the time slot. Known once the schema is initialized.</summary>
        public bool HasTimeSlots { get; set; }
        public volatile bool SchemaInitialized;
    }

    public string ProviderName => "SQLite";

    public SqliteStorageProvider(SqliteStorageOptions? options = null)
    {
        if (Interlocked.Exchange(ref s_batteriesInitialized, 1) == 0)
        {
            Batteries_V2.Init();
        }

        _options = options ?? new SqliteStorageOptions();
        _metaFilePath = !string.IsNullOrWhiteSpace(_options.FilePath) ? _options.FilePath : "runtimelens.db";

        var isMemoryPath = _metaFilePath.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
            || _metaFilePath.IndexOf("mode=memory", StringComparison.OrdinalIgnoreCase) >= 0;

        _partitioned = _options.EnableTimePartitioning && !isMemoryPath;

        var dir = isMemoryPath ? null : Path.GetDirectoryName(_metaFilePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _partitionDir = !string.IsNullOrEmpty(dir) ? dir! : Directory.GetCurrentDirectory();
        _partitionBaseName = Path.GetFileNameWithoutExtension(_metaFilePath);
        _partitionExt = Path.GetExtension(_metaFilePath);
        if (string.IsNullOrEmpty(_partitionExt)) _partitionExt = ".db";

        _metaConnectionString = isMemoryPath ? BuildMemoryConnectionString(_metaFilePath) : BuildConnectionString(_metaFilePath);
        _primaryTelemetry = new PartitionEntry { FilePath = _metaFilePath, ConnectionString = _metaConnectionString };
        if (isMemoryPath)
        {
            _keepAlive = new SqliteConnection(_metaConnectionString);
            _keepAlive.Open();
        }

        InitializeMetaSchema();

        if (_partitioned)
        {
            DiscoverExistingPartitions();
        }
    }

    public SqliteStorageProvider(string filePath)
        : this(new SqliteStorageOptions { FilePath = filePath })
    {
    }

    private string BuildConnectionString(string filePath) => new SqliteConnectionStringBuilder
    {
        DataSource = filePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        // Shared-cache mode uses table-level locks that defeat WAL concurrency, so every connection keeps a private cache.
        Cache = SqliteCacheMode.Default,
        DefaultTimeout = Math.Max(5, _options.BusyTimeoutMs / 1000)
    }.ToString();

    private static string BuildMemoryConnectionString(string filePath)
        => filePath.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
            ? new SqliteConnectionStringBuilder { DataSource = "runtimelens-" + Guid.NewGuid().ToString("N"), Mode = SqliteOpenMode.Memory, Cache = SqliteCacheMode.Shared }.ToString()
            : new SqliteConnectionStringBuilder { DataSource = filePath, Cache = SqliteCacheMode.Shared }.ToString();

    private SqliteConnection OpenConnection(string connectionString)
    {
        var conn = new SqliteConnection(connectionString);
        try
        {
            conn.Open();

            // These settings are per connection and are not stored in the database file.
            using var pragma = conn.CreateCommand();
            pragma.CommandText = string.Format(
                CultureInfo.InvariantCulture,
                "PRAGMA busy_timeout = {0}; PRAGMA synchronous = NORMAL; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -{1}; PRAGMA mmap_size = {2}; PRAGMA wal_autocheckpoint = {3};",
                Math.Max(1000, _options.BusyTimeoutMs), Math.Max(1024, _options.CacheSizeKb), Math.Max(0, _options.MmapSizeBytes), CheckpointPages);
            pragma.ExecuteNonQuery();
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private SqliteConnection OpenMetaConnection() => OpenConnection(_metaConnectionString);

    private void ApplyDatabasePragmas(SqliteConnection conn)
    {
        // auto_vacuum only takes effect before the first table is created and before switching to WAL.
        Execute(conn, _options.EnableWalMode
            ? "PRAGMA auto_vacuum = INCREMENTAL; PRAGMA journal_mode = WAL;"
            : "PRAGMA auto_vacuum = INCREMENTAL;");
    }

    private static void Execute(SqliteConnection conn, string sql, SqliteTransaction? transaction = null)
    {
        using var cmd = conn.CreateCommand();
        if (transaction != null) cmd.Transaction = transaction;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long ScalarLong(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static bool TableExists(SqliteConnection conn, string table)
        => ScalarLong(conn, $"SELECT COUNT(1) FROM sqlite_master WHERE type = 'table' AND name = '{table}';") > 0;

    private void InitializeMetaSchema()
    {
        using var conn = OpenMetaConnection();
        ApplyDatabasePragmas(conn);
        Execute(conn, MetaSchemaSql);
        EnsureUserServiceColumns(conn);
        EnsureColumnExists(conn, "alert_history", "environment", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnExists(conn, "alert_history", "instance_id", "TEXT NOT NULL DEFAULT ''");
        UpgradeHourlyRollups(conn);

        if (_partitioned && TableExists(conn, "traces"))
        {
            // The file was created before partitioning was enabled: keep serving its telemetry until it expires.
            _hasLegacyMetaTelemetry = ScalarLong(conn,
                "SELECT EXISTS(SELECT 1 FROM traces) + EXISTS(SELECT 1 FROM logs) + EXISTS(SELECT 1 FROM metrics) + EXISTS(SELECT 1 FROM runtime_snapshots);") > 0;
        }

        if (ScalarLong(conn, "SELECT COUNT(1) FROM dashboards;") == 0)
        {
            using var tx = conn.BeginTransaction();
            foreach (var dash in TraceQueryEngine.CreateDefaultDashboards())
            {
                UpsertDashboardInternal(conn, tx, dash);
            }
            tx.Commit();
        }
    }

    /// <summary>Converts the hourly rollups of RuntimeLens 2.0 into span rollups once.</summary>
    private static void UpgradeHourlyRollups(SqliteConnection conn)
    {
        if (!TableExists(conn, "rollup_hourly")) return;

        var hourly = new List<HourlyTelemetryRollup>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
SELECT bucket_hour_utc, service_name, environment, instance_id, category, endpoint, request_count, error_count, slow_count,
       sum_duration_ms, max_duration_ms, sum_memory_bytes, s2xx, s3xx, s4xx, s5xx
FROM rollup_hourly;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                hourly.Add(new HourlyTelemetryRollup
                {
                    BucketHourUtc = ParseUtc(reader.GetString(0)),
                    ServiceName = reader.GetString(1),
                    Environment = reader.GetString(2),
                    InstanceId = reader.GetString(3),
                    Category = reader.GetString(4),
                    Endpoint = reader.GetString(5),
                    RequestCount = reader.GetInt64(6),
                    ErrorCount = reader.GetInt64(7),
                    SlowCount = reader.GetInt64(8),
                    SumDurationMs = reader.GetDouble(9),
                    MaxDurationMs = reader.GetDouble(10),
                    SumMemoryBytes = reader.GetInt64(11),
                    Status2xx = reader.GetInt64(12),
                    Status3xx = reader.GetInt64(13),
                    Status4xx = reader.GetInt64(14),
                    Status5xx = reader.GetInt64(15)
                });
            }
        }

        using var tx = conn.BeginTransaction();
        WriteRollups(conn, hourly.SelectMany(HourlyRollupConverter.FromHourly));
        Execute(conn, "DROP TABLE rollup_hourly;", tx);
        tx.Commit();
    }

    /// <summary>
    /// Creates or upgrades telemetry tables. Partitions written by earlier versions are upgraded the first time they are opened.
    /// </summary>
    /// <returns>Whether the id indexes of the file start with a time slot.</returns>
    private static bool EnsureTelemetrySchema(SqliteConnection conn)
    {
        if (IsCurrent(out var hasTimeSlots)) return hasTimeSlots;

        // All or nothing: a process that is stopped halfway must not leave tables that look like those of an earlier version.
        // The transaction starts with the write lock, so another process with the same file waits and then finds the finished schema.
        using var tx = conn.BeginTransaction(deferred: false);
        if (IsCurrent(out hasTimeSlots)) return hasTimeSlots;

        var isUpgrade = TableExists(conn, "traces");
        Execute(conn, TelemetryTablesSql);
        if (isUpgrade)
        {
            EnsureColumnExists(conn, "traces", "search_text", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "logs", "search_text", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "traces", "kind", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "traces", "is_entry", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "traces", "dependency_system", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "traces", "dependency_target", "TEXT NOT NULL DEFAULT ''");

            // Earlier versions recorded outbound HttpClient calls with the category of inbound requests.
            Execute(conn, @"
UPDATE traces SET category = 'HttpClient', kind = 2, dependency_system = 'http' WHERE category = 'HTTP' AND operation_name LIKE 'HTTP %';
UPDATE traces SET kind = 2 WHERE category IN ('SQL', 'REDIS');
UPDATE traces SET dependency_system = 'redis' WHERE category = 'REDIS';
UPDATE traces SET kind = 1 WHERE category = 'HTTP';
UPDATE traces SET is_entry = 1 WHERE parent_span_id = '' AND kind <> 2;
DROP INDEX IF EXISTS ix_traces_parent_ts;
DROP INDEX IF EXISTS ix_traces_dur;
DROP INDEX IF EXISTS ix_traces_cat_ts;
DROP INDEX IF EXISTS ix_traces_svc_ts;");
        }

        Execute(conn, isUpgrade
            ? LegacyTelemetryIndexesSql + $"PRAGMA user_version = {LegacyTelemetrySchemaVersion};"
            : TelemetryIndexesSql + $"PRAGMA user_version = {TelemetrySchemaVersion};");
        tx.Commit();
        return !isUpgrade;

        bool IsCurrent(out bool hasSlots)
        {
            var version = ScalarLong(conn, "PRAGMA user_version;");
            hasSlots = version >= TelemetrySchemaVersion;
            return version >= LegacyTelemetrySchemaVersion && TableExists(conn, "traces");
        }
    }

    private static void EnsureUserServiceColumns(SqliteConnection conn)
    {
        EnsureColumnExists(conn, "users", "all_services_access", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumnExists(conn, "users", "allowed_services_json", "TEXT NOT NULL DEFAULT '[]'");
    }

    private static void EnsureColumnExists(SqliteConnection conn, string table, string column, string definition)
    {
        using (var check = conn.CreateCommand())
        {
            check.CommandText = $"PRAGMA table_info({table});";
            using var reader = check.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                    return;
            }
        }

        Execute(conn, $"ALTER TABLE {table} ADD COLUMN {column} {definition};");
    }

    private void DiscoverExistingPartitions()
    {
        try
        {
            if (!Directory.Exists(_partitionDir)) return;
            foreach (var file in Directory.GetFiles(_partitionDir, $"{_partitionBaseName}.????-??-??{_partitionExt}"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (name.Length < 11 ||
                    !DateTime.TryParseExact(name.Substring(name.Length - 10), DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day))
                {
                    continue;
                }

                _partitions.TryAdd(DayKey(day), CreatePartition(day, file));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Existing days stay unavailable, but new telemetry can still be recorded.
        }
    }

    private PartitionEntry CreatePartition(DateTime dayUtc, string filePath) => new()
    {
        DayKey = DayKey(dayUtc),
        DayUtc = dayUtc.Date,
        FilePath = filePath,
        ConnectionString = BuildConnectionString(filePath)
    };

    private static string DayKey(DateTime utc) => utc.ToString(DayFormat, CultureInfo.InvariantCulture);

    private PartitionEntry GetPartitionForWrite(DateTime timestamp)
    {
        if (!_partitioned) return _primaryTelemetry;
        var day = SqlDialect.ToUtc(timestamp).Date;
        return _partitions.GetOrAdd(DayKey(day), key => CreatePartition(day, Path.Combine(_partitionDir, $"{_partitionBaseName}.{key}{_partitionExt}")));
    }

    /// <summary>Opens a partition and makes sure that its schema is current.</summary>
    private SqliteConnection OpenPartition(PartitionEntry entry)
    {
        var conn = OpenConnection(entry.ConnectionString);
        if (entry.SchemaInitialized) return conn;

        try
        {
            lock (entry)
            {
                if (!entry.SchemaInitialized)
                {
                    ApplyDatabasePragmas(conn);
                    entry.HasTimeSlots = EnsureTelemetrySchema(conn);
                    entry.SchemaInitialized = true;
                }
            }
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private List<PartitionEntry> ResolvePartitions(DateTime? fromUtc, DateTime? toUtc, bool newestFirst = true)
    {
        if (!_partitioned) return new List<PartitionEntry> { _primaryTelemetry };

        var fromDay = fromUtc.HasValue ? SqlDialect.ToUtc(fromUtc.Value).Date : DateTime.MinValue;
        var toDay = toUtc.HasValue ? SqlDialect.ToUtc(toUtc.Value).Date : DateTime.MaxValue;

        var selected = _partitions.Values.Where(p => p.DayUtc >= fromDay && p.DayUtc <= toDay && File.Exists(p.FilePath)).OrderBy(p => p.DayUtc).ToList();
        if (_hasLegacyMetaTelemetry) selected.Insert(0, _primaryTelemetry);
        if (newestFirst) selected.Reverse();
        return selected;
    }

    private void TrackTraceDay(string traceId, string dayKey)
    {
        if (string.IsNullOrEmpty(traceId)) return;
        if (_traceDayCache.Count > 65_536) _traceDayCache.Clear();
        _traceDayCache[traceId] = dayKey;
    }

    public ValueTask StoreAsync(TraceSnapshot snapshot, CancellationToken cancellationToken = default)
        => snapshot is null ? default : StoreTracesBatchAsync(new[] { snapshot }, cancellationToken);

    public async ValueTask StoreTracesBatchAsync(IReadOnlyList<TraceSnapshot> snapshots, CancellationToken cancellationToken = default)
    {
        if (_disposed || snapshots is null || snapshots.Count == 0) return;

        var valid = snapshots.Where(TelemetryNormalizer.TryPrepareForStorage).ToList();
        if (valid.Count == 0) return;

        // Spans of a repeated delivery or a repeated write are stored already and must not be counted again.
        var added = new List<TraceSnapshot>(valid.Count);
        await WriteByDayAsync(
            valid, static s => s.StartTimestampUtc,
            (conn, spans, partition) => InsertTraces(conn, spans, partition, added),
            cancellationToken,
            committed: () =>
            {
                foreach (var span in added) _rollups.Add(span);
                added.Clear();
            }).ConfigureAwait(false);

        await FlushRollupsAsync(force: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes items grouped by UTC day, each day in one transaction.</summary>
    private async ValueTask WriteByDayAsync<T>(
        IReadOnlyList<T> items, Func<T, DateTime> timestamp, Action<SqliteConnection, IEnumerable<T>, PartitionEntry> insert, CancellationToken cancellationToken, Action? committed = null)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var priority = BackgroundPriority.Enter();
            foreach (var day in items.GroupBy(i => GetPartitionForWrite(timestamp(i))))
            {
                using var conn = OpenPartition(day.Key);
                using var tx = conn.BeginTransaction();
                insert(conn, day, day.Key);
                tx.Commit();
                committed?.Invoke();
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Writes changed rollups. Rows that cannot be written are kept for the next attempt, so a failure affects neither the spans that
    /// have just been stored nor the query that asked for current numbers.
    /// </summary>
    private async ValueTask FlushRollupsAsync(bool force, CancellationToken cancellationToken)
    {
        // Rows are taken and written under one lock. Otherwise a slower flush could overwrite the numbers of a later one.
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_rollups.TryTake(DateTime.UtcNow, force, out var rows)) return;
            try
            {
                using var priority = BackgroundPriority.Enter();
                using var conn = OpenMetaConnection();
                using var tx = conn.BeginTransaction();
                WriteRollups(conn, rows);
                tx.Commit();
            }
            catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
            {
                _rollups.Restore(rows);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static void WriteRollups(SqliteConnection conn, IEnumerable<SpanRollup> rows)
    {
        using var writer = new SqliteRowWriter(conn, "span_rollups", replace: true,
            "id", "resolution_seconds", "bucket_utc", "service_name", "environment", "instance_id", "is_entry", "kind", "category", "name",
            "dependency_type", "dependency_system", "dependency_target", "dependency_name", "status_code", "error_type",
            "call_count", "error_count", "sum_duration_ms", "max_duration_ms", "sum_memory_bytes", "histogram");
        foreach (var r in rows)
        {
            writer.Text(r.Id).Integer(r.ResolutionSeconds).Time(r.BucketUtc).Text(r.ServiceName).Text(r.Environment).Text(r.InstanceId)
                .Integer(r.IsEntry ? 1 : 0).Integer((int)r.Kind).Text(r.Category).Text(r.Name)
                .Text(r.DependencyType).Text(r.DependencySystem).Text(r.DependencyTarget).Text(r.DependencyName).Integer(r.StatusCode).Text(r.ErrorType)
                .Integer(r.Count).Integer(r.ErrorCount).Real(r.SumDurationMs).Real(r.MaxDurationMs).Integer(r.SumMemoryBytes).Text(r.Histogram.Encode())
                .WriteRow();
        }
    }

    private void InsertTraces(SqliteConnection conn, IEnumerable<TraceSnapshot> spans, PartitionEntry partition, List<TraceSnapshot> added)
    {
        using var writer = new SqliteRowWriter(conn, "traces", replace: false,
            "span_id", "trace_id", "parent_span_id", "service_name", "environment", "instance_id", "operation_name", "category", "endpoint",
            "http_status_code", "start_timestamp_utc", "duration_ms", "memory_allocated_bytes", "gen0", "gen1", "gen2", "has_error",
            "exception_message", "search_text", "kind", "is_entry", "dependency_system", "dependency_target", "payload_json", partition.HasTimeSlots ? "slot" : null);
        foreach (var s in spans)
        {
            var spanId = !string.IsNullOrEmpty(s.SpanId) ? s.SpanId : s.TraceId;
            var isNew = writer.Text(spanId).Text(s.TraceId).Text(s.ParentSpanId).Text(s.ServiceName).Text(s.Environment).Text(s.InstanceId)
                .Text(s.OperationName).Text(s.Category).Text(s.Endpoint).Integer(s.HttpStatusCode).Time(s.StartTimestampUtc).Real(s.DurationMs)
                .Integer(s.MemoryAllocatedBytes).Integer(s.Gen0Collections).Integer(s.Gen1Collections).Integer(s.Gen2Collections).Integer(s.IsError() ? 1 : 0)
                .Text(s.Exception?.Message).Text(PayloadCodec.BuildSearchText(s, SqliteDialect.Instance.MaxTextLength)).Integer((int)s.Kind).Integer(s.IsEntrySpan() ? 1 : 0)
                .Text(s.Dependency?.System).Text(s.Dependency?.Target).Blob(Encode(s, RuntimeLensJsonContext.Default.TraceSnapshot))
                .Integer(GetSlot(s.StartTimestampUtc))
                .WriteRow();
            if (isNew) added.Add(s);

            if (partition.DayKey.Length > 0)
            {
                TrackTraceDay(s.TraceId, partition.DayKey);
                TrackTraceDay(spanId, partition.DayKey);
            }
        }
    }

    public ValueTask StoreLogsBatchAsync(IReadOnlyList<LogRecord> logs, CancellationToken cancellationToken = default)
    {
        var valid = Valid(logs, static l => l is not null);
        return valid.Count == 0 ? default : WriteByDayAsync(valid, static l => l.TimestampUtc, InsertLogs, cancellationToken);
    }

    private void InsertLogs(SqliteConnection conn, IEnumerable<LogRecord> logs, PartitionEntry partition)
    {
        using var writer = new SqliteRowWriter(conn, "logs", replace: false,
            "id", "timestamp_utc", "severity", "category", "event_id", "service_name", "environment", "instance_id", "trace_id", "span_id",
            "correlation_id", "endpoint", "message", "has_error", "exception_type", "exception_message", "search_text", "payload_json", partition.HasTimeSlots ? "slot" : null);
        foreach (var l in logs)
        {
            writer.Text(IdOrNew(l.Id)).Time(l.TimestampUtc).Integer((int)l.Severity).Text(l.Category).Integer(l.EventId)
                .Text(l.ServiceName).Text(l.Environment).Text(l.InstanceId).Text(l.TraceId).Text(l.SpanId).Text(l.CorrelationId).Text(l.Endpoint).Text(l.Message)
                .Integer(l.Exception != null || l.Severity >= LogSeverity.Error ? 1 : 0).Text(l.Exception?.Type).Text(l.Exception?.Message)
                .Text(PayloadCodec.BuildSearchText(l, SqliteDialect.Instance.MaxTextLength)).Blob(Encode(l, RuntimeLensJsonContext.Default.LogRecord))
                .Integer(GetSlot(l.TimestampUtc))
                .WriteRow();
        }
    }

    public ValueTask StoreMetricsBatchAsync(IReadOnlyList<MetricPoint> metrics, CancellationToken cancellationToken = default)
    {
        var valid = Valid(metrics, static m => m is not null && !string.IsNullOrWhiteSpace(m.Name));
        return valid.Count == 0 ? default : WriteByDayAsync(valid, static m => m.TimestampUtc, InsertMetrics, cancellationToken);
    }

    private void InsertMetrics(SqliteConnection conn, IEnumerable<MetricPoint> metrics, PartitionEntry partition)
    {
        using var writer = new SqliteRowWriter(conn, "metrics", replace: false,
            "id", "timestamp_utc", "name", "metric_type", "value", "unit", "service_name", "environment", "instance_id", "payload_json");
        foreach (var m in metrics)
        {
            writer.Text(IdOrNew(m.Id)).Time(m.TimestampUtc).Text(m.Name).Integer((int)m.Type).Real(m.Value).Text(m.Unit)
                .Text(m.ServiceName).Text(m.Environment).Text(m.InstanceId).Blob(Encode(m, RuntimeLensJsonContext.Default.MetricPoint))
                .WriteRow();
        }
    }

    public ValueTask StoreRuntimeSnapshotsBatchAsync(IReadOnlyList<RuntimeMetricsSnapshot> snapshots, CancellationToken cancellationToken = default)
    {
        var valid = Valid(snapshots, static r => r is not null);
        return valid.Count == 0 ? default : WriteByDayAsync(valid, static r => r.TimestampUtc, InsertRuntimeSnapshots, cancellationToken);
    }

    private void InsertRuntimeSnapshots(SqliteConnection conn, IEnumerable<RuntimeMetricsSnapshot> snapshots, PartitionEntry partition)
    {
        using var writer = new SqliteRowWriter(conn, "runtime_snapshots", replace: false,
            "id", "timestamp_utc", "service_name", "environment", "instance_id", "cpu_percent", "working_set_bytes", "managed_heap_bytes", "payload_json");
        foreach (var r in snapshots)
        {
            writer.Text(IdOrNew(r.Id)).Time(r.TimestampUtc).Text(r.ServiceName).Text(r.Environment).Text(r.InstanceId)
                .Real(r.CpuUsagePercent).Integer(r.WorkingSetBytes).Integer(r.ManagedHeapBytes).Blob(Encode(r, RuntimeLensJsonContext.Default.RuntimeMetricsSnapshot))
                .WriteRow();
        }
    }

    private IReadOnlyList<T> Valid<T>(IReadOnlyList<T>? items, Func<T, bool> predicate)
        => _disposed || items is null || items.Count == 0 ? Array.Empty<T>() : items.All(predicate) ? items : items.Where(predicate).ToList();

    private static string IdOrNew(string? id) => string.IsNullOrEmpty(id) ? TelemetryId.New() : id!;

    private byte[] Encode<T>(T value, JsonTypeInfo<T> typeInfo) => PayloadCodec.Encode(value, typeInfo, _options.EnablePayloadCompression);

    /// <summary>Position of a time within its day. Repeated deliveries of a record always get the same slot.</summary>
    private static int GetSlot(DateTime value) => (int)(SqlDialect.ToUtc(value).TimeOfDay.Ticks / SlotLength.Ticks);

    private static string FormatUtc(DateTime value) => (string)SqliteDialect.Instance.Timestamp(value);

    private static DateTime ParseUtc(string value)
        => DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var result) ? result : default;

    public void Dispose()
    {
        if (_disposed) return;

        try
        {
            FlushRollupsAsync(force: true, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
        {
            // The database is no longer writable: shutdown must continue.
        }

        _disposed = true;
        _writeLock.Dispose();

        // Release pooled file handles so that database files can be moved or deleted after shutdown.
        foreach (var connectionString in _partitions.Values.Select(p => p.ConnectionString).Append(_metaConnectionString))
        {
            using var pooled = new SqliteConnection(connectionString);
            SqliteConnection.ClearPool(pooled);
        }
        _keepAlive?.Dispose();
    }
}
