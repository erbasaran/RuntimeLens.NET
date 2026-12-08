namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Pre-aggregated hourly telemetry rollup bucket enabling sub-10ms analytical queries
/// across multi-month and 1-year retention windows (e.g. 1M requests/day x 365 days).
/// </summary>
public sealed class HourlyTelemetryRollup
{
    public DateTime BucketHourUtc { get; set; }
    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public long RequestCount { get; set; }
    public long ErrorCount { get; set; }
    public long SlowCount { get; set; }
    public double SumDurationMs { get; set; }
    public double MaxDurationMs { get; set; }
    public long SumMemoryBytes { get; set; }
    public long Status2xx { get; set; }
    public long Status3xx { get; set; }
    public long Status4xx { get; set; }
    public long Status5xx { get; set; }
}
