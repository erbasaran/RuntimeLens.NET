using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Exporters;
using RuntimeLens.Utils;
using SQLitePCL;

namespace RuntimeLens.Storage.SQLite;

/// <summary>
/// High-performance embedded SQLite persistent storage provider implementing <see cref="IRuntimeLensStore"/>
/// and <see cref="ITelemetryRollupStore"/>.
/// Designed for sustained high-throughput workloads (e.g. 1M+ requests/day retained up to 365 days) via:
/// - Automatic daily time-partitioned SQLite shards (O(1) instant shard drops, bounded hot working set)
/// - WAL mode, memory-mapped I/O, and prepared transactional batch inserts
/// - Transparent GZip payload compression (~70-80% disk reduction)
/// - Pre-aggregated hourly rollups in the metadata DB for sub-10ms 30d/365d analytical queries
/// - Low-watermark hysteresis disk-budget enforcement without VACUUM stalls
/// </summary>
public sealed class SqliteStorageProvider : IRuntimeLensStore, ITelemetryRollupStore, IRuntimeLensUserStore, INotificationConfigStore, IDisposable
{
    private static int s_batteriesInitialized;

    private readonly SqliteStorageOptions _options;
    private readonly string _metaFilePath;
    private readonly string _metaConnectionString;
    private readonly string _partitionDir;
    private readonly string _partitionBaseName;
    private readonly string _partitionExt;
    private readonly bool _partitioned;

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, PartitionEntry> _partitions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _traceDayCache = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _hasLegacyMetaTelemetry;
    private bool _disposed;

    private sealed class PartitionEntry
    {
        public string DayKey { get; set; } = string.Empty;
        public DateTime DayUtc { get; set; }
        public string FilePath { get; set; } = string.Empty;
        public string ConnectionString { get; set; } = string.Empty;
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

        var dir = Path.GetDirectoryName(_metaFilePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _partitionDir = !string.IsNullOrEmpty(dir) ? dir! : Directory.GetCurrentDirectory();
        _partitionBaseName = Path.GetFileNameWithoutExtension(_metaFilePath);
        _partitionExt = Path.GetExtension(_metaFilePath);
        if (string.IsNullOrEmpty(_partitionExt)) _partitionExt = ".db";

        _metaConnectionString = BuildConnectionString(_metaFilePath);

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

    private string BuildConnectionString(string filePath)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = filePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = Math.Max(5, _options.BusyTimeoutMs / 1000)
        };
        return builder.ToString();
    }

    private SqliteConnection OpenConnection(string connectionString)
    {
        var conn = new SqliteConnection(connectionString);
        conn.Open();

        using var pragma = conn.CreateCommand();
        var mmap = Math.Max(0, _options.MmapSizeBytes);
        pragma.CommandText = $"PRAGMA busy_timeout = {Math.Max(1000, _options.BusyTimeoutMs)}; PRAGMA temp_store = MEMORY; PRAGMA mmap_size = {mmap};";
        pragma.ExecuteNonQuery();

        return conn;
    }

    private SqliteConnection OpenMetaConnection() => OpenConnection(_metaConnectionString);

    private void ApplyDatabasePragmas(SqliteConnection conn)
    {
        using var pragma = conn.CreateCommand();
        var walSql = _options.EnableWalMode
            ? "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA wal_autocheckpoint = 2000;"
            : "PRAGMA synchronous = NORMAL;";
        var cacheKb = Math.Max(1024, _options.CacheSizeKb);
        pragma.CommandText = $"{walSql} PRAGMA cache_size = -{cacheKb}; PRAGMA auto_vacuum = INCREMENTAL;";
        pragma.ExecuteNonQuery();
    }

    private void InitializeMetaSchema()
    {
        using var conn = OpenMetaConnection();
        ApplyDatabasePragmas(conn);

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS alert_history (
    id TEXT PRIMARY KEY,
    rule_id TEXT NOT NULL,
    rule_name TEXT NOT NULL,
    severity INTEGER NOT NULL,
    state INTEGER NOT NULL,
    trace_id TEXT NOT NULL,
    service_name TEXT NOT NULL,
    timestamp_utc TEXT NOT NULL,
    payload_json BLOB NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_alerts_ts ON alert_history (timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_alerts_state ON alert_history (state, timestamp_utc DESC);

CREATE TABLE IF NOT EXISTS dashboards (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    description TEXT NOT NULL,
    schema_version INTEGER NOT NULL,
    sort_order INTEGER NOT NULL,
    is_default INTEGER NOT NULL,
    created_at_utc TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL,
    definition_json TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_dashboards_order ON dashboards (sort_order, name);

CREATE TABLE IF NOT EXISTS rollup_hourly (
    bucket_hour_utc TEXT NOT NULL,
    service_name TEXT NOT NULL,
    environment TEXT NOT NULL,
    instance_id TEXT NOT NULL,
    category TEXT NOT NULL,
    endpoint TEXT NOT NULL,
    request_count INTEGER NOT NULL,
    error_count INTEGER NOT NULL,
    slow_count INTEGER NOT NULL,
    sum_duration_ms REAL NOT NULL,
    max_duration_ms REAL NOT NULL,
    sum_memory_bytes INTEGER NOT NULL,
    s2xx INTEGER NOT NULL,
    s3xx INTEGER NOT NULL,
    s4xx INTEGER NOT NULL,
    s5xx INTEGER NOT NULL,
    PRIMARY KEY (bucket_hour_utc, service_name, environment, instance_id, category, endpoint)
);
CREATE INDEX IF NOT EXISTS ix_rollup_hour ON rollup_hourly (bucket_hour_utc DESC);
CREATE INDEX IF NOT EXISTS ix_rollup_svc_hour ON rollup_hourly (service_name, bucket_hour_utc DESC);

CREATE TABLE IF NOT EXISTS users (
    id TEXT PRIMARY KEY,
    username TEXT NOT NULL UNIQUE COLLATE NOCASE,
    display_name TEXT NOT NULL,
    password_hash TEXT NOT NULL,
    password_salt TEXT NOT NULL,
    role INTEGER NOT NULL,
    is_root INTEGER NOT NULL,
    is_active INTEGER NOT NULL,
    all_services_access INTEGER NOT NULL DEFAULT 1,
    allowed_services_json TEXT NOT NULL DEFAULT '[]',
    created_at_utc TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL,
    last_login_at_utc TEXT NULL
);
CREATE INDEX IF NOT EXISTS ix_users_username ON users (username COLLATE NOCASE);

CREATE TABLE IF NOT EXISTS audit_logs (
    id TEXT PRIMARY KEY,
    timestamp_utc TEXT NOT NULL,
    username TEXT NOT NULL,
    role TEXT NOT NULL,
    action TEXT NOT NULL,
    target TEXT NOT NULL,
    details TEXT NOT NULL,
    ip_address TEXT NOT NULL,
    success INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_audit_ts ON audit_logs (timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_audit_user_ts ON audit_logs (username COLLATE NOCASE, timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_audit_action_ts ON audit_logs (action COLLATE NOCASE, timestamp_utc DESC);

CREATE TABLE IF NOT EXISTS notification_settings (
    id TEXT PRIMARY KEY,
    updated_at_utc TEXT NOT NULL,
    payload_json TEXT NOT NULL
);
";
            cmd.ExecuteNonQuery();
            EnsureUserServiceColumns(conn);
        }

        if (!_partitioned)
        {
            CreateTelemetryTables(conn);
        }
        else
        {
            // Seamless upgrade: detect if a pre-partitioned single-file DB already has legacy telemetry tables
            using var legacyCmd = conn.CreateCommand();
            legacyCmd.CommandText = "SELECT COUNT(1) FROM sqlite_master WHERE type = 'table' AND name = 'traces';";
            var hasTraces = Convert.ToInt64(legacyCmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
            if (hasTraces)
            {
                EnsureSearchTextColumns(conn);
                using var rowCheck = conn.CreateCommand();
                rowCheck.CommandText = "SELECT (SELECT COUNT(1) FROM traces) + (SELECT COUNT(1) FROM logs) + (SELECT COUNT(1) FROM metrics) + (SELECT COUNT(1) FROM runtime_snapshots);";
                _hasLegacyMetaTelemetry = Convert.ToInt64(rowCheck.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
            }
        }

        // Seed default dashboards if empty
        using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = "SELECT COUNT(1) FROM dashboards;";
        var count = Convert.ToInt64(checkCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (count == 0)
        {
            using var tx = conn.BeginTransaction();
            foreach (var dash in TraceQueryEngine.CreateDefaultDashboards())
            {
                UpsertDashboardInternal(conn, tx, dash);
            }
            tx.Commit();
        }
    }

    private static void CreateTelemetryTables(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS traces (
    span_id TEXT PRIMARY KEY,
    trace_id TEXT NOT NULL,
    parent_span_id TEXT NOT NULL,
    service_name TEXT NOT NULL,
    environment TEXT NOT NULL,
    instance_id TEXT NOT NULL,
    operation_name TEXT NOT NULL,
    category TEXT NOT NULL,
    endpoint TEXT NOT NULL,
    http_status_code INTEGER NULL,
    start_timestamp_utc TEXT NOT NULL,
    duration_ms REAL NOT NULL,
    memory_allocated_bytes INTEGER NOT NULL,
    gen0 INTEGER NOT NULL,
    gen1 INTEGER NOT NULL,
    gen2 INTEGER NOT NULL,
    has_error INTEGER NOT NULL,
    exception_message TEXT NOT NULL,
    search_text TEXT NOT NULL DEFAULT '',
    payload_json BLOB NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_traces_ts ON traces (start_timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_traces_trace_id ON traces (trace_id);
CREATE INDEX IF NOT EXISTS ix_traces_parent_ts ON traces (parent_span_id, start_timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_traces_cat_ts ON traces (category, start_timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_traces_svc_ts ON traces (service_name, start_timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_traces_err_ts ON traces (has_error, start_timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_traces_dur ON traces (duration_ms DESC);

CREATE TABLE IF NOT EXISTS logs (
    id TEXT PRIMARY KEY,
    timestamp_utc TEXT NOT NULL,
    severity INTEGER NOT NULL,
    category TEXT NOT NULL,
    event_id INTEGER NOT NULL,
    service_name TEXT NOT NULL,
    environment TEXT NOT NULL,
    instance_id TEXT NOT NULL,
    trace_id TEXT NOT NULL,
    span_id TEXT NOT NULL,
    correlation_id TEXT NOT NULL,
    endpoint TEXT NOT NULL,
    message TEXT NOT NULL,
    has_error INTEGER NOT NULL,
    exception_type TEXT NOT NULL,
    exception_message TEXT NOT NULL,
    search_text TEXT NOT NULL DEFAULT '',
    payload_json BLOB NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_logs_ts ON logs (timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_logs_sev_ts ON logs (severity, timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_logs_trace ON logs (trace_id);
CREATE INDEX IF NOT EXISTS ix_logs_svc_ts ON logs (service_name, timestamp_utc DESC);

CREATE TABLE IF NOT EXISTS metrics (
    id TEXT PRIMARY KEY,
    timestamp_utc TEXT NOT NULL,
    name TEXT NOT NULL,
    metric_type INTEGER NOT NULL,
    value REAL NOT NULL,
    unit TEXT NOT NULL,
    service_name TEXT NOT NULL,
    environment TEXT NOT NULL,
    instance_id TEXT NOT NULL,
    payload_json BLOB NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_metrics_name_ts ON metrics (name, timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_metrics_ts ON metrics (timestamp_utc DESC);

CREATE TABLE IF NOT EXISTS runtime_snapshots (
    id TEXT PRIMARY KEY,
    timestamp_utc TEXT NOT NULL,
    service_name TEXT NOT NULL,
    environment TEXT NOT NULL,
    instance_id TEXT NOT NULL,
    cpu_percent REAL NOT NULL,
    working_set_bytes INTEGER NOT NULL,
    managed_heap_bytes INTEGER NOT NULL,
    payload_json BLOB NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_runtime_ts ON runtime_snapshots (timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS ix_runtime_svc_ts ON runtime_snapshots (service_name, timestamp_utc DESC);
";
        cmd.ExecuteNonQuery();
        EnsureSearchTextColumns(conn);
    }

    private static void EnsureSearchTextColumns(SqliteConnection conn)
    {
        EnsureColumnExists(conn, "traces", "search_text", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnExists(conn, "logs", "search_text", "TEXT NOT NULL DEFAULT ''");
    }

    private static void EnsureUserServiceColumns(SqliteConnection conn)
    {
        EnsureColumnExists(conn, "users", "all_services_access", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumnExists(conn, "users", "allowed_services_json", "TEXT NOT NULL DEFAULT '[]'");
    }

    private static void EnsureColumnExists(SqliteConnection conn, string table, string column, string definition)
    {
        using var check = conn.CreateCommand();
        check.CommandText = $"PRAGMA table_info({table});";
        using var reader = check.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return;
        }

        using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
    }

    private void DiscoverExistingPartitions()
    {
        try
        {
            if (!Directory.Exists(_partitionDir)) return;
            var pattern = $"{_partitionBaseName}.????-??-??{_partitionExt}";
            foreach (var file in Directory.GetFiles(_partitionDir, pattern))
            {
                var nameNoExt = Path.GetFileNameWithoutExtension(file);
                if (nameNoExt.Length < 11) continue;
                var dayPart = nameNoExt.Substring(nameNoExt.Length - 10);
                if (DateTime.TryParseExact(dayPart, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dayUtc))
                {
                    var key = dayUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    _partitions.TryAdd(key, new PartitionEntry
                    {
                        DayKey = key,
                        DayUtc = dayUtc.Date,
                        FilePath = file,
                        ConnectionString = BuildConnectionString(file),
                        SchemaInitialized = false
                    });
                }
            }
        }
        catch
        {
            // Ignore discovery failures on inaccessible directories
        }
    }

    private PartitionEntry GetOrCreatePartition(DateTime utcTimestamp)
    {
        var dayUtc = (utcTimestamp.Kind == DateTimeKind.Utc ? utcTimestamp : utcTimestamp.ToUniversalTime()).Date;
        var dayKey = dayUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        return _partitions.GetOrAdd(dayKey, k =>
        {
            var shardPath = Path.Combine(_partitionDir, $"{_partitionBaseName}.{k}{_partitionExt}");
            return new PartitionEntry
            {
                DayKey = k,
                DayUtc = dayUtc,
                FilePath = shardPath,
                ConnectionString = BuildConnectionString(shardPath),
                SchemaInitialized = false
            };
        });
    }

    private SqliteConnection OpenPartitionForWrite(PartitionEntry entry)
    {
        var conn = OpenConnection(entry.ConnectionString);
        if (!entry.SchemaInitialized)
        {
            ApplyDatabasePragmas(conn);
            CreateTelemetryTables(conn);
            entry.SchemaInitialized = true;
        }
        return conn;
    }

    private List<string> ResolveTelemetryConnections(DateTime? fromUtc, DateTime? toUtc, bool newestFirst = true)
    {
        if (!_partitioned)
        {
            return new List<string> { _metaConnectionString };
        }

        var fromDate = fromUtc.HasValue
            ? (fromUtc.Value.Kind == DateTimeKind.Utc ? fromUtc.Value : fromUtc.Value.ToUniversalTime()).Date
            : (DateTime?)null;
        var toDate = toUtc.HasValue
            ? (toUtc.Value.Kind == DateTimeKind.Utc ? toUtc.Value : toUtc.Value.ToUniversalTime()).Date
            : (DateTime?)null;

        var selected = _partitions.Values
            .Where(p => (!fromDate.HasValue || p.DayUtc >= fromDate.Value)
                     && (!toDate.HasValue || p.DayUtc <= toDate.Value)
                     && File.Exists(p.FilePath))
            .OrderBy(p => p.DayUtc)
            .ToList();

        if (newestFirst) selected.Reverse();

        var result = new List<string>(selected.Count + 1);
        for (var i = 0; i < selected.Count; i++)
        {
            result.Add(selected[i].ConnectionString);
        }

        if (_hasLegacyMetaTelemetry)
        {
            result.Add(_metaConnectionString);
        }

        return result;
    }

    private void TrackTraceDay(string traceId, string dayKey)
    {
        if (string.IsNullOrEmpty(traceId)) return;
        if (_traceDayCache.Count > 65_536)
        {
            _traceDayCache.Clear();
        }
        _traceDayCache[traceId] = dayKey;
    }

    public ValueTask StoreAsync(TraceSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        if (snapshot is null || string.IsNullOrEmpty(snapshot.TraceId) || NoiseFilter.IsNoisePath(snapshot.OperationName))
            return default;

        return StoreTracesBatchAsync(new[] { snapshot }, cancellationToken);
    }

    public async ValueTask StoreTracesBatchAsync(IReadOnlyList<TraceSnapshot> snapshots, CancellationToken cancellationToken = default)
    {
        if (_disposed || snapshots is null || snapshots.Count == 0) return;

        var valid = new List<TraceSnapshot>(snapshots.Count);
        for (var i = 0; i < snapshots.Count; i++)
        {
            var s = snapshots[i];
            if (s != null && !string.IsNullOrEmpty(s.TraceId) && !NoiseFilter.IsNoisePath(s.OperationName))
                valid.Add(s);
        }

        if (valid.Count == 0) return;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_partitioned)
            {
                using var conn = OpenMetaConnection();
                await InsertTracesIntoConnectionAsync(conn, valid, null, cancellationToken).ConfigureAwait(false);
                UpdateHourlyRollupsInternal(conn, valid);
            }
            else
            {
                // Group batch by UTC day (typically 1 group = today)
                var byDay = new Dictionary<string, List<TraceSnapshot>>(2, StringComparer.Ordinal);
                for (var i = 0; i < valid.Count; i++)
                {
                    var s = valid[i];
                    var ts = s.StartTimestampUtc.Kind == DateTimeKind.Utc ? s.StartTimestampUtc : s.StartTimestampUtc.ToUniversalTime();
                    var dayKey = ts.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (!byDay.TryGetValue(dayKey, out var bucket))
                    {
                        bucket = new List<TraceSnapshot>();
                        byDay[dayKey] = bucket;
                    }
                    bucket.Add(s);
                }

                foreach (var kv in byDay)
                {
                    var partition = GetOrCreatePartition(kv.Value[0].StartTimestampUtc);
                    using var conn = OpenPartitionForWrite(partition);
                    await InsertTracesIntoConnectionAsync(conn, kv.Value, partition.DayKey, cancellationToken).ConfigureAwait(false);
                }

                // Update pre-aggregated hourly rollups in metadata DB
                using var metaConn = OpenMetaConnection();
                UpdateHourlyRollupsInternal(metaConn, valid);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task InsertTracesIntoConnectionAsync(
        SqliteConnection conn,
        List<TraceSnapshot> batch,
        string? dayKey,
        CancellationToken cancellationToken)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
INSERT OR REPLACE INTO traces (
    span_id, trace_id, parent_span_id, service_name, environment, instance_id,
    operation_name, category, endpoint, http_status_code, start_timestamp_utc,
    duration_ms, memory_allocated_bytes, gen0, gen1, gen2, has_error, exception_message, search_text, payload_json
) VALUES (
    $span_id, $trace_id, $parent_span_id, $service_name, $environment, $instance_id,
    $operation_name, $category, $endpoint, $http_status_code, $start_timestamp_utc,
    $duration_ms, $memory_allocated_bytes, $gen0, $gen1, $gen2, $has_error, $exception_message, $search_text, $payload_json
);";

        var pSpan = cmd.Parameters.Add("$span_id", SqliteType.Text);
        var pTrace = cmd.Parameters.Add("$trace_id", SqliteType.Text);
        var pParent = cmd.Parameters.Add("$parent_span_id", SqliteType.Text);
        var pSvc = cmd.Parameters.Add("$service_name", SqliteType.Text);
        var pEnv = cmd.Parameters.Add("$environment", SqliteType.Text);
        var pInst = cmd.Parameters.Add("$instance_id", SqliteType.Text);
        var pOp = cmd.Parameters.Add("$operation_name", SqliteType.Text);
        var pCat = cmd.Parameters.Add("$category", SqliteType.Text);
        var pEp = cmd.Parameters.Add("$endpoint", SqliteType.Text);
        var pStatus = cmd.Parameters.Add("$http_status_code", SqliteType.Integer);
        var pTs = cmd.Parameters.Add("$start_timestamp_utc", SqliteType.Text);
        var pDur = cmd.Parameters.Add("$duration_ms", SqliteType.Real);
        var pMem = cmd.Parameters.Add("$memory_allocated_bytes", SqliteType.Integer);
        var pG0 = cmd.Parameters.Add("$gen0", SqliteType.Integer);
        var pG1 = cmd.Parameters.Add("$gen1", SqliteType.Integer);
        var pG2 = cmd.Parameters.Add("$gen2", SqliteType.Integer);
        var pErr = cmd.Parameters.Add("$has_error", SqliteType.Integer);
        var pExMsg = cmd.Parameters.Add("$exception_message", SqliteType.Text);
        var pSearch = cmd.Parameters.Add("$search_text", SqliteType.Text);
        var pJson = cmd.Parameters.Add("$payload_json", SqliteType.Blob);
        cmd.Prepare();

        for (var i = 0; i < batch.Count; i++)
        {
            var s = batch[i];
            var spanKey = !string.IsNullOrEmpty(s.SpanId) ? s.SpanId : s.TraceId;
            pSpan.Value = spanKey;
            pTrace.Value = s.TraceId;
            pParent.Value = s.ParentSpanId ?? string.Empty;
            pSvc.Value = s.ServiceName ?? string.Empty;
            pEnv.Value = s.Environment ?? string.Empty;
            pInst.Value = s.InstanceId ?? string.Empty;
            pOp.Value = s.OperationName ?? string.Empty;
            pCat.Value = s.Category ?? "General";
            pEp.Value = s.Endpoint ?? string.Empty;
            pStatus.Value = s.HttpStatusCode.HasValue ? s.HttpStatusCode.Value : DBNull.Value;
            pTs.Value = FormatUtc(s.StartTimestampUtc);
            pDur.Value = s.DurationMs;
            pMem.Value = s.MemoryAllocatedBytes;
            pG0.Value = s.Gen0Collections;
            pG1.Value = s.Gen1Collections;
            pG2.Value = s.Gen2Collections;
            pErr.Value = (s.Exception != null || (s.HttpStatusCode.HasValue && s.HttpStatusCode.Value >= 500)) ? 1 : 0;
            pExMsg.Value = s.Exception?.Message ?? string.Empty;
            pSearch.Value = BuildTraceSearchText(s);
            pJson.Value = EncodePayload(JsonSerializer.Serialize(s, RuntimeLensJsonContext.Default.TraceSnapshot));

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            if (dayKey != null)
            {
                TrackTraceDay(s.TraceId, dayKey);
                TrackTraceDay(spanKey, dayKey);
            }
        }

        tx.Commit();
    }

    private void UpdateHourlyRollupsInternal(SqliteConnection metaConn, List<TraceSnapshot> batch)
    {
        var slowMs = _options.SlowThresholdMs > 0 ? _options.SlowThresholdMs : 500.0;
        var buckets = new Dictionary<string, HourlyTelemetryRollup>(StringComparer.Ordinal);

        for (var i = 0; i < batch.Count; i++)
        {
            var s = batch[i];
            // Only roll up root spans to keep request counts exact
            if (!string.IsNullOrEmpty(s.ParentSpanId)) continue;

            var utc = s.StartTimestampUtc.Kind == DateTimeKind.Utc ? s.StartTimestampUtc : s.StartTimestampUtc.ToUniversalTime();
            var hourUtc = new DateTime(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, DateTimeKind.Utc);
            var svc = s.ServiceName ?? string.Empty;
            var env = s.Environment ?? string.Empty;
            var inst = s.InstanceId ?? string.Empty;
            var cat = s.Category ?? "General";
            var ep = !string.IsNullOrEmpty(s.Endpoint) ? s.Endpoint : (s.OperationName ?? string.Empty);

            var key = $"{hourUtc:O}|{svc}|{env}|{inst}|{cat}|{ep}";
            if (!buckets.TryGetValue(key, out var r))
            {
                r = new HourlyTelemetryRollup
                {
                    BucketHourUtc = hourUtc,
                    ServiceName = svc,
                    Environment = env,
                    InstanceId = inst,
                    Category = cat,
                    Endpoint = ep
                };
                buckets[key] = r;
            }

            r.RequestCount++;
            if (s.Exception != null || (s.HttpStatusCode.HasValue && s.HttpStatusCode.Value >= 500)) r.ErrorCount++;
            if (s.DurationMs >= slowMs) r.SlowCount++;
            r.SumDurationMs += s.DurationMs;
            if (s.DurationMs > r.MaxDurationMs) r.MaxDurationMs = s.DurationMs;
            r.SumMemoryBytes += Math.Max(0, s.MemoryAllocatedBytes);
            if (s.HttpStatusCode.HasValue)
            {
                var sc = s.HttpStatusCode.Value;
                if (sc >= 200 && sc < 300) r.Status2xx++;
                else if (sc >= 300 && sc < 400) r.Status3xx++;
                else if (sc >= 400 && sc < 500) r.Status4xx++;
                else if (sc >= 500) r.Status5xx++;
            }
        }

        if (buckets.Count == 0) return;

        using var tx = metaConn.BeginTransaction();
        using var cmd = metaConn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
INSERT INTO rollup_hourly (
    bucket_hour_utc, service_name, environment, instance_id, category, endpoint,
    request_count, error_count, slow_count, sum_duration_ms, max_duration_ms, sum_memory_bytes,
    s2xx, s3xx, s4xx, s5xx
) VALUES (
    $hr, $svc, $env, $inst, $cat, $ep,
    $req, $err, $slow, $sumDur, $maxDur, $sumMem,
    $s2, $s3, $s4, $s5
)
ON CONFLICT(bucket_hour_utc, service_name, environment, instance_id, category, endpoint) DO UPDATE SET
    request_count = request_count + excluded.request_count,
    error_count = error_count + excluded.error_count,
    slow_count = slow_count + excluded.slow_count,
    sum_duration_ms = sum_duration_ms + excluded.sum_duration_ms,
    max_duration_ms = MAX(max_duration_ms, excluded.max_duration_ms),
    sum_memory_bytes = sum_memory_bytes + excluded.sum_memory_bytes,
    s2xx = s2xx + excluded.s2xx,
    s3xx = s3xx + excluded.s3xx,
    s4xx = s4xx + excluded.s4xx,
    s5xx = s5xx + excluded.s5xx;";

        var pHr = cmd.Parameters.Add("$hr", SqliteType.Text);
        var pSvc = cmd.Parameters.Add("$svc", SqliteType.Text);
        var pEnv = cmd.Parameters.Add("$env", SqliteType.Text);
        var pInst = cmd.Parameters.Add("$inst", SqliteType.Text);
        var pCat = cmd.Parameters.Add("$cat", SqliteType.Text);
        var pEp = cmd.Parameters.Add("$ep", SqliteType.Text);
        var pReq = cmd.Parameters.Add("$req", SqliteType.Integer);
        var pErr = cmd.Parameters.Add("$err", SqliteType.Integer);
        var pSlow = cmd.Parameters.Add("$slow", SqliteType.Integer);
        var pSumDur = cmd.Parameters.Add("$sumDur", SqliteType.Real);
        var pMaxDur = cmd.Parameters.Add("$maxDur", SqliteType.Real);
        var pSumMem = cmd.Parameters.Add("$sumMem", SqliteType.Integer);
        var pS2 = cmd.Parameters.Add("$s2", SqliteType.Integer);
        var pS3 = cmd.Parameters.Add("$s3", SqliteType.Integer);
        var pS4 = cmd.Parameters.Add("$s4", SqliteType.Integer);
        var pS5 = cmd.Parameters.Add("$s5", SqliteType.Integer);
        cmd.Prepare();

        foreach (var r in buckets.Values)
        {
            pHr.Value = FormatUtc(r.BucketHourUtc);
            pSvc.Value = r.ServiceName;
            pEnv.Value = r.Environment;
            pInst.Value = r.InstanceId;
            pCat.Value = r.Category;
            pEp.Value = r.Endpoint;
            pReq.Value = r.RequestCount;
            pErr.Value = r.ErrorCount;
            pSlow.Value = r.SlowCount;
            pSumDur.Value = r.SumDurationMs;
            pMaxDur.Value = r.MaxDurationMs;
            pSumMem.Value = r.SumMemoryBytes;
            pS2.Value = r.Status2xx;
            pS3.Value = r.Status3xx;
            pS4.Value = r.Status4xx;
            pS5.Value = r.Status5xx;
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public async ValueTask<IReadOnlyList<HourlyTelemetryRollup>> GetHourlyRollupsAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        string? serviceName = null,
        string? environment = null,
        string? instanceId = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) return Array.Empty<HourlyTelemetryRollup>();

        var where = new StringBuilder("WHERE 1=1");
        using var conn = OpenMetaConnection();
        using var cmd = conn.CreateCommand();

        if (fromUtc.HasValue)
        {
            var utc = fromUtc.Value.Kind == DateTimeKind.Utc ? fromUtc.Value : fromUtc.Value.ToUniversalTime();
            var floorHour = new DateTime(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, DateTimeKind.Utc);
            where.Append(" AND bucket_hour_utc >= $from");
            cmd.Parameters.AddWithValue("$from", FormatUtc(floorHour));
        }
        if (toUtc.HasValue)
        {
            where.Append(" AND bucket_hour_utc <= $to");
            cmd.Parameters.AddWithValue("$to", FormatUtc(toUtc.Value));
        }
        if (!string.IsNullOrWhiteSpace(serviceName))
        {
            where.Append(" AND service_name = $svc COLLATE NOCASE");
            cmd.Parameters.AddWithValue("$svc", serviceName!.Trim());
        }
        if (!string.IsNullOrWhiteSpace(environment))
        {
            where.Append(" AND environment = $env COLLATE NOCASE");
            cmd.Parameters.AddWithValue("$env", environment!.Trim());
        }
        if (!string.IsNullOrWhiteSpace(instanceId))
        {
            where.Append(" AND instance_id = $inst COLLATE NOCASE");
            cmd.Parameters.AddWithValue("$inst", instanceId!.Trim());
        }

        cmd.CommandText = $@"
SELECT bucket_hour_utc, service_name, environment, instance_id, category, endpoint,
       request_count, error_count, slow_count, sum_duration_ms, max_duration_ms, sum_memory_bytes,
       s2xx, s3xx, s4xx, s5xx
FROM rollup_hourly {where}
ORDER BY bucket_hour_utc ASC;";

        var list = new List<HourlyTelemetryRollup>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var hourStr = reader.GetString(0);
            DateTime.TryParse(hourStr, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var hr);
            list.Add(new HourlyTelemetryRollup
            {
                BucketHourUtc = hr,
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

        return list;
    }

    public async ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesAsync(int limit = 100, int offset = 0, CancellationToken cancellationToken = default)
    {
        if (_disposed) return Array.Empty<TraceSnapshot>();

        var safeLimit = Math.Max(1, Math.Min(10000, limit));
        var safeOffset = Math.Max(0, offset);
        var conns = ResolveTelemetryConnections(null, null, newestFirst: true);
        var results = new List<TraceSnapshot>(Math.Min(safeLimit, 256));
        var remainingSkip = safeOffset;

        for (var i = 0; i < conns.Count && results.Count < safeLimit; i++)
        {
            using var conn = OpenConnection(conns[i]);
            if (remainingSkip > 0)
            {
                using var cnt = conn.CreateCommand();
                cnt.CommandText = "SELECT COUNT(1) FROM traces;";
                var c = Convert.ToInt32(await cnt.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
                if (c <= remainingSkip)
                {
                    remainingSkip -= c;
                    continue;
                }
            }

            var take = safeLimit - results.Count;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload_json FROM traces ORDER BY start_timestamp_utc DESC LIMIT $limit OFFSET $offset;";
            cmd.Parameters.AddWithValue("$limit", take);
            cmd.Parameters.AddWithValue("$offset", remainingSkip);
            remainingSkip = 0;

            var part = await ReadTracesAsync(cmd, cancellationToken).ConfigureAwait(false);
            results.AddRange(part);
        }

        return results;
    }

    public async ValueTask<PagedQueryResult<TraceSnapshot>> QueryTracesAsync(TraceQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        if (_disposed) return new PagedQueryResult<TraceSnapshot>();
        queryOptions ??= new TraceQueryOptions();

        var page = Math.Max(1, queryOptions.Page);
        var pageSize = Math.Max(5, Math.Min(200, queryOptions.PageSize));
        var offset = (page - 1) * pageSize;

        var sortKey = queryOptions.SortBy?.ToLowerInvariant() ?? "date";
        var isDateSort = sortKey != "duration" && sortKey != "memory";
        var orderCol = sortKey switch
        {
            "duration" => "duration_ms",
            "memory" => "memory_allocated_bytes",
            _ => "start_timestamp_utc"
        };
        var dir = queryOptions.SortDescending ? "DESC" : "ASC";

        var conns = ResolveTelemetryConnections(queryOptions.FromUtc, queryOptions.ToUtc, newestFirst: queryOptions.SortDescending);
        if (conns.Count == 0)
        {
            return new PagedQueryResult<TraceSnapshot> { Page = page, PageSize = pageSize };
        }

        var (whereSql, parameters) = BuildTraceWhereClause(queryOptions);

        // Fast path: 1 partition (most queries: 15m/1h/24h) or non-partitioned DB
        if (conns.Count == 1)
        {
            using var conn = OpenConnection(conns[0]);
            using var countCmd = conn.CreateCommand();
            using var dataCmd = conn.CreateCommand();
            BindParameters(countCmd, parameters);
            BindParameters(dataCmd, parameters);

            countCmd.CommandText = $"SELECT COUNT(1) FROM traces {whereSql};";
            var singleTotal = Convert.ToInt32(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);

            dataCmd.CommandText = $"SELECT payload_json FROM traces {whereSql} ORDER BY {orderCol} {dir} LIMIT $limit OFFSET $offset;";
            dataCmd.Parameters.AddWithValue("$limit", pageSize);
            dataCmd.Parameters.AddWithValue("$offset", offset);

            var singleItems = await ReadTracesAsync(dataCmd, cancellationToken).ConfigureAwait(false);
            return new PagedQueryResult<TraceSnapshot>
            {
                Items = singleItems,
                TotalCount = singleTotal,
                Page = page,
                PageSize = pageSize
            };
        }

        // Multi-partition date-ordered pagination with early-exit
        var totalCount = 0;
        if (isDateSort)
        {
            var items = new List<TraceSnapshot>(pageSize);
            var skipRemaining = offset;

            for (var i = 0; i < conns.Count; i++)
            {
                using var conn = OpenConnection(conns[i]);
                using var countCmd = conn.CreateCommand();
                BindParameters(countCmd, parameters);
                countCmd.CommandText = $"SELECT COUNT(1) FROM traces {whereSql};";
                var partCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
                totalCount += partCount;

                if (partCount == 0) continue;
                if (items.Count >= pageSize) continue;

                if (skipRemaining >= partCount)
                {
                    skipRemaining -= partCount;
                    continue;
                }

                var take = pageSize - items.Count;
                using var dataCmd = conn.CreateCommand();
                BindParameters(dataCmd, parameters);
                dataCmd.CommandText = $"SELECT payload_json FROM traces {whereSql} ORDER BY start_timestamp_utc {dir} LIMIT $limit OFFSET $offset;";
                dataCmd.Parameters.AddWithValue("$limit", take);
                dataCmd.Parameters.AddWithValue("$offset", skipRemaining);
                skipRemaining = 0;

                items.AddRange(await ReadTracesAsync(dataCmd, cancellationToken).ConfigureAwait(false));
            }

            return new PagedQueryResult<TraceSnapshot>
            {
                Items = items,
                TotalCount = totalCount,
                Page = page,
                PageSize = pageSize
            };
        }

        // Multi-partition non-date sort (Duration / Memory): bounded top-K merge across overlapping partitions
        var merged = new List<TraceSnapshot>();
        var topK = Math.Min(2000, offset + pageSize);
        for (var i = 0; i < conns.Count; i++)
        {
            using var conn = OpenConnection(conns[i]);
            using var countCmd = conn.CreateCommand();
            BindParameters(countCmd, parameters);
            countCmd.CommandText = $"SELECT COUNT(1) FROM traces {whereSql};";
            var partCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            totalCount += partCount;
            if (partCount == 0) continue;

            using var dataCmd = conn.CreateCommand();
            BindParameters(dataCmd, parameters);
            dataCmd.CommandText = $"SELECT payload_json FROM traces {whereSql} ORDER BY {orderCol} {dir} LIMIT $limit;";
            dataCmd.Parameters.AddWithValue("$limit", topK);
            merged.AddRange(await ReadTracesAsync(dataCmd, cancellationToken).ConfigureAwait(false));
        }

        IEnumerable<TraceSnapshot> ordered = sortKey == "duration"
            ? (queryOptions.SortDescending ? merged.OrderByDescending(x => x.DurationMs) : merged.OrderBy(x => x.DurationMs))
            : (queryOptions.SortDescending ? merged.OrderByDescending(x => x.MemoryAllocatedBytes) : merged.OrderBy(x => x.MemoryAllocatedBytes));

        return new PagedQueryResult<TraceSnapshot>
        {
            Items = ordered.Skip(offset).Take(pageSize).ToList(),
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    private static (string WhereSql, List<(string Name, object Value)> Parameters) BuildTraceWhereClause(TraceQueryOptions queryOptions)
    {
        var where = new StringBuilder("WHERE 1=1");
        var parameters = new List<(string, object)>();

        if (queryOptions.FromUtc.HasValue)
        {
            where.Append(" AND start_timestamp_utc >= $from");
            parameters.Add(("$from", FormatUtc(queryOptions.FromUtc.Value)));
        }
        if (queryOptions.ToUtc.HasValue)
        {
            where.Append(" AND start_timestamp_utc <= $to");
            parameters.Add(("$to", FormatUtc(queryOptions.ToUtc.Value)));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.ServiceName))
        {
            where.Append(" AND service_name = $svc COLLATE NOCASE");
            parameters.Add(("$svc", queryOptions.ServiceName.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.Environment))
        {
            where.Append(" AND environment = $env COLLATE NOCASE");
            parameters.Add(("$env", queryOptions.Environment.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.InstanceId))
        {
            where.Append(" AND instance_id = $inst COLLATE NOCASE");
            parameters.Add(("$inst", queryOptions.InstanceId.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.Endpoint))
        {
            where.Append(" AND (endpoint = $ep COLLATE NOCASE OR operation_name LIKE $epLike)");
            parameters.Add(("$ep", queryOptions.Endpoint.Trim()));
            parameters.Add(("$epLike", $"%{queryOptions.Endpoint.Trim()}%"));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.Query))
        {
            where.Append(" AND (trace_id = $qExact COLLATE NOCASE OR span_id = $qExact COLLATE NOCASE OR operation_name LIKE $qLike OR endpoint LIKE $qLike OR category LIKE $qLike OR exception_message LIKE $qLike OR search_text LIKE $qLike)");
            var trimmed = queryOptions.Query.Trim();
            parameters.Add(("$qExact", trimmed));
            parameters.Add(("$qLike", $"%{trimmed}%"));
        }
        else if (!queryOptions.IncludeChildSpans && string.IsNullOrWhiteSpace(queryOptions.Category))
        {
            where.Append(" AND parent_span_id = ''");
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.Category))
        {
            where.Append(" AND category = $cat COLLATE NOCASE");
            parameters.Add(("$cat", queryOptions.Category.Trim()));
        }
        if (queryOptions.OnlySlow)
        {
            where.Append(" AND duration_ms >= $slowMs");
            parameters.Add(("$slowMs", queryOptions.SlowThresholdMs));
        }
        if (queryOptions.OnlyErrors)
        {
            where.Append(" AND has_error = 1");
        }

        return (where.ToString(), parameters);
    }

    public async ValueTask<TraceSnapshot?> GetTraceByIdAsync(string traceId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(traceId)) return null;
        var trimmed = traceId.Trim();

        // O(1) fast path via in-memory TraceId -> DayKey cache
        if (_partitioned && _traceDayCache.TryGetValue(trimmed, out var cachedDay) &&
            _partitions.TryGetValue(cachedDay, out var cachedPart) && File.Exists(cachedPart.FilePath))
        {
            var hit = await QuerySingleTraceFromConnectionAsync(cachedPart.ConnectionString, trimmed, cancellationToken).ConfigureAwait(false);
            if (hit != null) return hit;
        }

        var conns = ResolveTelemetryConnections(null, null, newestFirst: true);
        for (var i = 0; i < conns.Count; i++)
        {
            var hit = await QuerySingleTraceFromConnectionAsync(conns[i], trimmed, cancellationToken).ConfigureAwait(false);
            if (hit != null)
            {
                if (_partitioned)
                {
                    var ts = hit.StartTimestampUtc.Kind == DateTimeKind.Utc ? hit.StartTimestampUtc : hit.StartTimestampUtc.ToUniversalTime();
                    TrackTraceDay(trimmed, ts.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                }
                return hit;
            }
        }

        return null;
    }

    private async Task<TraceSnapshot?> QuerySingleTraceFromConnectionAsync(string connectionString, string trimmedId, CancellationToken cancellationToken)
    {
        using var conn = OpenConnection(connectionString);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT payload_json FROM traces
WHERE span_id = $id COLLATE NOCASE OR trace_id = $id COLLATE NOCASE
ORDER BY CASE WHEN span_id = $id COLLATE NOCASE THEN 0 WHEN parent_span_id = '' THEN 1 ELSE 2 END
LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", trimmedId);

        var rows = await ReadTracesAsync(cmd, cancellationToken).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0] : null;
    }

    public async ValueTask<IReadOnlyList<TraceSnapshot>> GetTraceSpansAsync(string traceId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(traceId)) return Array.Empty<TraceSnapshot>();
        var trimmed = traceId.Trim();

        if (_partitioned && _traceDayCache.TryGetValue(trimmed, out var cachedDay) &&
            _partitions.TryGetValue(cachedDay, out var cachedPart) && File.Exists(cachedPart.FilePath))
        {
            var hit = await QuerySpansFromConnectionAsync(cachedPart.ConnectionString, trimmed, cancellationToken).ConfigureAwait(false);
            if (hit.Count > 0) return hit;
        }

        var conns = ResolveTelemetryConnections(null, null, newestFirst: true);
        var collected = new List<TraceSnapshot>();
        for (var i = 0; i < conns.Count; i++)
        {
            var partSpans = await QuerySpansFromConnectionAsync(conns[i], trimmed, cancellationToken).ConfigureAwait(false);
            if (partSpans.Count > 0)
            {
                collected.AddRange(partSpans);
                // Traces almost never cross UTC midnight; return once found unless midnight boundary
                if (partSpans[0].StartTimestampUtc.Hour != 0 && partSpans[0].StartTimestampUtc.Hour != 23)
                    break;
            }
        }

        if (collected.Count > 1)
        {
            collected.Sort((a, b) => a.StartTimestampUtc.CompareTo(b.StartTimestampUtc));
        }

        return collected;
    }

    private async Task<List<TraceSnapshot>> QuerySpansFromConnectionAsync(string connectionString, string trimmedId, CancellationToken cancellationToken)
    {
        using var conn = OpenConnection(connectionString);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json FROM traces WHERE trace_id = $id COLLATE NOCASE ORDER BY start_timestamp_utc ASC;";
        cmd.Parameters.AddWithValue("$id", trimmedId);
        return await ReadTracesAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesInRangeAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        string? serviceName = null,
        string? environment = null,
        string? instanceId = null,
        int limit = 5000,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) return Array.Empty<TraceSnapshot>();

        var safeLimit = Math.Max(1, Math.Min(10000, limit));
        var conns = ResolveTelemetryConnections(fromUtc, toUtc, newestFirst: true);
        var results = new List<TraceSnapshot>(Math.Min(safeLimit, 512));

        var where = new StringBuilder("WHERE 1=1");
        var parameters = new List<(string, object)>();

        if (fromUtc.HasValue)
        {
            where.Append(" AND start_timestamp_utc >= $from");
            parameters.Add(("$from", FormatUtc(fromUtc.Value)));
        }
        if (toUtc.HasValue)
        {
            where.Append(" AND start_timestamp_utc <= $to");
            parameters.Add(("$to", FormatUtc(toUtc.Value)));
        }
        if (!string.IsNullOrWhiteSpace(serviceName))
        {
            where.Append(" AND service_name = $svc COLLATE NOCASE");
            parameters.Add(("$svc", serviceName!.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(environment))
        {
            where.Append(" AND environment = $env COLLATE NOCASE");
            parameters.Add(("$env", environment!.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(instanceId))
        {
            where.Append(" AND instance_id = $inst COLLATE NOCASE");
            parameters.Add(("$inst", instanceId!.Trim()));
        }

        var whereSql = where.ToString();

        for (var i = 0; i < conns.Count && results.Count < safeLimit; i++)
        {
            using var conn = OpenConnection(conns[i]);
            using var cmd = conn.CreateCommand();
            BindParameters(cmd, parameters);
            cmd.CommandText = $"SELECT payload_json FROM traces {whereSql} ORDER BY start_timestamp_utc DESC LIMIT $limit;";
            cmd.Parameters.AddWithValue("$limit", safeLimit - results.Count);

            results.AddRange(await ReadTracesAsync(cmd, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    public async ValueTask<IReadOnlyList<TraceSnapshot>> SearchTracesAsync(string query, CancellationToken cancellationToken = default)
    {
        var paged = await QueryTracesAsync(new TraceQueryOptions { Query = query ?? string.Empty, Page = 1, PageSize = 100 }, cancellationToken).ConfigureAwait(false);
        return paged.Items;
    }

    public async ValueTask StoreLogsBatchAsync(IReadOnlyList<LogRecord> logs, CancellationToken cancellationToken = default)
    {
        if (_disposed || logs is null || logs.Count == 0) return;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_partitioned)
            {
                using var conn = OpenMetaConnection();
                await InsertLogsIntoConnectionAsync(conn, logs, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var byDay = new Dictionary<string, List<LogRecord>>(2, StringComparer.Ordinal);
                for (var i = 0; i < logs.Count; i++)
                {
                    var l = logs[i];
                    if (l is null) continue;
                    var ts = l.TimestampUtc.Kind == DateTimeKind.Utc ? l.TimestampUtc : l.TimestampUtc.ToUniversalTime();
                    var dayKey = ts.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (!byDay.TryGetValue(dayKey, out var bucket))
                    {
                        bucket = new List<LogRecord>();
                        byDay[dayKey] = bucket;
                    }
                    bucket.Add(l);
                }

                foreach (var kv in byDay)
                {
                    var partition = GetOrCreatePartition(kv.Value[0].TimestampUtc);
                    using var conn = OpenPartitionForWrite(partition);
                    await InsertLogsIntoConnectionAsync(conn, kv.Value, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task InsertLogsIntoConnectionAsync(SqliteConnection conn, IReadOnlyList<LogRecord> logs, CancellationToken cancellationToken)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
INSERT OR REPLACE INTO logs (
    id, timestamp_utc, severity, category, event_id, service_name, environment, instance_id,
    trace_id, span_id, correlation_id, endpoint, message, has_error, exception_type, exception_message, search_text, payload_json
) VALUES (
    $id, $ts, $sev, $cat, $evId, $svc, $env, $inst,
    $tid, $sid, $cid, $ep, $msg, $err, $exType, $exMsg, $search, $json
);";

        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
        var pSev = cmd.Parameters.Add("$sev", SqliteType.Integer);
        var pCat = cmd.Parameters.Add("$cat", SqliteType.Text);
        var pEvId = cmd.Parameters.Add("$evId", SqliteType.Integer);
        var pSvc = cmd.Parameters.Add("$svc", SqliteType.Text);
        var pEnv = cmd.Parameters.Add("$env", SqliteType.Text);
        var pInst = cmd.Parameters.Add("$inst", SqliteType.Text);
        var pTid = cmd.Parameters.Add("$tid", SqliteType.Text);
        var pSid = cmd.Parameters.Add("$sid", SqliteType.Text);
        var pCid = cmd.Parameters.Add("$cid", SqliteType.Text);
        var pEp = cmd.Parameters.Add("$ep", SqliteType.Text);
        var pMsg = cmd.Parameters.Add("$msg", SqliteType.Text);
        var pErr = cmd.Parameters.Add("$err", SqliteType.Integer);
        var pExType = cmd.Parameters.Add("$exType", SqliteType.Text);
        var pExMsg = cmd.Parameters.Add("$exMsg", SqliteType.Text);
        var pSearch = cmd.Parameters.Add("$search", SqliteType.Text);
        var pJson = cmd.Parameters.Add("$json", SqliteType.Blob);
        cmd.Prepare();

        for (var i = 0; i < logs.Count; i++)
        {
            var l = logs[i];
            if (l is null) continue;

            pId.Value = string.IsNullOrEmpty(l.Id) ? Guid.NewGuid().ToString("N") : l.Id;
            pTs.Value = FormatUtc(l.TimestampUtc);
            pSev.Value = (int)l.Severity;
            pCat.Value = l.Category ?? string.Empty;
            pEvId.Value = l.EventId;
            pSvc.Value = l.ServiceName ?? string.Empty;
            pEnv.Value = l.Environment ?? string.Empty;
            pInst.Value = l.InstanceId ?? string.Empty;
            pTid.Value = l.TraceId ?? string.Empty;
            pSid.Value = l.SpanId ?? string.Empty;
            pCid.Value = l.CorrelationId ?? string.Empty;
            pEp.Value = l.Endpoint ?? string.Empty;
            pMsg.Value = l.Message ?? string.Empty;
            pErr.Value = (l.Exception != null || l.Severity >= LogSeverity.Error) ? 1 : 0;
            pExType.Value = l.Exception?.Type ?? string.Empty;
            pExMsg.Value = l.Exception?.Message ?? string.Empty;
            pSearch.Value = BuildLogSearchText(l);
            pJson.Value = EncodePayload(JsonSerializer.Serialize(l, RuntimeLensJsonContext.Default.LogRecord));

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        tx.Commit();
    }

    public async ValueTask<PagedQueryResult<LogRecord>> QueryLogsAsync(LogQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        if (_disposed) return new PagedQueryResult<LogRecord>();
        queryOptions ??= new LogQueryOptions();

        var page = Math.Max(1, queryOptions.Page);
        var pageSize = Math.Max(5, Math.Min(200, queryOptions.PageSize));
        var offset = (page - 1) * pageSize;

        var sortKey = queryOptions.SortBy?.ToLowerInvariant() ?? "timestamp";
        var isTsSort = sortKey != "severity" && sortKey != "category";
        var orderCol = sortKey switch
        {
            "severity" => "severity",
            "category" => "category",
            _ => "timestamp_utc"
        };
        var dir = queryOptions.SortDescending ? "DESC" : "ASC";

        var conns = ResolveTelemetryConnections(queryOptions.FromUtc, queryOptions.ToUtc, newestFirst: queryOptions.SortDescending);
        if (conns.Count == 0)
        {
            return new PagedQueryResult<LogRecord> { Page = page, PageSize = pageSize };
        }

        var (whereSql, parameters) = BuildLogWhereClause(queryOptions);

        var totalCount = 0;
        if (isTsSort)
        {
            var items = new List<LogRecord>(pageSize);
            var skipRemaining = offset;

            for (var i = 0; i < conns.Count; i++)
            {
                using var conn = OpenConnection(conns[i]);
                using var countCmd = conn.CreateCommand();
                BindParameters(countCmd, parameters);
                countCmd.CommandText = $"SELECT COUNT(1) FROM logs {whereSql};";
                var partCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
                totalCount += partCount;

                if (partCount == 0 || items.Count >= pageSize) continue;
                if (skipRemaining >= partCount)
                {
                    skipRemaining -= partCount;
                    continue;
                }

                var take = pageSize - items.Count;
                using var dataCmd = conn.CreateCommand();
                BindParameters(dataCmd, parameters);
                dataCmd.CommandText = $"SELECT payload_json FROM logs {whereSql} ORDER BY timestamp_utc {dir} LIMIT $limit OFFSET $offset;";
                dataCmd.Parameters.AddWithValue("$limit", take);
                dataCmd.Parameters.AddWithValue("$offset", skipRemaining);
                skipRemaining = 0;

                items.AddRange(await ReadLogsAsync(dataCmd, cancellationToken).ConfigureAwait(false));
            }

            return new PagedQueryResult<LogRecord>
            {
                Items = items,
                TotalCount = totalCount,
                Page = page,
                PageSize = pageSize
            };
        }

        var merged = new List<LogRecord>();
        var topK = Math.Min(2000, offset + pageSize);
        for (var i = 0; i < conns.Count; i++)
        {
            using var conn = OpenConnection(conns[i]);
            using var countCmd = conn.CreateCommand();
            BindParameters(countCmd, parameters);
            countCmd.CommandText = $"SELECT COUNT(1) FROM logs {whereSql};";
            var partCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            totalCount += partCount;
            if (partCount == 0) continue;

            using var dataCmd = conn.CreateCommand();
            BindParameters(dataCmd, parameters);
            dataCmd.CommandText = $"SELECT payload_json FROM logs {whereSql} ORDER BY {orderCol} {dir}, timestamp_utc DESC LIMIT $limit;";
            dataCmd.Parameters.AddWithValue("$limit", topK);
            merged.AddRange(await ReadLogsAsync(dataCmd, cancellationToken).ConfigureAwait(false));
        }

        IEnumerable<LogRecord> ordered = sortKey == "severity"
            ? (queryOptions.SortDescending ? merged.OrderByDescending(x => x.Severity).ThenByDescending(x => x.TimestampUtc) : merged.OrderBy(x => x.Severity).ThenByDescending(x => x.TimestampUtc))
            : (queryOptions.SortDescending ? merged.OrderByDescending(x => x.Category, StringComparer.OrdinalIgnoreCase) : merged.OrderBy(x => x.Category, StringComparer.OrdinalIgnoreCase));

        return new PagedQueryResult<LogRecord>
        {
            Items = ordered.Skip(offset).Take(pageSize).ToList(),
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    private static (string WhereSql, List<(string Name, object Value)> Parameters) BuildLogWhereClause(LogQueryOptions queryOptions)
    {
        var where = new StringBuilder("WHERE 1=1");
        var parameters = new List<(string, object)>();

        if (queryOptions.FromUtc.HasValue)
        {
            where.Append(" AND timestamp_utc >= $from");
            parameters.Add(("$from", FormatUtc(queryOptions.FromUtc.Value)));
        }
        if (queryOptions.ToUtc.HasValue)
        {
            where.Append(" AND timestamp_utc <= $to");
            parameters.Add(("$to", FormatUtc(queryOptions.ToUtc.Value)));
        }
        if (queryOptions.Severity.HasValue)
        {
            where.Append(" AND severity = $sev");
            parameters.Add(("$sev", (int)queryOptions.Severity.Value));
        }
        else if (queryOptions.MinSeverity.HasValue)
        {
            where.Append(" AND severity >= $minSev");
            parameters.Add(("$minSev", (int)queryOptions.MinSeverity.Value));
        }
        if (queryOptions.OnlyErrors)
        {
            where.Append(" AND has_error = 1");
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.Category))
        {
            where.Append(" AND category LIKE $cat");
            parameters.Add(("$cat", $"%{queryOptions.Category.Trim()}%"));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.ServiceName))
        {
            where.Append(" AND service_name = $svc COLLATE NOCASE");
            parameters.Add(("$svc", queryOptions.ServiceName.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.Environment))
        {
            where.Append(" AND environment = $env COLLATE NOCASE");
            parameters.Add(("$env", queryOptions.Environment.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.InstanceId))
        {
            where.Append(" AND instance_id = $inst COLLATE NOCASE");
            parameters.Add(("$inst", queryOptions.InstanceId.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.TraceId))
        {
            where.Append(" AND (trace_id = $tid COLLATE NOCASE OR correlation_id = $tid COLLATE NOCASE)");
            parameters.Add(("$tid", queryOptions.TraceId.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.CorrelationId))
        {
            where.Append(" AND correlation_id = $cid COLLATE NOCASE");
            parameters.Add(("$cid", queryOptions.CorrelationId.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.Endpoint))
        {
            where.Append(" AND endpoint LIKE $ep");
            parameters.Add(("$ep", $"%{queryOptions.Endpoint.Trim()}%"));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.Query))
        {
            where.Append(" AND (message LIKE $qLike OR category LIKE $qLike OR trace_id = $qExact COLLATE NOCASE OR exception_message LIKE $qLike OR search_text LIKE $qLike)");
            var q = queryOptions.Query.Trim();
            parameters.Add(("$qExact", q));
            parameters.Add(("$qLike", $"%{q}%"));
        }

        return (where.ToString(), parameters);
    }

    public async ValueTask StoreMetricsBatchAsync(IReadOnlyList<MetricPoint> metrics, CancellationToken cancellationToken = default)
    {
        if (_disposed || metrics is null || metrics.Count == 0) return;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_partitioned)
            {
                using var conn = OpenMetaConnection();
                await InsertMetricsIntoConnectionAsync(conn, metrics, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var byDay = new Dictionary<string, List<MetricPoint>>(2, StringComparer.Ordinal);
                for (var i = 0; i < metrics.Count; i++)
                {
                    var m = metrics[i];
                    if (m is null || string.IsNullOrWhiteSpace(m.Name)) continue;
                    var ts = m.TimestampUtc.Kind == DateTimeKind.Utc ? m.TimestampUtc : m.TimestampUtc.ToUniversalTime();
                    var dayKey = ts.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (!byDay.TryGetValue(dayKey, out var bucket))
                    {
                        bucket = new List<MetricPoint>();
                        byDay[dayKey] = bucket;
                    }
                    bucket.Add(m);
                }

                foreach (var kv in byDay)
                {
                    var partition = GetOrCreatePartition(kv.Value[0].TimestampUtc);
                    using var conn = OpenPartitionForWrite(partition);
                    await InsertMetricsIntoConnectionAsync(conn, kv.Value, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task InsertMetricsIntoConnectionAsync(SqliteConnection conn, IReadOnlyList<MetricPoint> metrics, CancellationToken cancellationToken)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
INSERT OR REPLACE INTO metrics (id, timestamp_utc, name, metric_type, value, unit, service_name, environment, instance_id, payload_json)
VALUES ($id, $ts, $name, $type, $val, $unit, $svc, $env, $inst, $json);";

        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pType = cmd.Parameters.Add("$type", SqliteType.Integer);
        var pVal = cmd.Parameters.Add("$val", SqliteType.Real);
        var pUnit = cmd.Parameters.Add("$unit", SqliteType.Text);
        var pSvc = cmd.Parameters.Add("$svc", SqliteType.Text);
        var pEnv = cmd.Parameters.Add("$env", SqliteType.Text);
        var pInst = cmd.Parameters.Add("$inst", SqliteType.Text);
        var pJson = cmd.Parameters.Add("$json", SqliteType.Blob);
        cmd.Prepare();

        for (var i = 0; i < metrics.Count; i++)
        {
            var m = metrics[i];
            if (m is null || string.IsNullOrWhiteSpace(m.Name)) continue;

            pId.Value = string.IsNullOrEmpty(m.Id) ? Guid.NewGuid().ToString("N") : m.Id;
            pTs.Value = FormatUtc(m.TimestampUtc);
            pName.Value = m.Name;
            pType.Value = (int)m.Type;
            pVal.Value = m.Value;
            pUnit.Value = m.Unit ?? string.Empty;
            pSvc.Value = m.ServiceName ?? string.Empty;
            pEnv.Value = m.Environment ?? string.Empty;
            pInst.Value = m.InstanceId ?? string.Empty;
            pJson.Value = EncodePayload(JsonSerializer.Serialize(m, RuntimeLensJsonContext.Default.MetricPoint));

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        tx.Commit();
    }

    public async ValueTask<IReadOnlyList<MetricPoint>> QueryMetricsAsync(MetricQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        if (_disposed) return Array.Empty<MetricPoint>();
        queryOptions ??= new MetricQueryOptions();

        var limit = Math.Max(1, Math.Min(5000, queryOptions.Limit));
        var conns = ResolveTelemetryConnections(queryOptions.FromUtc, queryOptions.ToUtc, newestFirst: true);
        var items = new List<MetricPoint>();

        var where = new StringBuilder("WHERE 1=1");
        var parameters = new List<(string, object)>();

        if (!string.IsNullOrWhiteSpace(queryOptions.Name))
        {
            where.Append(" AND name = $name COLLATE NOCASE");
            parameters.Add(("$name", queryOptions.Name.Trim()));
        }
        if (queryOptions.FromUtc.HasValue)
        {
            where.Append(" AND timestamp_utc >= $from");
            parameters.Add(("$from", FormatUtc(queryOptions.FromUtc.Value)));
        }
        if (queryOptions.ToUtc.HasValue)
        {
            where.Append(" AND timestamp_utc <= $to");
            parameters.Add(("$to", FormatUtc(queryOptions.ToUtc.Value)));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.ServiceName))
        {
            where.Append(" AND service_name = $svc COLLATE NOCASE");
            parameters.Add(("$svc", queryOptions.ServiceName.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.Environment))
        {
            where.Append(" AND environment = $env COLLATE NOCASE");
            parameters.Add(("$env", queryOptions.Environment.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.InstanceId))
        {
            where.Append(" AND instance_id = $inst COLLATE NOCASE");
            parameters.Add(("$inst", queryOptions.InstanceId.Trim()));
        }

        var whereSql = where.ToString();

        for (var i = 0; i < conns.Count && items.Count < limit; i++)
        {
            using var conn = OpenConnection(conns[i]);
            using var cmd = conn.CreateCommand();
            BindParameters(cmd, parameters);
            cmd.CommandText = $"SELECT payload_json FROM metrics {whereSql} ORDER BY timestamp_utc DESC LIMIT $limit;";
            cmd.Parameters.AddWithValue("$limit", limit - items.Count);

            using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var pt = JsonSerializer.Deserialize(DecodePayload(reader, 0), RuntimeLensJsonContext.Default.MetricPoint);
                if (pt != null) items.Add(pt);
            }
        }

        items.Reverse();
        return items;
    }

    public async ValueTask<IReadOnlyList<string>> GetMetricNamesAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return Array.Empty<string>();

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var conns = ResolveTelemetryConnections(null, null, newestFirst: true);
        // Inspect recent 31 partitions at most for fast metric discovery
        var scanCount = Math.Min(conns.Count, 31);

        for (var i = 0; i < scanCount; i++)
        {
            using var conn = OpenConnection(conns[i]);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT name FROM metrics;";
            using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                names.Add(reader.GetString(0));
            }
        }

        var list = names.ToList();
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    public async ValueTask StoreRuntimeSnapshotsBatchAsync(IReadOnlyList<RuntimeMetricsSnapshot> snapshots, CancellationToken cancellationToken = default)
    {
        if (_disposed || snapshots is null || snapshots.Count == 0) return;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_partitioned)
            {
                using var conn = OpenMetaConnection();
                await InsertRuntimeIntoConnectionAsync(conn, snapshots, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var byDay = new Dictionary<string, List<RuntimeMetricsSnapshot>>(2, StringComparer.Ordinal);
                for (var i = 0; i < snapshots.Count; i++)
                {
                    var r = snapshots[i];
                    if (r is null) continue;
                    var ts = r.TimestampUtc.Kind == DateTimeKind.Utc ? r.TimestampUtc : r.TimestampUtc.ToUniversalTime();
                    var dayKey = ts.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (!byDay.TryGetValue(dayKey, out var bucket))
                    {
                        bucket = new List<RuntimeMetricsSnapshot>();
                        byDay[dayKey] = bucket;
                    }
                    bucket.Add(r);
                }

                foreach (var kv in byDay)
                {
                    var partition = GetOrCreatePartition(kv.Value[0].TimestampUtc);
                    using var conn = OpenPartitionForWrite(partition);
                    await InsertRuntimeIntoConnectionAsync(conn, kv.Value, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task InsertRuntimeIntoConnectionAsync(SqliteConnection conn, IReadOnlyList<RuntimeMetricsSnapshot> snapshots, CancellationToken cancellationToken)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
INSERT OR REPLACE INTO runtime_snapshots (id, timestamp_utc, service_name, environment, instance_id, cpu_percent, working_set_bytes, managed_heap_bytes, payload_json)
VALUES ($id, $ts, $svc, $env, $inst, $cpu, $ws, $heap, $json);";

        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
        var pSvc = cmd.Parameters.Add("$svc", SqliteType.Text);
        var pEnv = cmd.Parameters.Add("$env", SqliteType.Text);
        var pInst = cmd.Parameters.Add("$inst", SqliteType.Text);
        var pCpu = cmd.Parameters.Add("$cpu", SqliteType.Real);
        var pWs = cmd.Parameters.Add("$ws", SqliteType.Integer);
        var pHeap = cmd.Parameters.Add("$heap", SqliteType.Integer);
        var pJson = cmd.Parameters.Add("$json", SqliteType.Blob);
        cmd.Prepare();

        for (var i = 0; i < snapshots.Count; i++)
        {
            var r = snapshots[i];
            if (r is null) continue;

            pId.Value = string.IsNullOrEmpty(r.Id) ? Guid.NewGuid().ToString("N") : r.Id;
            pTs.Value = FormatUtc(r.TimestampUtc);
            pSvc.Value = r.ServiceName ?? string.Empty;
            pEnv.Value = r.Environment ?? string.Empty;
            pInst.Value = r.InstanceId ?? string.Empty;
            pCpu.Value = r.CpuUsagePercent;
            pWs.Value = r.WorkingSetBytes;
            pHeap.Value = r.ManagedHeapBytes;
            pJson.Value = EncodePayload(JsonSerializer.Serialize(r, RuntimeLensJsonContext.Default.RuntimeMetricsSnapshot));

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        tx.Commit();
    }

    public async ValueTask<IReadOnlyList<RuntimeMetricsSnapshot>> GetRuntimeSnapshotsAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        string? serviceName = null,
        string? environment = null,
        string? instanceId = null,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) return Array.Empty<RuntimeMetricsSnapshot>();

        var safeLimit = Math.Max(1, Math.Min(2000, limit));
        var conns = ResolveTelemetryConnections(fromUtc, toUtc, newestFirst: true);
        var items = new List<RuntimeMetricsSnapshot>();

        var where = new StringBuilder("WHERE 1=1");
        var parameters = new List<(string, object)>();

        if (fromUtc.HasValue)
        {
            where.Append(" AND timestamp_utc >= $from");
            parameters.Add(("$from", FormatUtc(fromUtc.Value)));
        }
        if (toUtc.HasValue)
        {
            where.Append(" AND timestamp_utc <= $to");
            parameters.Add(("$to", FormatUtc(toUtc.Value)));
        }
        if (!string.IsNullOrWhiteSpace(serviceName))
        {
            where.Append(" AND service_name = $svc COLLATE NOCASE");
            parameters.Add(("$svc", serviceName!.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(environment))
        {
            where.Append(" AND environment = $env COLLATE NOCASE");
            parameters.Add(("$env", environment!.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(instanceId))
        {
            where.Append(" AND instance_id = $inst COLLATE NOCASE");
            parameters.Add(("$inst", instanceId!.Trim()));
        }

        var whereSql = where.ToString();

        for (var i = 0; i < conns.Count && items.Count < safeLimit; i++)
        {
            using var conn = OpenConnection(conns[i]);
            using var cmd = conn.CreateCommand();
            BindParameters(cmd, parameters);
            cmd.CommandText = $"SELECT payload_json FROM runtime_snapshots {whereSql} ORDER BY timestamp_utc DESC LIMIT $limit;";
            cmd.Parameters.AddWithValue("$limit", safeLimit - items.Count);

            using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var snap = JsonSerializer.Deserialize(DecodePayload(reader, 0), RuntimeLensJsonContext.Default.RuntimeMetricsSnapshot);
                if (snap != null) items.Add(snap);
            }
        }

        items.Reverse();
        return items;
    }

    public async ValueTask StoreAlertAsync(DiagnosticAlert alert, CancellationToken cancellationToken = default)
    {
        if (_disposed || alert is null) return;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT OR REPLACE INTO alert_history (id, rule_id, rule_name, severity, state, trace_id, service_name, timestamp_utc, payload_json)
VALUES ($id, $rid, $rname, $sev, $state, $tid, $svc, $ts, $json);";
            cmd.Parameters.AddWithValue("$id", string.IsNullOrEmpty(alert.Id) ? Guid.NewGuid().ToString("N") : alert.Id);
            cmd.Parameters.AddWithValue("$rid", alert.RuleId ?? string.Empty);
            cmd.Parameters.AddWithValue("$rname", alert.RuleName ?? string.Empty);
            cmd.Parameters.AddWithValue("$sev", (int)alert.Severity);
            cmd.Parameters.AddWithValue("$state", (int)alert.State);
            cmd.Parameters.AddWithValue("$tid", alert.TraceId ?? string.Empty);
            cmd.Parameters.AddWithValue("$svc", alert.ServiceName ?? string.Empty);
            cmd.Parameters.AddWithValue("$ts", FormatUtc(alert.TimestampUtc));
            cmd.Parameters.AddWithValue("$json", EncodePayload(JsonSerializer.Serialize(alert, RuntimeLensJsonContext.Default.DiagnosticAlert)));

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask<bool> UpdateAlertStateAsync(string alertId, AlertState newState, string? acknowledgedBy = null, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(alertId)) return false;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var selectCmd = conn.CreateCommand();
            selectCmd.CommandText = "SELECT payload_json FROM alert_history WHERE id = $id LIMIT 1;";
            selectCmd.Parameters.AddWithValue("$id", alertId.Trim());

            DiagnosticAlert? alert = null;
            using (var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    alert = JsonSerializer.Deserialize(DecodePayload(reader, 0), RuntimeLensJsonContext.Default.DiagnosticAlert);
                }
            }

            if (alert is null) return false;

            alert.State = newState;
            if (newState == AlertState.Acknowledged)
            {
                alert.AcknowledgedAtUtc = DateTime.UtcNow;
                alert.AcknowledgedBy = acknowledgedBy ?? "dashboard";
            }
            else if (newState == AlertState.Resolved)
            {
                alert.ResolvedAtUtc = DateTime.UtcNow;
            }

            using var updateCmd = conn.CreateCommand();
            updateCmd.CommandText = "UPDATE alert_history SET state = $state, payload_json = $json WHERE id = $id;";
            updateCmd.Parameters.AddWithValue("$state", (int)newState);
            updateCmd.Parameters.AddWithValue("$json", EncodePayload(JsonSerializer.Serialize(alert, RuntimeLensJsonContext.Default.DiagnosticAlert)));
            updateCmd.Parameters.AddWithValue("$id", alert.Id);

            return await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask<IReadOnlyList<DiagnosticAlert>> QueryAlertsAsync(AlertQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        if (_disposed) return Array.Empty<DiagnosticAlert>();
        queryOptions ??= new AlertQueryOptions();

        var where = new StringBuilder("WHERE 1=1");
        using var conn = OpenMetaConnection();
        using var cmd = conn.CreateCommand();

        if (queryOptions.State.HasValue)
        {
            where.Append(" AND state = $state");
            cmd.Parameters.AddWithValue("$state", (int)queryOptions.State.Value);
        }
        if (queryOptions.Severity.HasValue)
        {
            where.Append(" AND severity = $sev");
            cmd.Parameters.AddWithValue("$sev", (int)queryOptions.Severity.Value);
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.RuleId))
        {
            where.Append(" AND rule_id = $rid COLLATE NOCASE");
            cmd.Parameters.AddWithValue("$rid", queryOptions.RuleId.Trim());
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.ServiceName))
        {
            where.Append(" AND service_name = $svc COLLATE NOCASE");
            cmd.Parameters.AddWithValue("$svc", queryOptions.ServiceName.Trim());
        }
        if (queryOptions.FromUtc.HasValue)
        {
            where.Append(" AND timestamp_utc >= $from");
            cmd.Parameters.AddWithValue("$from", FormatUtc(queryOptions.FromUtc.Value));
        }
        if (queryOptions.ToUtc.HasValue)
        {
            where.Append(" AND timestamp_utc <= $to");
            cmd.Parameters.AddWithValue("$to", FormatUtc(queryOptions.ToUtc.Value));
        }

        cmd.CommandText = $"SELECT payload_json FROM alert_history {where} ORDER BY timestamp_utc DESC LIMIT $limit;";
        cmd.Parameters.AddWithValue("$limit", Math.Max(1, Math.Min(1000, queryOptions.Limit)));

        var items = new List<DiagnosticAlert>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var alert = JsonSerializer.Deserialize(DecodePayload(reader, 0), RuntimeLensJsonContext.Default.DiagnosticAlert);
            if (alert != null) items.Add(alert);
        }
        return items;
    }

    public async ValueTask<IReadOnlyList<DashboardDefinition>> GetDashboardsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return Array.Empty<DashboardDefinition>();

        using var conn = OpenMetaConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT definition_json FROM dashboards ORDER BY sort_order ASC, name COLLATE NOCASE ASC;";

        var list = new List<DashboardDefinition>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var dash = JsonSerializer.Deserialize(reader.GetString(0), RuntimeLensJsonContext.Default.DashboardDefinition);
            if (dash != null) list.Add(dash);
        }
        return list;
    }

    public async ValueTask<DashboardDefinition?> GetDashboardByIdAsync(string dashboardId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(dashboardId)) return null;

        using var conn = OpenMetaConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT definition_json FROM dashboards WHERE id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", dashboardId.Trim());

        var json = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return json != null ? JsonSerializer.Deserialize(json, RuntimeLensJsonContext.Default.DashboardDefinition) : null;
    }

    public async ValueTask SaveDashboardAsync(DashboardDefinition dashboard, CancellationToken cancellationToken = default)
    {
        if (_disposed || dashboard is null) return;

        if (string.IsNullOrWhiteSpace(dashboard.Id)) dashboard.Id = Guid.NewGuid().ToString("N");
        dashboard.UpdatedAtUtc = DateTime.UtcNow;
        if (dashboard.CreatedAtUtc == default) dashboard.CreatedAtUtc = dashboard.UpdatedAtUtc;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var tx = conn.BeginTransaction();
            UpsertDashboardInternal(conn, tx, dashboard);
            tx.Commit();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask<bool> DeleteDashboardAsync(string dashboardId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(dashboardId)) return false;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM dashboards WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", dashboardId.Trim());
            return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask<IReadOnlyList<DashboardUser>> GetUsersAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return Array.Empty<DashboardUser>();

        using var conn = OpenMetaConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT id, username, display_name, password_hash, password_salt, role, is_root, is_active, created_at_utc, updated_at_utc, last_login_at_utc, all_services_access, allowed_services_json
FROM users
ORDER BY is_root DESC, created_at_utc ASC;";

        var list = new List<DashboardUser>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadUserRow(reader));
        }
        return list;
    }

    public async ValueTask<DashboardUser?> GetUserByIdAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(userId)) return null;

        using var conn = OpenMetaConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT id, username, display_name, password_hash, password_salt, role, is_root, is_active, created_at_utc, updated_at_utc, last_login_at_utc, all_services_access, allowed_services_json
FROM users WHERE id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", userId.Trim());

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadUserRow(reader) : null;
    }

    public async ValueTask<DashboardUser?> GetUserByUsernameAsync(string username, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(username)) return null;

        using var conn = OpenMetaConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT id, username, display_name, password_hash, password_salt, role, is_root, is_active, created_at_utc, updated_at_utc, last_login_at_utc, all_services_access, allowed_services_json
FROM users WHERE username = $u COLLATE NOCASE LIMIT 1;";
        cmd.Parameters.AddWithValue("$u", username.Trim());

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadUserRow(reader) : null;
    }

    public async ValueTask SaveUserAsync(DashboardUser user, CancellationToken cancellationToken = default)
    {
        if (_disposed || user is null || string.IsNullOrWhiteSpace(user.Username)) return;

        if (string.IsNullOrWhiteSpace(user.Id)) user.Id = Guid.NewGuid().ToString("N");
        var now = DateTime.UtcNow;
        if (user.CreatedAtUtc == default) user.CreatedAtUtc = now;
        user.UpdatedAtUtc = now;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var cmd = conn.CreateCommand();
            var effectiveAllServices = user.IsRoot || user.AllServicesAccess;
            var normalizedServices = effectiveAllServices
                ? new List<string>()
                : (user.AllowedServices ?? new List<string>())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                    .ToList();

            cmd.CommandText = @"
INSERT OR REPLACE INTO users (
    id, username, display_name, password_hash, password_salt, role, is_root, is_active, all_services_access, allowed_services_json, created_at_utc, updated_at_utc, last_login_at_utc
) VALUES (
    $id, $u, $dn, $ph, $ps, $role, $root, $active, $allSvc, $allowedSvc, $created, $updated, $lastLogin
);";
            cmd.Parameters.AddWithValue("$id", user.Id);
            cmd.Parameters.AddWithValue("$u", user.Username.Trim());
            cmd.Parameters.AddWithValue("$dn", user.DisplayName ?? string.Empty);
            cmd.Parameters.AddWithValue("$ph", user.PasswordHash ?? string.Empty);
            cmd.Parameters.AddWithValue("$ps", user.PasswordSalt ?? string.Empty);
            cmd.Parameters.AddWithValue("$role", (int)user.Role);
            cmd.Parameters.AddWithValue("$root", user.IsRoot ? 1 : 0);
            cmd.Parameters.AddWithValue("$active", user.IsActive ? 1 : 0);
            cmd.Parameters.AddWithValue("$allSvc", effectiveAllServices ? 1 : 0);
            cmd.Parameters.AddWithValue("$allowedSvc", JsonSerializer.Serialize(normalizedServices, RuntimeLensJsonContext.Default.ListString));
            cmd.Parameters.AddWithValue("$created", FormatUtc(user.CreatedAtUtc));
            cmd.Parameters.AddWithValue("$updated", FormatUtc(user.UpdatedAtUtc));
            cmd.Parameters.AddWithValue("$lastLogin", user.LastLoginAtUtc.HasValue ? (object)FormatUtc(user.LastLoginAtUtc.Value) : DBNull.Value);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask<bool> DeleteUserAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(userId)) return false;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var cmd = conn.CreateCommand();
            // Root user can never be deleted at the storage layer either
            cmd.CommandText = "DELETE FROM users WHERE id = $id AND is_root = 0;";
            cmd.Parameters.AddWithValue("$id", userId.Trim());
            return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask StoreAuditEntryAsync(DashboardAuditEntry entry, CancellationToken cancellationToken = default)
    {
        if (_disposed || entry is null) return;
        if (string.IsNullOrWhiteSpace(entry.Id)) entry.Id = Guid.NewGuid().ToString("N");
        if (entry.TimestampUtc == default) entry.TimestampUtc = DateTime.UtcNow;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT OR REPLACE INTO audit_logs (id, timestamp_utc, username, role, action, target, details, ip_address, success)
VALUES ($id, $ts, $u, $role, $act, $tgt, $det, $ip, $ok);";
            cmd.Parameters.AddWithValue("$id", entry.Id);
            cmd.Parameters.AddWithValue("$ts", FormatUtc(entry.TimestampUtc));
            cmd.Parameters.AddWithValue("$u", entry.Username ?? string.Empty);
            cmd.Parameters.AddWithValue("$role", entry.Role ?? string.Empty);
            cmd.Parameters.AddWithValue("$act", entry.Action ?? string.Empty);
            cmd.Parameters.AddWithValue("$tgt", entry.Target ?? string.Empty);
            cmd.Parameters.AddWithValue("$det", entry.Details ?? string.Empty);
            cmd.Parameters.AddWithValue("$ip", entry.IpAddress ?? string.Empty);
            cmd.Parameters.AddWithValue("$ok", entry.Success ? 1 : 0);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask<PagedQueryResult<DashboardAuditEntry>> QueryAuditEntriesAsync(AuditQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        if (_disposed) return new PagedQueryResult<DashboardAuditEntry>();
        queryOptions ??= new AuditQueryOptions();

        var page = Math.Max(1, queryOptions.Page);
        var pageSize = Math.Max(5, Math.Min(200, queryOptions.PageSize));
        var offset = (page - 1) * pageSize;

        var where = new StringBuilder("WHERE 1=1");
        var parameters = new List<(string, object)>();

        if (!string.IsNullOrWhiteSpace(queryOptions.Username))
        {
            where.Append(" AND username = $u COLLATE NOCASE");
            parameters.Add(("$u", queryOptions.Username.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.Action))
        {
            where.Append(" AND action = $act COLLATE NOCASE");
            parameters.Add(("$act", queryOptions.Action.Trim()));
        }
        if (queryOptions.FromUtc.HasValue)
        {
            where.Append(" AND timestamp_utc >= $from");
            parameters.Add(("$from", FormatUtc(queryOptions.FromUtc.Value)));
        }
        if (queryOptions.ToUtc.HasValue)
        {
            where.Append(" AND timestamp_utc <= $to");
            parameters.Add(("$to", FormatUtc(queryOptions.ToUtc.Value)));
        }
        if (!string.IsNullOrWhiteSpace(queryOptions.Query))
        {
            where.Append(" AND (username LIKE $q OR action LIKE $q OR target LIKE $q OR details LIKE $q OR ip_address LIKE $q)");
            parameters.Add(("$q", $"%{queryOptions.Query.Trim()}%"));
        }

        using var conn = OpenMetaConnection();
        using var countCmd = conn.CreateCommand();
        using var dataCmd = conn.CreateCommand();
        BindParameters(countCmd, parameters);
        BindParameters(dataCmd, parameters);

        countCmd.CommandText = $"SELECT COUNT(1) FROM audit_logs {where};";
        var total = Convert.ToInt32(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);

        dataCmd.CommandText = $"SELECT id, timestamp_utc, username, role, action, target, details, ip_address, success FROM audit_logs {where} ORDER BY timestamp_utc DESC LIMIT $limit OFFSET $offset;";
        dataCmd.Parameters.AddWithValue("$limit", pageSize);
        dataCmd.Parameters.AddWithValue("$offset", offset);

        var items = new List<DashboardAuditEntry>(pageSize);
        using var reader = await dataCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            DateTime.TryParse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var ts);
            items.Add(new DashboardAuditEntry
            {
                Id = reader.GetString(0),
                TimestampUtc = ts,
                Username = reader.GetString(2),
                Role = reader.GetString(3),
                Action = reader.GetString(4),
                Target = reader.GetString(5),
                Details = reader.GetString(6),
                IpAddress = reader.GetString(7),
                Success = reader.GetInt32(8) != 0
            });
        }

        return new PagedQueryResult<DashboardAuditEntry>
        {
            Items = items,
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        };
    }

    private static DashboardUser ReadUserRow(SqliteDataReader reader)
    {
        DateTime.TryParse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var created);
        DateTime.TryParse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var updated);
        DateTime? lastLogin = null;
        if (!reader.IsDBNull(10) && DateTime.TryParse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var ll))
        {
            lastLogin = ll;
        }

        var isRoot = reader.GetInt32(6) != 0;
        var allServicesAccess = isRoot || reader.IsDBNull(11) || reader.GetInt32(11) != 0;
        var allowedServices = new List<string>();
        if (!allServicesAccess && !reader.IsDBNull(12))
        {
            var rawJson = reader.GetString(12);
            if (!string.IsNullOrWhiteSpace(rawJson))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize(rawJson, RuntimeLensJsonContext.Default.ListString);
                    if (parsed != null) allowedServices = parsed;
                }
                catch
                {
                }
            }
        }

        return new DashboardUser
        {
            Id = reader.GetString(0),
            Username = reader.GetString(1),
            DisplayName = reader.GetString(2),
            PasswordHash = reader.GetString(3),
            PasswordSalt = reader.GetString(4),
            Role = (DashboardUserRole)reader.GetInt32(5),
            IsRoot = isRoot,
            IsActive = reader.GetInt32(7) != 0,
            AllServicesAccess = allServicesAccess,
            AllowedServices = allowedServices,
            CreatedAtUtc = created,
            UpdatedAtUtc = updated,
            LastLoginAtUtc = lastLogin
        };
    }

    public async ValueTask PurgeExpiredAsync(RetentionPolicy policy, CancellationToken cancellationToken = default)
    {
        if (_disposed || policy is null) return;

        var now = DateTime.UtcNow;
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 1. Time-based retention (O(1) instant shard deletion for fully expired daily partitions)
            if (policy.EnforceTimeRetention)
            {
                var maxWindow = MaxTimeSpan(policy.Traces, policy.Logs, policy.Metrics, policy.RuntimeSnapshots);
                var oldestAllowedUtc = now - maxWindow;

                if (_partitioned)
                {
                    var allParts = _partitions.Values.OrderBy(p => p.DayUtc).ToList();
                    foreach (var p in allParts)
                    {
                        var partitionEndUtc = p.DayUtc.AddDays(1);
                        if (partitionEndUtc <= oldestAllowedUtc)
                        {
                            // Entire UTC day is expired -> O(1) File.Delete (zero lock, zero VACUUM!)
                            DropPartitionInternal(p);
                            continue;
                        }

                        // Partial boundary day (e.g. Traces 7d vs Logs 30d): indexed DELETE only on expired tables
                        var anyExpiredInDay =
                            p.DayUtc < (now - policy.Traces) ||
                            p.DayUtc < (now - policy.Logs) ||
                            p.DayUtc < (now - policy.Metrics) ||
                            p.DayUtc < (now - policy.RuntimeSnapshots);

                        if (anyExpiredInDay && File.Exists(p.FilePath))
                        {
                            using var conn = OpenConnection(p.ConnectionString);
                            DeleteExpiredTelemetryRows(conn, now, policy);
                            RunMaintenancePragmas(conn, truncateWal: false, pages: 400);
                        }
                    }

                    if (_hasLegacyMetaTelemetry)
                    {
                        using var metaConn = OpenMetaConnection();
                        DeleteExpiredTelemetryRows(metaConn, now, policy);
                    }
                }
                else
                {
                    using var conn = OpenMetaConnection();
                    DeleteExpiredTelemetryRows(conn, now, policy);
                }

                // Purge expired alert history & hourly rollups in metadata DB
                using (var metaConn = OpenMetaConnection())
                {
                    using var tx = metaConn.BeginTransaction();
                    ExecDelete(metaConn, tx, "DELETE FROM alert_history WHERE timestamp_utc < $cutoff;", "$cutoff", FormatUtc(now - policy.Alerts));
                    ExecDelete(metaConn, tx, "DELETE FROM rollup_hourly WHERE bucket_hour_utc < $cutoff;", "$cutoff", FormatUtc(oldestAllowedUtc));
                    tx.Commit();
                }
            }

            // 2. Optional explicit row caps (disabled by default for persistent stores so GB/time caps are authoritative)
            if (policy.EnforceRowCaps)
            {
                EnforceRowCapsInternal(policy);
            }

            // 3. Disk budget enforcement with low-watermark hysteresis (single source of truth)
            var effectiveMaxBytes = _options.MaxDiskBytes ?? policy.MaxDiskBytes;
            if (effectiveMaxBytes > 0)
            {
                var ratio = ClampRatio(policy.DiskLowWatermarkRatio);
                var targetBytes = (long)(effectiveMaxBytes * ratio);
                EnforceDiskBudgetInternal(effectiveMaxBytes, targetBytes);
            }

            // Lightweight maintenance on metadata DB
            using (var metaConn = OpenMetaConnection())
            {
                RunMaintenancePragmas(metaConn, truncateWal: false, pages: 400);
            }
        }
        catch
        {
            // Retention sweep failures are isolated from host application
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static void DeleteExpiredTelemetryRows(SqliteConnection conn, DateTime now, RetentionPolicy policy)
    {
        using var tx = conn.BeginTransaction();
        ExecDelete(conn, tx, "DELETE FROM traces WHERE start_timestamp_utc < $cutoff;", "$cutoff", FormatUtc(now - policy.Traces));
        ExecDelete(conn, tx, "DELETE FROM logs WHERE timestamp_utc < $cutoff;", "$cutoff", FormatUtc(now - policy.Logs));
        ExecDelete(conn, tx, "DELETE FROM metrics WHERE timestamp_utc < $cutoff;", "$cutoff", FormatUtc(now - policy.Metrics));
        ExecDelete(conn, tx, "DELETE FROM runtime_snapshots WHERE timestamp_utc < $cutoff;", "$cutoff", FormatUtc(now - policy.RuntimeSnapshots));
        tx.Commit();
    }

    private void EnforceRowCapsInternal(RetentionPolicy policy)
    {
        if (!_partitioned)
        {
            using var conn = OpenMetaConnection();
            using var tx = conn.BeginTransaction();
            ExecIndexedCapDelete(conn, tx, "traces", "start_timestamp_utc", Math.Max(100, policy.MaxTraces));
            ExecIndexedCapDelete(conn, tx, "logs", "timestamp_utc", Math.Max(100, policy.MaxLogs));
            ExecIndexedCapDelete(conn, tx, "metrics", "timestamp_utc", Math.Max(100, policy.MaxMetrics));
            ExecIndexedCapDelete(conn, tx, "runtime_snapshots", "timestamp_utc", Math.Max(60, policy.MaxRuntimeSnapshots));
            ExecIndexedCapDelete(conn, tx, "alert_history", "timestamp_utc", Math.Max(50, policy.MaxAlerts));
            tx.Commit();
            return;
        }

        // Across daily partitions, walk newest-to-oldest and trim excess rows beyond cumulative cap
        var parts = _partitions.Values.Where(p => File.Exists(p.FilePath)).OrderByDescending(p => p.DayUtc).ToList();
        TrimPartitionedTableCap(parts, "traces", "start_timestamp_utc", Math.Max(100, policy.MaxTraces));
        TrimPartitionedTableCap(parts, "logs", "timestamp_utc", Math.Max(100, policy.MaxLogs));
        TrimPartitionedTableCap(parts, "metrics", "timestamp_utc", Math.Max(100, policy.MaxMetrics));
        TrimPartitionedTableCap(parts, "runtime_snapshots", "timestamp_utc", Math.Max(60, policy.MaxRuntimeSnapshots));

        using var metaConn = OpenMetaConnection();
        using var metaTx = metaConn.BeginTransaction();
        ExecIndexedCapDelete(metaConn, metaTx, "alert_history", "timestamp_utc", Math.Max(50, policy.MaxAlerts));
        metaTx.Commit();
    }

    private void TrimPartitionedTableCap(List<PartitionEntry> newestFirst, string table, string tsColumn, int cap)
    {
        var remaining = cap;
        for (var i = 0; i < newestFirst.Count; i++)
        {
            using var conn = OpenConnection(newestFirst[i].ConnectionString);
            using var countCmd = conn.CreateCommand();
            countCmd.CommandText = $"SELECT COUNT(1) FROM {table};";
            var count = Convert.ToInt32(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

            if (remaining <= 0)
            {
                if (count > 0)
                {
                    using var del = conn.CreateCommand();
                    del.CommandText = $"DELETE FROM {table};";
                    del.ExecuteNonQuery();
                }
            }
            else if (count > remaining)
            {
                using var tx = conn.BeginTransaction();
                ExecIndexedCapDelete(conn, tx, table, tsColumn, remaining);
                tx.Commit();
                remaining = 0;
            }
            else
            {
                remaining -= count;
            }
        }
    }

    private void EnforceDiskBudgetInternal(long maxDiskBytes, long targetBytes)
    {
        var total = GetTotalDiskBytes();
        if (total <= maxDiskBytes) return;

        // 1. Fastest path: in partitioned mode, drop oldest whole daily partition shards until below low watermark
        if (_partitioned)
        {
            var oldestFirst = _partitions.Values
                .Where(p => File.Exists(p.FilePath))
                .OrderBy(p => p.DayUtc)
                .ToList();

            var activeCount = oldestFirst.Count;
            foreach (var p in oldestFirst)
            {
                if (total <= targetBytes || activeCount <= 1) break;
                var shardSize = GetSingleDbDiskBytes(p.FilePath);
                DropPartitionInternal(p);
                activeCount--;
                total = Math.Max(0, total - shardSize);
            }

            if (total <= targetBytes) return;
        }

        // 2. Single remaining active partition (or single-file DB) still exceeds budget:
        //    Fast indexed timestamp-cutoff batch trimming + dynamic incremental vacuum + WAL truncate
        var activeConnStr = _partitioned
            ? _partitions.Values.Where(p => File.Exists(p.FilePath)).OrderByDescending(p => p.DayUtc).FirstOrDefault()?.ConnectionString
            : _metaConnectionString;

        if (string.IsNullOrEmpty(activeConnStr)) return;

        for (var attempt = 0; attempt < 4 && GetTotalDiskBytes() > targetBytes; attempt++)
        {
            using var conn = OpenConnection(activeConnStr!);
            using (var trimTx = conn.BeginTransaction())
            {
                TrimOldestPercentIndexed(conn, trimTx, "traces", "start_timestamp_utc", 0.25);
                TrimOldestPercentIndexed(conn, trimTx, "logs", "timestamp_utc", 0.25);
                TrimOldestPercentIndexed(conn, trimTx, "metrics", "timestamp_utc", 0.25);
                TrimOldestPercentIndexed(conn, trimTx, "runtime_snapshots", "timestamp_utc", 0.25);
                trimTx.Commit();
            }

            // Reclaim freed pages immediately and truncate WAL so OS file size reflects trim
            RunMaintenancePragmas(conn, truncateWal: true, pages: 16384);
        }
    }

    private static void TrimOldestPercentIndexed(SqliteConnection conn, SqliteTransaction tx, string table, string tsColumn, double fraction)
    {
        using var countCmd = conn.CreateCommand();
        countCmd.Transaction = tx;
        countCmd.CommandText = $"SELECT COUNT(1) FROM {table};";
        var total = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (total <= 1) return;

        var removeCount = Math.Max(1L, (long)(total * fraction));
        using var cutoffCmd = conn.CreateCommand();
        cutoffCmd.Transaction = tx;
        cutoffCmd.CommandText = $"SELECT {tsColumn} FROM {table} ORDER BY {tsColumn} ASC LIMIT 1 OFFSET $offset;";
        cutoffCmd.Parameters.AddWithValue("$offset", removeCount - 1);

        var cutoffObj = cutoffCmd.ExecuteScalar();
        if (cutoffObj is string cutoffTs && !string.IsNullOrEmpty(cutoffTs))
        {
            ExecDelete(conn, tx, $"DELETE FROM {table} WHERE {tsColumn} <= $cutoff;", "$cutoff", cutoffTs);
        }
    }

    private static void ExecIndexedCapDelete(SqliteConnection conn, SqliteTransaction tx, string table, string tsColumn, int cap)
    {
        using var cutoffCmd = conn.CreateCommand();
        cutoffCmd.Transaction = tx;
        cutoffCmd.CommandText = $"SELECT {tsColumn} FROM {table} ORDER BY {tsColumn} DESC LIMIT 1 OFFSET $offset;";
        cutoffCmd.Parameters.AddWithValue("$offset", Math.Max(50, cap));
        var cutoffObj = cutoffCmd.ExecuteScalar();
        if (cutoffObj is string cutoffTs && !string.IsNullOrEmpty(cutoffTs))
        {
            ExecDelete(conn, tx, $"DELETE FROM {table} WHERE {tsColumn} < $cutoff;", "$cutoff", cutoffTs);
        }
    }

    private static void ExecDelete(SqliteConnection conn, SqliteTransaction tx, string sql, string paramName, object val)
    {
        using var c = conn.CreateCommand();
        c.Transaction = tx;
        c.CommandText = sql;
        c.Parameters.AddWithValue(paramName, val);
        c.ExecuteNonQuery();
    }

    private static void RunMaintenancePragmas(SqliteConnection conn, bool truncateWal, int pages)
    {
        try
        {
            using var maint = conn.CreateCommand();
            var checkpoint = truncateWal ? "TRUNCATE" : "PASSIVE";
            maint.CommandText = $"PRAGMA incremental_vacuum({pages}); PRAGMA optimize; PRAGMA wal_checkpoint({checkpoint});";
            maint.ExecuteNonQuery();
        }
        catch
        {
        }
    }

    private void DropPartitionInternal(PartitionEntry entry)
    {
        _partitions.TryRemove(entry.DayKey, out _);

        // Release pooled OS file handles before deleting files (crucial on Windows)
        try
        {
            using var poolConn = new SqliteConnection(entry.ConnectionString);
            SqliteConnection.ClearPool(poolConn);
        }
        catch
        {
        }

        TryDeleteFile(entry.FilePath);
        TryDeleteFile(entry.FilePath + "-wal");
        TryDeleteFile(entry.FilePath + "-shm");
    }

    public async ValueTask<StorageStats> GetStorageStatsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return new StorageStats { ProviderName = ProviderName };

        long traceCount = 0;
        long logCount = 0;
        long metricCount = 0;
        long runtimeCount = 0;
        long alertCount = 0;
        long dashboardCount = 0;

        using (var metaConn = OpenMetaConnection())
        using (var metaCmd = metaConn.CreateCommand())
        {
            metaCmd.CommandText = "SELECT (SELECT COUNT(1) FROM alert_history), (SELECT COUNT(1) FROM dashboards);";
            using var reader = await metaCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                alertCount = reader.GetInt64(0);
                dashboardCount = reader.GetInt64(1);
            }
        }

        var conns = ResolveTelemetryConnections(null, null, newestFirst: true);
        for (var i = 0; i < conns.Count; i++)
        {
            using var conn = OpenConnection(conns[i]);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT
    (SELECT COUNT(1) FROM traces),
    (SELECT COUNT(1) FROM logs),
    (SELECT COUNT(1) FROM metrics),
    (SELECT COUNT(1) FROM runtime_snapshots);";
            using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                traceCount += reader.GetInt64(0);
                logCount += reader.GetInt64(1);
                metricCount += reader.GetInt64(2);
                runtimeCount += reader.GetInt64(3);
            }
        }

        return new StorageStats
        {
            ProviderName = ProviderName,
            TraceCount = traceCount,
            LogCount = logCount,
            MetricCount = metricCount,
            RuntimeSnapshotCount = runtimeCount,
            AlertCount = alertCount,
            DashboardCount = dashboardCount,
            EstimatedSizeBytes = GetTotalDiskBytes(),
            PartitionCount = _partitioned ? Math.Max(1, _partitions.Count) : 1
        };
    }

    public async ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _traceDayCache.Clear();

            if (_partitioned)
            {
                foreach (var p in _partitions.Values.ToList())
                {
                    DropPartitionInternal(p);
                }
            }

            using var conn = OpenMetaConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = _partitioned
                ? "DELETE FROM alert_history; DELETE FROM rollup_hourly;"
                : "DELETE FROM traces; DELETE FROM logs; DELETE FROM metrics; DELETE FROM runtime_snapshots; DELETE FROM alert_history; DELETE FROM rollup_hourly;";
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            if (_hasLegacyMetaTelemetry)
            {
                using var legCmd = conn.CreateCommand();
                legCmd.Transaction = tx;
                legCmd.CommandText = "DELETE FROM traces; DELETE FROM logs; DELETE FROM metrics; DELETE FROM runtime_snapshots;";
                await legCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                _hasLegacyMetaTelemetry = false;
            }

            tx.Commit();
            RunMaintenancePragmas(conn, truncateWal: true, pages: 4096);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static void UpsertDashboardInternal(SqliteConnection conn, SqliteTransaction tx, DashboardDefinition dashboard)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
INSERT OR REPLACE INTO dashboards (id, name, description, schema_version, sort_order, is_default, created_at_utc, updated_at_utc, definition_json)
VALUES ($id, $name, $desc, $ver, $ord, $def, $created, $updated, $json);";
        cmd.Parameters.AddWithValue("$id", dashboard.Id);
        cmd.Parameters.AddWithValue("$name", dashboard.Name ?? string.Empty);
        cmd.Parameters.AddWithValue("$desc", dashboard.Description ?? string.Empty);
        cmd.Parameters.AddWithValue("$ver", dashboard.SchemaVersion);
        cmd.Parameters.AddWithValue("$ord", dashboard.SortOrder);
        cmd.Parameters.AddWithValue("$def", dashboard.IsDefault ? 1 : 0);
        cmd.Parameters.AddWithValue("$created", FormatUtc(dashboard.CreatedAtUtc == default ? DateTime.UtcNow : dashboard.CreatedAtUtc));
        cmd.Parameters.AddWithValue("$updated", FormatUtc(dashboard.UpdatedAtUtc == default ? DateTime.UtcNow : dashboard.UpdatedAtUtc));
        cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(dashboard, RuntimeLensJsonContext.Default.DashboardDefinition));
        cmd.ExecuteNonQuery();
    }

    private static async Task<List<TraceSnapshot>> ReadTracesAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        var items = new List<TraceSnapshot>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var json = DecodePayload(reader, 0);
            var trace = JsonSerializer.Deserialize(json, RuntimeLensJsonContext.Default.TraceSnapshot);
            if (trace != null) items.Add(trace);
        }
        return items;
    }

    private static async Task<List<LogRecord>> ReadLogsAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        var items = new List<LogRecord>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var json = DecodePayload(reader, 0);
            var rec = JsonSerializer.Deserialize(json, RuntimeLensJsonContext.Default.LogRecord);
            if (rec != null) items.Add(rec);
        }
        return items;
    }

    private static void BindParameters(SqliteCommand cmd, List<(string Name, object Value)> parameters)
    {
        for (var i = 0; i < parameters.Count; i++)
        {
            cmd.Parameters.AddWithValue(parameters[i].Name, parameters[i].Value);
        }
    }

    private byte[] EncodePayload(string json)
    {
        var raw = Encoding.UTF8.GetBytes(json);
        if (!_options.EnablePayloadCompression || raw.Length < 384)
            return raw;

        using var ms = new MemoryStream(raw.Length / 2);
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write(raw, 0, raw.Length);
        }

        var compressed = ms.ToArray();
        return compressed.Length < raw.Length ? compressed : raw;
    }

    private static string DecodePayload(SqliteDataReader reader, int ordinal)
    {
        var value = reader.GetValue(ordinal);
        if (value is string text)
            return text;

        if (value is byte[] bytes)
        {
            if (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
            {
                using var input = new MemoryStream(bytes);
                using var gz = new GZipStream(input, CompressionMode.Decompress);
                using var sr = new StreamReader(gz, Encoding.UTF8);
                return sr.ReadToEnd();
            }

            return Encoding.UTF8.GetString(bytes);
        }

        return string.Empty;
    }

    private static string BuildTraceSearchText(TraceSnapshot s)
    {
        if (s.Tags is null || s.Tags.Count == 0) return string.Empty;
        var sb = new StringBuilder(128);
        for (var i = 0; i < s.Tags.Count && sb.Length < 512; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(s.Tags[i].Key).Append('=').Append(s.Tags[i].Value);
        }
        return sb.Length > 512 ? sb.ToString(0, 512) : sb.ToString();
    }

    private static string BuildLogSearchText(LogRecord l)
    {
        if (l.Properties is null || l.Properties.Count == 0) return string.Empty;
        var sb = new StringBuilder(128);
        var first = true;
        foreach (var kv in l.Properties)
        {
            if (sb.Length >= 512) break;
            if (!first) sb.Append(' ');
            first = false;
            sb.Append(kv.Key).Append('=').Append(kv.Value);
        }
        return sb.Length > 512 ? sb.ToString(0, 512) : sb.ToString();
    }

    private long GetTotalDiskBytes()
    {
        long total = GetSingleDbDiskBytes(_metaFilePath);
        if (_partitioned)
        {
            foreach (var p in _partitions.Values)
            {
                total += GetSingleDbDiskBytes(p.FilePath);
            }
        }
        return total;
    }

    private static long GetSingleDbDiskBytes(string filePath)
    {
        long total = 0;
        try
        {
            if (File.Exists(filePath)) total += new FileInfo(filePath).Length;
            if (File.Exists(filePath + "-wal")) total += new FileInfo(filePath + "-wal").Length;
            if (File.Exists(filePath + "-shm")) total += new FileInfo(filePath + "-shm").Length;
        }
        catch
        {
        }
        return total;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }

    private static TimeSpan MaxTimeSpan(TimeSpan a, TimeSpan b, TimeSpan c, TimeSpan d)
    {
        var max = a > b ? a : b;
        if (c > max) max = c;
        if (d > max) max = d;
        return max;
    }

    private static double ClampRatio(double ratio)
        => ratio < 0.50 ? 0.50 : ratio > 0.98 ? 0.98 : ratio;

    private static string FormatUtc(DateTime dt)
    {
        var utc = dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
        return utc.ToString("O", CultureInfo.InvariantCulture);
    }

    public ValueTask<AlertNotificationSettings?> GetNotificationSettingsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return new ValueTask<AlertNotificationSettings?>((AlertNotificationSettings?)null);

        using var conn = OpenMetaConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json FROM notification_settings WHERE id = 'default' LIMIT 1;";
        var raw = cmd.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new ValueTask<AlertNotificationSettings?>((AlertNotificationSettings?)null);
        }

        try
        {
            var settings = JsonSerializer.Deserialize(raw!, RuntimeLensJsonContext.Default.AlertNotificationSettings);
            return new ValueTask<AlertNotificationSettings?>(settings);
        }
        catch
        {
            return new ValueTask<AlertNotificationSettings?>((AlertNotificationSettings?)null);
        }
    }

    public async ValueTask SaveNotificationSettingsAsync(AlertNotificationSettings settings, CancellationToken cancellationToken = default)
    {
        if (_disposed || settings is null) return;
        settings.UpdatedAtUtc = DateTime.UtcNow;

        var json = JsonSerializer.Serialize(settings, RuntimeLensJsonContext.Default.AlertNotificationSettings);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var conn = OpenMetaConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO notification_settings (id, updated_at_utc, payload_json)
VALUES ('default', $updated, $payload)
ON CONFLICT(id) DO UPDATE SET
    updated_at_utc = excluded.updated_at_utc,
    payload_json = excluded.payload_json;";
            cmd.Parameters.AddWithValue("$updated", FormatUtc(settings.UpdatedAtUtc));
            cmd.Parameters.AddWithValue("$payload", json);
            cmd.ExecuteNonQuery();
            EnsureUserServiceColumns(conn);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _writeLock.Dispose();

        // Release pooled connections cleanly so files can be moved/deleted cleanly on shutdown/tests
        try
        {
            using var metaConn = new SqliteConnection(_metaConnectionString);
            SqliteConnection.ClearPool(metaConn);
            foreach (var p in _partitions.Values)
            {
                using var pConn = new SqliteConnection(p.ConnectionString);
                SqliteConnection.ClearPool(pConn);
            }
        }
        catch
        {
        }
    }
}
