using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Options;

/// <summary>
/// Sampling strategy options.
/// </summary>
public sealed class SamplingOptions
{
    public double Rate { get; set; } = 1.0; // 100% by default
}

/// <summary>
/// Legacy storage persistence mode options (preserved for v1.x compatibility).
/// </summary>
public enum StorageMode
{
    /// <summary>
    /// Telemetry stored in high-performance in-memory ring buffer (fast, transient).
    /// </summary>
    InMemory = 0,

    /// <summary>
    /// Telemetry persisted to local JSONL file storage (survives application restarts).
    /// </summary>
    File = 1,

    /// <summary>
    /// Telemetry persisted to embedded SQLite database (requires RuntimeLens.Storage.SQLite).
    /// </summary>
    Sqlite = 2
}

/// <summary>
/// Storage provider selection enum for v2.0 configuration API.
/// </summary>
public enum RuntimeLensStorageProvider
{
    InMemory = 0,
    JsonLines = 1,
    Sqlite = 2,
    Custom = 3
}

/// <summary>
/// Drop policy applied when the bounded telemetry pipeline queue reaches capacity.
/// </summary>
public enum QueueFullPolicy
{
    DropOldest = 0,
    DropNewest = 1,
    Wait = 2
}

/// <summary>
/// Bounded asynchronous event pipeline configuration.
/// </summary>
public sealed class PipelineOptions
{
    public int QueueCapacity { get; set; } = 10000;
    public int BatchSize { get; set; } = 128;
    public int FlushIntervalMs { get; set; } = 1000;
    public QueueFullPolicy DropPolicy { get; set; } = QueueFullPolicy.DropOldest;
    public int MaxRetryAttempts { get; set; } = 2;
    public int RetryDelayMs { get; set; } = 100;
    public int ShutdownFlushTimeoutMs { get; set; } = 5000;
}

/// <summary>
/// Retention windows and disk/capacity limits across all telemetry types.
/// Defaults follow a "whichever comes first" policy (7d traces, 14d logs/metrics/runtime, 30d alerts, or 512 MB disk cap).
/// Use fluent helpers such as <c>options.Retention.KeepForDays(365).MaxDiskSizeGb(50)</c>
/// or <c>options.Retention.UnlimitedTime().MaxDiskSizeGb(5)</c>.
/// </summary>
public sealed class RetentionOptions
{
    /// <summary>
    /// Enables time-based expiration (default: true). Call <see cref="UnlimitedTime"/> to rely exclusively on disk or row limits.
    /// </summary>
    public bool EnforceTimeRetention { get; set; } = true;

    /// <summary>
    /// Enables explicit row ceilings on persistent providers (SQLite). Default is false so disk/time budgets act as the single source of truth.
    /// </summary>
    public bool EnforceRowCaps { get; set; } = false;

    public TimeSpan Traces { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan Logs { get; set; } = TimeSpan.FromDays(14);
    public TimeSpan Metrics { get; set; } = TimeSpan.FromDays(14);
    public TimeSpan RuntimeSnapshots { get; set; } = TimeSpan.FromDays(14);
    public TimeSpan Alerts { get; set; } = TimeSpan.FromDays(30);

    public int MaxLogsInMemory { get; set; } = 20000;
    public int MaxMetricsInMemory { get; set; } = 50000;
    public int MaxRuntimeSnapshotsInMemory { get; set; } = 2000;
    public int MaxAlertsInMemory { get; set; } = 500;

    /// <summary>
    /// Optional row caps applied to persistent providers when <see cref="EnforceRowCaps"/> is enabled.
    /// </summary>
    public int MaxPersistentTraces { get; set; } = 500_000;
    public int MaxPersistentLogs { get; set; } = 1_000_000;
    public int MaxPersistentMetrics { get; set; } = 1_000_000;
    public int MaxPersistentRuntimeSnapshots { get; set; } = 260_000;
    public int MaxPersistentAlerts { get; set; } = 25_000;

    /// <summary>
    /// Maximum persistent disk budget in bytes across all telemetry files (0 = unlimited). Default: 512 MB.
    /// </summary>
    public long MaxDiskBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>
    /// Low-watermark target ratio (0.50 to 0.98) reached when trimming after <see cref="MaxDiskBytes"/> is exceeded.
    /// Prevents continuous cleanup thrashing on high-throughput systems. Default: 0.85 (85%).
    /// </summary>
    public double DiskLowWatermarkRatio { get; set; } = 0.85;

    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Sets a uniform retention window in days for traces, logs, metrics, runtime snapshots, and alerts.
    /// Example: <c>options.Retention.KeepForDays(365).MaxDiskSizeGb(50)</c>.
    /// </summary>
    public RetentionOptions KeepForDays(int days)
    {
        if (days < 1 || days > 3650)
            throw new ArgumentOutOfRangeException(nameof(days), days, "Retention days must be between 1 and 3650.");
        return SetRetention(TimeSpan.FromDays(days));
    }

    /// <summary>
    /// Sets a uniform retention duration across all telemetry signals and enables time-based expiration.
    /// </summary>
    public RetentionOptions SetRetention(TimeSpan duration)
    {
        if (duration < TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "Retention duration must be at least 1 minute.");
        EnforceTimeRetention = true;
        Traces = duration;
        Logs = duration;
        Metrics = duration;
        RuntimeSnapshots = duration;
        Alerts = duration;
        return this;
    }

    /// <summary>
    /// Disables time-based expiration so retention is governed exclusively by disk size (or optional row caps).
    /// </summary>
    public RetentionOptions UnlimitedTime()
    {
        EnforceTimeRetention = false;
        return this;
    }

    /// <summary>
    /// Sets the maximum persistent disk budget in gigabytes (GiB).
    /// </summary>
    public RetentionOptions MaxDiskSizeGb(double gigabytes)
    {
        if (double.IsNaN(gigabytes) || double.IsInfinity(gigabytes) || gigabytes < 0.01 || gigabytes > 100_000)
            throw new ArgumentOutOfRangeException(nameof(gigabytes), gigabytes, "Disk limit in GB must be between 0.01 and 100000.");
        MaxDiskBytes = (long)Math.Round(gigabytes * 1024d * 1024d * 1024d);
        return this;
    }

    /// <summary>
    /// Sets the maximum persistent disk budget in megabytes (MiB).
    /// </summary>
    public RetentionOptions MaxDiskSizeMb(double megabytes)
    {
        if (double.IsNaN(megabytes) || double.IsInfinity(megabytes) || megabytes < 1 || megabytes > 100_000_000)
            throw new ArgumentOutOfRangeException(nameof(megabytes), megabytes, "Disk limit in MB must be between 1 and 100000000.");
        MaxDiskBytes = (long)Math.Round(megabytes * 1024d * 1024d);
        return this;
    }

    /// <summary>
    /// Disables the disk-size ceiling so retention is governed exclusively by time windows (or optional row caps).
    /// </summary>
    public RetentionOptions UnlimitedDisk()
    {
        MaxDiskBytes = 0;
        return this;
    }

    /// <summary>
    /// Explicitly opts into persistent row ceilings in addition to time/disk rules.
    /// </summary>
    public RetentionOptions WithRowCaps(
        int maxTraces,
        int maxLogs,
        int maxMetrics,
        int maxRuntimeSnapshots = 260_000,
        int maxAlerts = 25_000)
    {
        EnforceRowCaps = true;
        MaxPersistentTraces = Math.Max(1000, maxTraces);
        MaxPersistentLogs = Math.Max(1000, maxLogs);
        MaxPersistentMetrics = Math.Max(1000, maxMetrics);
        MaxPersistentRuntimeSnapshots = Math.Max(200, maxRuntimeSnapshots);
        MaxPersistentAlerts = Math.Max(100, maxAlerts);
        return this;
    }

    public RetentionPolicy ToPolicy(int maxTraces) => new()
    {
        EnforceTimeRetention = EnforceTimeRetention,
        EnforceRowCaps = true,
        Traces = Traces,
        Logs = Logs,
        Metrics = Metrics,
        RuntimeSnapshots = RuntimeSnapshots,
        Alerts = Alerts,
        MaxTraces = Math.Max(100, maxTraces),
        MaxLogs = Math.Max(100, MaxLogsInMemory),
        MaxMetrics = Math.Max(100, MaxMetricsInMemory),
        MaxRuntimeSnapshots = Math.Max(60, MaxRuntimeSnapshotsInMemory),
        MaxAlerts = Math.Max(50, MaxAlertsInMemory),
        MaxDiskBytes = MaxDiskBytes <= 0 ? 0 : Math.Max(1024 * 1024, MaxDiskBytes),
        DiskLowWatermarkRatio = ClampRatio(DiskLowWatermarkRatio)
    };

    public RetentionPolicy ToPersistentPolicy() => new()
    {
        EnforceTimeRetention = EnforceTimeRetention,
        EnforceRowCaps = EnforceRowCaps,
        Traces = Traces,
        Logs = Logs,
        Metrics = Metrics,
        RuntimeSnapshots = RuntimeSnapshots,
        Alerts = Alerts,
        MaxTraces = Math.Max(1000, MaxPersistentTraces),
        MaxLogs = Math.Max(1000, MaxPersistentLogs),
        MaxMetrics = Math.Max(1000, MaxPersistentMetrics),
        MaxRuntimeSnapshots = Math.Max(200, MaxPersistentRuntimeSnapshots),
        MaxAlerts = Math.Max(100, MaxPersistentAlerts),
        MaxDiskBytes = MaxDiskBytes <= 0 ? 0 : Math.Max(1024 * 1024, MaxDiskBytes),
        DiskLowWatermarkRatio = ClampRatio(DiskLowWatermarkRatio)
    };

    private static double ClampRatio(double ratio)
        => ratio < 0.50 ? 0.50 : ratio > 0.98 ? 0.98 : ratio;
}

/// <summary>
/// Performance, sampling, cardinality, and payload safety limits.
/// </summary>
public sealed class PerformanceOptions
{
    public bool EnableSampling { get; set; } = true;
    public TimeSpan RuntimeCollectionInterval { get; set; } = TimeSpan.FromSeconds(10);
    public int MaxMetricCardinality { get; set; } = 1000;
    public int MaxTagValueLength { get; set; } = 2048;
    public int MaxLogMessageLength { get; set; } = 8192;
}

/// <summary>
/// Sensitive data redaction and masking options.
/// </summary>
public sealed class MaskingOptions
{
    public bool Enabled { get; set; } = true;
    public bool MaskSqlParameters { get; set; } = true;
    public bool MaskConnectionStrings { get; set; } = true;
    public bool MaskEmails { get; set; } = false;
    public bool MaskCreditCards { get; set; } = true;
    public string Replacement { get; set; } = "***REDACTED***";

    public HashSet<string> SensitiveKeys { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "proxy-authorization", "cookie", "set-cookie",
        "password", "passwd", "pwd", "secret", "token", "access_token",
        "refresh_token", "id_token", "api_key", "apikey", "x-api-key",
        "x-auth-token", "x-csrf-token", "client_secret", "private_key",
        "connectionstring", "connection_string", "credential", "credentials",
        "ssn", "credit_card", "card_number", "cvv"
    };

    public List<string> CustomPatterns { get; } = new();
}

/// <summary>
/// Alerting rule evaluation and threshold options.
/// </summary>
public sealed class AlertingOptions
{
    public bool Enabled { get; set; } = true;
    public TimeSpan EvaluationInterval { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan DefaultCooldown { get; set; } = TimeSpan.FromMinutes(1);
    public double ErrorRateThresholdPercent { get; set; } = 10.0;
    public double P95LatencyThresholdMs { get; set; } = 1000.0;
    public double P99LatencyThresholdMs { get; set; } = 2000.0;
    public double CpuThresholdPercent { get; set; } = 85.0;
    public double ProcessMemoryThresholdMb { get; set; } = 1024.0;
    public long ThreadPoolQueueThreshold { get; set; } = 100;
    public double SlowSqlThresholdMs { get; set; } = 300.0;
    public double SlowRedisThresholdMs { get; set; } = 100.0;
    public long HighMemoryAllocationBytes { get; set; } = 10L * 1024 * 1024;
    public List<AlertRuleDefinition> CustomRules { get; } = new();

    /// <summary>
    /// Built-in alert notification channel defaults (SMTP Email, Webhook/API Endpoint, Telegram Bot).
    /// May also be edited live at runtime from the Dashboard Alerts view.
    /// </summary>
    public AlertNotificationSettings Notifications { get; } = new();
}

/// <summary>
/// Runtime filtering options for ignoring specific operations/namespaces and self-profiling endpoints.
/// </summary>
public sealed class FilterOptions
{
    private readonly HashSet<string> _ignoredNamespaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _ignoredPaths = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> IgnoredNamespaces => _ignoredNamespaces;
    public IReadOnlyCollection<string> IgnoredPaths => _ignoredPaths;
    public double SlowRequestThresholdMs { get; set; } = 500.0;

    /// <summary>
    /// If false (default), requests targeting RuntimeLens dashboard endpoints are excluded from trace capture.
    /// </summary>
    public bool TrackDashboardRequests { get; set; } = false;

    /// <summary>
    /// Route prefix used by RuntimeLens dashboard (e.g. "/runtimelens").
    /// </summary>
    public string DashboardRoutePrefix { get; set; } = "/runtimelens";

    public FilterOptions IgnoreNamespace(string ns)
    {
        if (!string.IsNullOrWhiteSpace(ns))
            _ignoredNamespaces.Add(ns);
        return this;
    }

    public FilterOptions IgnorePath(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            _ignoredPaths.Add(path);
        return this;
    }
}

/// <summary>
/// Storage options for RuntimeLens telemetry.
/// </summary>
public sealed class StorageOptions
{
    private StorageMode _mode = StorageMode.InMemory;
    private RuntimeLensStorageProvider _provider = RuntimeLensStorageProvider.InMemory;

    /// <summary>
    /// Legacy storage persistence mode (InMemory, File, or Sqlite). Kept synchronized with <see cref="Provider"/>.
    /// </summary>
    public StorageMode Mode
    {
        get => _mode;
        set
        {
            _mode = value;
            _provider = value switch
            {
                StorageMode.File => RuntimeLensStorageProvider.JsonLines,
                StorageMode.Sqlite => RuntimeLensStorageProvider.Sqlite,
                _ => RuntimeLensStorageProvider.InMemory
            };
        }
    }

    /// <summary>
    /// Selected storage provider (InMemory, JsonLines, Sqlite, or Custom).
    /// </summary>
    public RuntimeLensStorageProvider Provider
    {
        get => _provider;
        set
        {
            _provider = value;
            _mode = value switch
            {
                RuntimeLensStorageProvider.JsonLines => StorageMode.File,
                RuntimeLensStorageProvider.Sqlite => StorageMode.Sqlite,
                _ => StorageMode.InMemory
            };
        }
    }

    /// <summary>
    /// Maximum trace snapshots retained in memory or file storage. Default is 5000.
    /// </summary>
    public int MaxSnapshotsInMemory { get; set; } = 5000;

    /// <summary>
    /// File path for persistent JSONL storage when Mode is File / JsonLines.
    /// Default is "runtimelens-traces.json".
    /// </summary>
    public string FilePath { get; set; } = "runtimelens-traces.json";

    /// <summary>
    /// SQLite database file path when Provider is Sqlite. Default is "runtimelens.db".
    /// </summary>
    public string SqliteFilePath { get; set; } = "runtimelens.db";

    /// <summary>
    /// Auto-flush interval in milliseconds for persistent file storage. Default is 3000ms.
    /// </summary>
    public int AutoFlushIntervalMs { get; set; } = 3000;

    /// <summary>
    /// Maximum active JSONL file size before rotation. Default is 25 MB.
    /// </summary>
    public long MaxFileSizeBytes { get; set; } = 25L * 1024 * 1024;

    /// <summary>
    /// Maximum rotated JSONL archive files retained on disk. Default is 5.
    /// </summary>
    public int MaxArchivedFiles { get; set; } = 5;

    /// <summary>
    /// Enables automatic file rotation for JSONL storage. Default is true.
    /// </summary>
    public bool EnableRotation { get; set; } = true;
}

/// <summary>
/// Global configuration options for RuntimeLens diagnostics and APM engine.
/// </summary>
public sealed class RuntimeLensOptions
{
    public string ServiceName { get; set; } = "RuntimeLensApp";
    public string Environment { get; set; } = "Development";
    public string InstanceId { get; set; } = System.Environment.MachineName;

    public bool EnableDashboard { get; set; } = true;
    public bool EnableLogging { get; set; } = true;
    public bool EnableTracing { get; set; } = true;
    public bool EnableMetrics { get; set; } = true;
    public bool EnableRuntimeMetrics { get; set; } = true;
    public bool EnableAlerting { get; set; } = true;
    public bool EnableSqlTracking { get; set; } = true;
    public bool EnableHttpTracking { get; set; } = true;
    public bool EnableRedisTracking { get; set; } = true;
    public bool EnableMemoryTracking { get; set; } = true;
    public bool EnableGcTracking { get; set; } = true;

    public SamplingOptions Sampling { get; } = new();
    public FilterOptions Filters { get; } = new();
    public StorageOptions Storage { get; } = new();
    public PipelineOptions Pipeline { get; } = new();
    public RetentionOptions Retention { get; } = new();
    public PerformanceOptions Performance { get; } = new();
    public MaskingOptions Masking { get; } = new();
    public AlertingOptions Alerting { get; } = new();

    /// <summary>
    /// Configures pipeline batching and retention defaults tuned for sustained high-throughput workloads
    /// (e.g. ~1M requests/day retained up to 365 days within a bounded disk ceiling).
    /// </summary>
    public RuntimeLensOptions UseHighVolumePreset(int retentionDays = 365, double maxDiskGb = 50.0)
    {
        Pipeline.QueueCapacity = 50_000;
        Pipeline.BatchSize = 512;
        Pipeline.FlushIntervalMs = 500;
        Pipeline.DropPolicy = QueueFullPolicy.DropOldest;
        Retention.KeepForDays(retentionDays).MaxDiskSizeGb(maxDiskGb);
        Retention.EnforceRowCaps = false;
        Retention.CleanupInterval = TimeSpan.FromMinutes(10);
        return this;
    }

    /// <summary>
    /// Validates configuration values and throws <see cref="ArgumentOutOfRangeException"/> for invalid bounds.
    /// </summary>
    public void Validate()
    {
        if (Sampling.Rate < 0.0 || Sampling.Rate > 1.0)
            throw new ArgumentOutOfRangeException(nameof(Sampling.Rate), Sampling.Rate, "Sampling.Rate must be between 0.0 and 1.0.");
        if (Pipeline.QueueCapacity < 16)
            throw new ArgumentOutOfRangeException(nameof(Pipeline.QueueCapacity), Pipeline.QueueCapacity, "Pipeline.QueueCapacity must be at least 16.");
        if (Pipeline.BatchSize < 1)
            throw new ArgumentOutOfRangeException(nameof(Pipeline.BatchSize), Pipeline.BatchSize, "Pipeline.BatchSize must be at least 1.");
        if (Pipeline.FlushIntervalMs < 50)
            throw new ArgumentOutOfRangeException(nameof(Pipeline.FlushIntervalMs), Pipeline.FlushIntervalMs, "Pipeline.FlushIntervalMs must be at least 50ms.");
        if (Storage.MaxSnapshotsInMemory < 1)
            throw new ArgumentOutOfRangeException(nameof(Storage.MaxSnapshotsInMemory), Storage.MaxSnapshotsInMemory, "Storage.MaxSnapshotsInMemory must be positive.");
        if (Filters.SlowRequestThresholdMs < 0)
            throw new ArgumentOutOfRangeException(nameof(Filters.SlowRequestThresholdMs), Filters.SlowRequestThresholdMs, "SlowRequestThresholdMs cannot be negative.");
        if (Performance.MaxMetricCardinality < 10)
            throw new ArgumentOutOfRangeException(nameof(Performance.MaxMetricCardinality), Performance.MaxMetricCardinality, "MaxMetricCardinality must be at least 10.");
        if (Retention.EnforceTimeRetention && (Retention.Traces < TimeSpan.FromMinutes(1) || Retention.Logs < TimeSpan.FromMinutes(1)))
            throw new ArgumentOutOfRangeException(nameof(Retention), "Retention windows must be at least 1 minute when EnforceTimeRetention is enabled.");
        if (Retention.MaxDiskBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(Retention.MaxDiskBytes), Retention.MaxDiskBytes, "MaxDiskBytes cannot be negative.");
        if (Retention.DiskLowWatermarkRatio < 0.50 || Retention.DiskLowWatermarkRatio > 0.98)
            throw new ArgumentOutOfRangeException(nameof(Retention.DiskLowWatermarkRatio), Retention.DiskLowWatermarkRatio, "DiskLowWatermarkRatio must be between 0.50 and 0.98.");
    }
}
