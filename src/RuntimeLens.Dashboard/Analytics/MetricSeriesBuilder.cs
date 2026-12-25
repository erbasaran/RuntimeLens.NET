using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Dashboard.Analytics;

internal sealed class MetricSeries
{
    public string Label { get; init; } = string.Empty;
    public double Latest { get; init; }
    public IReadOnlyList<MetricSeriesPoint> Points { get; init; } = [];
}

internal sealed record MetricSeriesPoint(DateTime TimestampUtc, double Value);

/// <summary>
/// Splits the values of one metric by instance and tags. Drawing them as one line would jump between unrelated values.
/// </summary>
internal static class MetricSeriesBuilder
{
    private const int MaxSeries = 12;
    private const int MaxPoints = 240;
    private const int MaxRows = 5000;
    private const int Slices = 96;
    private const int ParallelQueries = 4;

    /// <summary>
    /// Reads the values of a metric for a chart. A store returns the newest rows, which would leave the beginning of a long time range
    /// empty. If there are too many rows, the range is divided and the latest values of every part are read.
    /// </summary>
    public static async Task<IReadOnlyList<MetricPoint>> ReadAsync(IRuntimeLensStore store, string name, AnalyticsScope scope, CancellationToken cancellationToken)
    {
        ValueTask<IReadOnlyList<MetricPoint>> Query(DateTime? fromUtc, DateTime? toUtc, int limit) => store.QueryMetricsAsync(new MetricQueryOptions
        {
            Name = name,
            FromUtc = fromUtc,
            ToUtc = toUtc,
            ServiceName = scope.Service,
            Environment = scope.Environment,
            InstanceId = scope.Instance,
            AllowedServices = scope.AllowedServices,
            Limit = limit
        }, cancellationToken);

        var newest = await Query(scope.FromUtc, scope.ToUtc, MaxRows).ConfigureAwait(false);
        if (newest.Count < MaxRows || scope.FromUtc is not { } start) return Permitted(newest);

        var length = TimeSpan.FromTicks(((scope.ToUtc ?? DateTime.UtcNow) - start).Ticks / Slices);
        if (length <= TimeSpan.Zero) return Permitted(newest);

        var result = new List<MetricPoint>(MaxRows);
        foreach (var group in Enumerable.Range(0, Slices).Chunk(ParallelQueries))
        {
            var parts = await Task.WhenAll(group.Select(i =>
                Query(start + length * i, start + length * (i + 1) - TimeSpan.FromTicks(1), MaxRows / Slices).AsTask())).ConfigureAwait(false);
            foreach (var part in parts) result.AddRange(part);
        }
        return Permitted(result);

        // Stores of other vendors may not know the filter for permitted services yet.
        IReadOnlyList<MetricPoint> Permitted(IReadOnlyList<MetricPoint> points)
            => scope.AllowedServices is not { } allowed ? points : points.Where(p => allowed.Contains(p.ServiceName, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    public static List<MetricSeries> Build(IReadOnlyList<MetricPoint> points)
    {
        var severalServices = points.Select(p => p.ServiceName).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
        var severalInstances = points.Select(p => p.InstanceId).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();

        return points
            .GroupBy(p => CreateLabel(p, severalServices, severalInstances), StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, Points: g.OrderBy(p => p.TimestampUtc).ToList()))
            .OrderByDescending(g => g.Points.Count)
            .Take(MaxSeries)
            .Select(g => new MetricSeries { Label = g.Key, Latest = g.Points[^1].Value, Points = Reduce(g.Points) })
            .OrderBy(s => s.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string CreateLabel(MetricPoint point, bool includeService, bool includeInstance)
    {
        var parts = new List<string>();
        if (includeService && point.ServiceName.Length > 0) parts.Add(point.ServiceName);
        if (includeInstance && point.InstanceId.Length > 0) parts.Add(point.InstanceId);
        if (point.Tags is { Count: > 0 }) parts.AddRange(point.Tags.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $"{t.Key}={t.Value}"));
        return parts.Count > 0 ? string.Join(" · ", parts) : point.Name;
    }

    /// <summary>Averages neighboring gauge values; counters only grow, so their last value represents the interval.</summary>
    private static List<MetricSeriesPoint> Reduce(List<MetricPoint> points)
    {
        var size = (int)Math.Ceiling((double)points.Count / MaxPoints);
        return points.Chunk(Math.Max(1, size))
            .Select(c => new MetricSeriesPoint(c[^1].TimestampUtc, Math.Round(c[^1].Type == MetricType.Counter ? c[^1].Value : c.Average(p => p.Value), 4)))
            .ToList();
    }
}
