using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Dashboard.Analytics;

/// <summary>Time range and dimensions an analytics request covers. A missing start means "everything that is stored".</summary>
internal sealed record AnalyticsScope(DateTime? FromUtc, DateTime? ToUtc, string Service, string Environment, string Instance, IReadOnlyCollection<string>? AllowedServices)
{
    /// <summary>An account without any permitted service never reaches the store.</summary>
    public bool IsEmpty => AllowedServices is { Count: 0 };

    /// <summary>
    /// Start for reading samples of the runtime. With a start, stores spread the samples over the whole range; without one, they
    /// return the newest ones only.
    /// </summary>
    public DateTime SamplesFromUtc => FromUtc ?? new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
}

/// <summary>Aggregated rows together with the concrete range they cover.</summary>
internal sealed record AnalyticsData(IReadOnlyList<SpanRollup> Rows, DateTime FromUtc, DateTime ToUtc)
{
    public double Seconds => Math.Max(1.0, (ToUtc - FromUtc).TotalSeconds);

    public IEnumerable<SpanRollup> Entries => Rows.Where(r => r.IsEntry);
}

/// <summary>Mergeable statistics over a set of rollup rows.</summary>
internal sealed class RollupStats
{
    private double _sumDurationMs;
    private long _sumMemoryBytes;
    private readonly LatencyHistogram _histogram = new();

    public long Count { get; private set; }
    public long Errors { get; private set; }
    public double MaxMs { get; private set; }
    public double TotalMs => _sumDurationMs;
    public long MemoryBytes => _sumMemoryBytes;
    public double AverageMs => Count > 0 ? _sumDurationMs / Count : 0;
    public long AverageMemoryBytes => Count > 0 ? _sumMemoryBytes / Count : 0;
    public double ErrorRatePercent => Count > 0 ? (double)Errors / Count * 100.0 : 0;

    public static RollupStats From(IEnumerable<SpanRollup> rows)
    {
        var stats = new RollupStats();
        foreach (var row in rows) stats.Add(row);
        return stats;
    }

    public void Add(SpanRollup row)
    {
        Count += row.Count;
        Errors += row.ErrorCount;
        _sumDurationMs += row.SumDurationMs;
        _sumMemoryBytes += row.SumMemoryBytes;
        if (row.MaxDurationMs > MaxMs) MaxMs = row.MaxDurationMs;
        _histogram.Merge(row.Histogram);
    }

    /// <summary>Histogram buckets are up to 10 % wide, so an estimate must not exceed the exact maximum.</summary>
    public double Percentile(double percentile) => Math.Min(MaxMs, _histogram.Percentile(percentile));

    public long CountAbove(double thresholdMs) => thresholdMs > MaxMs ? 0 : _histogram.CountAbove(thresholdMs);

    public long CountBetween(double fromMs, double toMs) => _histogram.CountBetween(fromMs, toMs);

    public static double Round(double value) => Math.Round(value, 2);
}

internal sealed class SeriesPoint
{
    public DateTime TimestampUtc { get; init; }
    public long Count { get; init; }
    public long ErrorCount { get; init; }
    public double AvgMs { get; init; }
    public double P50Ms { get; init; }
    public double P95Ms { get; init; }
    public double P99Ms { get; init; }
}

internal sealed class TimeSeries
{
    public int StepSeconds { get; init; }
    public IReadOnlyList<SeriesPoint> Points { get; init; } = [];
}

internal sealed class OperationStats
{
    public string OperationName { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string ServiceName { get; init; } = string.Empty;
    public long Count { get; init; }
    public double Rps { get; init; }
    public long ErrorCount { get; init; }
    public double ErrorRatePercent { get; init; }
    public long SlowCount { get; init; }
    public double AvgLatencyMs { get; init; }
    public double P50LatencyMs { get; init; }
    public double P95LatencyMs { get; init; }
    public double P99LatencyMs { get; init; }
    public double MaxLatencyMs { get; init; }
    public long AvgMemoryBytes { get; init; }

    /// <summary>Share of the total processing time, which ranks what is worth optimizing better than latency alone.</summary>
    public double ImpactPercent { get; init; }
}

internal sealed class DependencyStats
{
    public string Id { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public string System { get; init; } = string.Empty;
    public string Target { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public long Count { get; init; }
    public double Rps { get; init; }
    public long ErrorCount { get; init; }
    public double ErrorRatePercent { get; init; }
    public long SlowCount { get; init; }
    public double AvgLatencyMs { get; init; }
    public double P95LatencyMs { get; init; }
    public double MaxLatencyMs { get; init; }
    public double ImpactPercent { get; init; }
    public IReadOnlyList<string> Services { get; init; } = [];
    public IReadOnlyList<OperationStats> Operations { get; init; } = [];
}

internal static class HealthStatus
{
    public const string Healthy = "healthy";
    public const string Warning = "warning";
    public const string Critical = "critical";

    /// <summary>Known, but without traffic in the selected range.</summary>
    public const string Idle = "idle";

    private const double WarningErrorRatePercent = 1.0;
    private const double CriticalErrorRatePercent = 5.0;

    /// <summary>One failed call out of a handful is worth a look, but does not make a component critical.</summary>
    private const long CriticalErrorCount = 3;

    public static string Evaluate(long count, long errors, double p95Ms, double slowThresholdMs)
    {
        if (count == 0) return Idle;
        var errorRate = (double)errors / count * 100.0;
        if (errorRate >= CriticalErrorRatePercent && errors >= CriticalErrorCount) return Critical;
        return errorRate >= WarningErrorRatePercent || (slowThresholdMs > 0 && p95Ms >= slowThresholdMs) ? Warning : Healthy;
    }
}

internal sealed class TopologyGraph
{
    public DateTime FromUtc { get; init; }
    public DateTime ToUtc { get; init; }
    public IReadOnlyList<TopologyNode> Nodes { get; init; } = [];
    public IReadOnlyList<TopologyEdge> Edges { get; init; } = [];

    /// <summary>Dependencies left out because the map would no longer be readable.</summary>
    public int HiddenNodeCount { get; init; }
}

internal sealed class TopologyNode
{
    public string Id { get; init; } = string.Empty;

    /// <summary>"clients", "service", or a dependency type.</summary>
    public string Type { get; init; } = string.Empty;
    public string System { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;

    /// <summary>Server address of a dependency.</summary>
    public string Target { get; init; } = string.Empty;
    public string Status { get; init; } = HealthStatus.Idle;
    public long Count { get; init; }
    public double Rps { get; init; }
    public long ErrorCount { get; init; }
    public double ErrorRatePercent { get; init; }
    public double AvgLatencyMs { get; init; }
    public double P95LatencyMs { get; init; }
    public int InstanceCount { get; init; }
    public int ActiveAlerts { get; init; }
    public IReadOnlyList<string> Environments { get; init; } = [];
    public IReadOnlyList<OperationStats> Operations { get; init; } = [];
    public IReadOnlyList<SeriesPoint> Series { get; init; } = [];
}

internal sealed class TopologyEdge
{
    public string Id { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public string Target { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public string Status { get; init; } = HealthStatus.Idle;

    /// <summary>Null when the connection is known from traces but its calls cannot be attributed, for example behind a gateway.</summary>
    public long? Count { get; init; }
    public double Rps { get; init; }
    public long ErrorCount { get; init; }
    public double ErrorRatePercent { get; init; }
    public double AvgLatencyMs { get; init; }
    public double P95LatencyMs { get; init; }
}

/// <summary>Values offered by the filter bar.</summary>
internal sealed class DimensionSet
{
    public IReadOnlyList<string> Services { get; init; } = [];
    public IReadOnlyList<string> Environments { get; init; } = [];
    public IReadOnlyList<string> Instances { get; init; } = [];
    public IReadOnlyList<string> Categories { get; init; } = [];
}
