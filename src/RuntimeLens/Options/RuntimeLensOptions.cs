namespace RuntimeLens.Options;

/// <summary>
/// Sampling strategy options.
/// </summary>
public sealed class SamplingOptions
{
    public double Rate { get; set; } = 1.0; // 100% by default
}

/// <summary>
/// Storage persistence mode options.
/// </summary>
public enum StorageMode
{
    /// <summary>
    /// Telemetry stored in high-performance in-memory ring buffer (fast, transient).
    /// </summary>
    InMemory = 0,

    /// <summary>
    /// Telemetry persisted to local JSON file storage (survives application restarts).
    /// </summary>
    File = 1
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
    /// <summary>
    /// Storage persistence mode (InMemory or File). Default is InMemory.
    /// </summary>
    public StorageMode Mode { get; set; } = StorageMode.InMemory;

    /// <summary>
    /// Maximum trace snapshots retained in memory or file storage. Default is 5000.
    /// </summary>
    public int MaxSnapshotsInMemory { get; set; } = 5000;

    /// <summary>
    /// File path for persistent JSON storage when StorageMode is set to File.
    /// Default is "runtimelens-traces.json".
    /// </summary>
    public string FilePath { get; set; } = "runtimelens-traces.json";

    /// <summary>
    /// Auto-flush interval in milliseconds for persistent file storage. Default is 3000ms.
    /// </summary>
    public int AutoFlushIntervalMs { get; set; } = 3000;
}

/// <summary>
/// Global configuration options for RuntimeLens diagnostics engine.
/// </summary>
public sealed class RuntimeLensOptions
{
    public bool EnableDashboard { get; set; } = true;
    public bool EnableSqlTracking { get; set; } = true;
    public bool EnableHttpTracking { get; set; } = true;
    public bool EnableRedisTracking { get; set; } = true;
    public bool EnableMemoryTracking { get; set; } = true;
    public bool EnableGcTracking { get; set; } = true;

    public SamplingOptions Sampling { get; } = new();
    public FilterOptions Filters { get; } = new();
    public StorageOptions Storage { get; } = new();
}
