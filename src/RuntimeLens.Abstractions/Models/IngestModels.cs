namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Batch payload used for optional multi-instance telemetry forwarding into a user-hosted RuntimeLens endpoint.
/// </summary>
public sealed class TelemetryIngestBatch
{
    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
    public List<TraceSnapshot> Traces { get; set; } = new();
    public List<LogRecord> Logs { get; set; } = new();
    public List<MetricPoint> Metrics { get; set; } = new();
    public List<RuntimeMetricsSnapshot> RuntimeSnapshots { get; set; } = new();
}

/// <summary>
/// Retention windows and capacity ceilings passed to storage providers during cleanup sweeps.
/// </summary>
public sealed class RetentionPolicy
{
    public bool EnforceTimeRetention { get; set; } = true;
    public bool EnforceRowCaps { get; set; } = false;
    public TimeSpan Traces { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan Logs { get; set; } = TimeSpan.FromDays(14);
    public TimeSpan Metrics { get; set; } = TimeSpan.FromDays(14);
    public TimeSpan RuntimeSnapshots { get; set; } = TimeSpan.FromDays(14);
    public TimeSpan Alerts { get; set; } = TimeSpan.FromDays(30);
    public int MaxTraces { get; set; } = 5000;
    public int MaxLogs { get; set; } = 20000;
    public int MaxMetrics { get; set; } = 50000;
    public int MaxRuntimeSnapshots { get; set; } = 5000;
    public int MaxAlerts { get; set; } = 1000;
    public long MaxDiskBytes { get; set; } = 512L * 1024 * 1024; // 0 = unlimited disk
    public double DiskLowWatermarkRatio { get; set; } = 0.85;
}
