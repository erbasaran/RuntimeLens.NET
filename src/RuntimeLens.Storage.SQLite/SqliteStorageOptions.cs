namespace RuntimeLens.Storage.SQLite;

/// <summary>
/// Configuration options for the embedded SQLite persistent storage provider.
/// Tuned for high-volume, multi-month / 1-year workloads via daily time-partitioned shards,
/// WAL mode, transparent GZip payload compression, and pre-aggregated hourly rollups.
/// </summary>
public sealed class SqliteStorageOptions
{
    /// <summary>
    /// Path to the primary SQLite database file (default: "runtimelens.db").
    /// When <see cref="EnableTimePartitioning"/> is true, daily telemetry shards are created alongside it
    /// (e.g. "runtimelens.2026-12-08.db") while dashboards, alerts, and hourly rollups stay in the primary file.
    /// </summary>
    public string FilePath { get; set; } = "runtimelens.db";

    /// <summary>
    /// Enables SQLite Write-Ahead Logging (WAL) mode for concurrent reads and high-throughput writes. Default is true.
    /// </summary>
    public bool EnableWalMode { get; set; } = true;

    /// <summary>
    /// Enables automatic daily time-partitioned SQLite shards so multi-million-row datasets and 365-day retention
    /// deliver O(1) instant shard drops, bounded hot working sets, and zero-VACUUM expiration. Default is true.
    /// </summary>
    public bool EnableTimePartitioning { get; set; } = true;

    /// <summary>
    /// Transparently compresses serialized trace/log/metric payloads above 384 bytes using GZip,
    /// cutting 1-year storage footprint and disk I/O by ~70-80%. Default is true.
    /// </summary>
    public bool EnablePayloadCompression { get; set; } = true;

    /// <summary>
    /// Slow-request duration threshold in milliseconds used when updating pre-aggregated hourly rollups. Default: 500ms.
    /// </summary>
    public double SlowThresholdMs { get; set; } = 500.0;

    /// <summary>
    /// SQLite lock wait timeout in milliseconds. Default is 5000ms.
    /// </summary>
    public int BusyTimeoutMs { get; set; } = 5000;

    /// <summary>
    /// SQLite page cache size in kilobytes per open connection. Default is 16384 KB (16 MB).
    /// </summary>
    public int CacheSizeKb { get; set; } = 16384;

    /// <summary>
    /// SQLite memory-mapped I/O size in bytes for high-speed analytical reads. Default is 128 MB.
    /// </summary>
    public long MmapSizeBytes { get; set; } = 128L * 1024 * 1024;

    /// <summary>
    /// Optional explicit SQLite disk budget override in bytes.
    /// When null (default), <c>RuntimeLensOptions.Retention.MaxDiskBytes</c> is the single source of truth.
    /// Set to 0 to disable disk caps exclusively for SQLite.
    /// </summary>
    public long? MaxDiskBytes { get; set; }
}
