namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Metric type metric classification.
/// </summary>
public enum MetricType
{
    Counter,
    Gauge,
    Histogram
}

/// <summary>
/// Diagnostic custom metric record.
/// </summary>
public sealed class DiagnosticMetric
{
    public string Name { get; set; } = string.Empty;
    public double Value { get; set; }
    public string Unit { get; set; } = string.Empty;
    public MetricType Type { get; set; } = MetricType.Gauge;
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
}
