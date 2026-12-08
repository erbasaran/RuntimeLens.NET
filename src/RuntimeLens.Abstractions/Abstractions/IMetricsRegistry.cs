using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Abstractions;

/// <summary>
/// Monotonically increasing counter instrument.
/// </summary>
public interface ICounter
{
    string Name { get; }
    string Unit { get; }
    void Increment(double delta = 1.0, params KeyValuePair<string, string>[] tags);
}

/// <summary>
/// Point-in-time gauge instrument representing a current measurable level.
/// </summary>
public interface IGauge
{
    string Name { get; }
    string Unit { get; }
    void Set(double value, params KeyValuePair<string, string>[] tags);
}

/// <summary>
/// Statistical distribution histogram instrument (e.g. latencies, payload sizes).
/// </summary>
public interface IHistogram
{
    string Name { get; }
    string Unit { get; }
    void Record(double value, params KeyValuePair<string, string>[] tags);
}

/// <summary>
/// Custom metrics registry providing Counter, Gauge, and Histogram instruments with bounded cardinality.
/// </summary>
public interface IMetricsRegistry
{
    ICounter Counter(string name, string unit = "");
    IGauge Gauge(string name, string unit = "");
    IHistogram Histogram(string name, string unit = "");
    IReadOnlyList<MetricPoint> GetLatestSnapshots();
}
