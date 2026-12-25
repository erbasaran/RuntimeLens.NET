using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Analytics;

/// <summary>
/// Converts between span rollups and the hourly request rollups exposed by <see cref="Abstractions.ITelemetryRollupStore"/>.
/// </summary>
internal static class HourlyRollupConverter
{
    public static IReadOnlyList<HourlyTelemetryRollup> ToHourly(IEnumerable<SpanRollup> rows, double slowThresholdMs)
    {
        var result = new Dictionary<(DateTime, string, string, string, string, string), HourlyTelemetryRollup>();
        foreach (var row in rows)
        {
            if (!row.IsEntry) continue;

            var hour = SpanRollupAggregator.FloorToBucket(row.BucketUtc, 3600);
            var key = (hour, row.ServiceName, row.Environment, row.InstanceId, row.Category, row.Name);
            if (!result.TryGetValue(key, out var target))
            {
                target = new HourlyTelemetryRollup
                {
                    BucketHourUtc = hour,
                    ServiceName = row.ServiceName,
                    Environment = row.Environment,
                    InstanceId = row.InstanceId,
                    Category = row.Category,
                    Endpoint = row.Name
                };
                result[key] = target;
            }

            target.RequestCount += row.Count;
            target.ErrorCount += row.ErrorCount;
            target.SlowCount += row.Histogram.CountAbove(slowThresholdMs);
            target.SumDurationMs += row.SumDurationMs;
            target.MaxDurationMs = Math.Max(target.MaxDurationMs, row.MaxDurationMs);
            target.SumMemoryBytes += row.SumMemoryBytes;
            switch (row.StatusCode / 100)
            {
                case 2: target.Status2xx += row.Count; break;
                case 3: target.Status3xx += row.Count; break;
                case 4: target.Status4xx += row.Count; break;
                case 5: target.Status5xx += row.Count; break;
            }
        }
        return result.Values.OrderBy(r => r.BucketHourUtc).ToList();
    }

    /// <summary>
    /// Upgrades a rollup written by RuntimeLens 2.0. Those rows have no latency distribution, so every request is recorded
    /// at the average duration of its row.
    /// </summary>
    public static IEnumerable<SpanRollup> FromHourly(HourlyTelemetryRollup source)
    {
        if (source.RequestCount <= 0) yield break;

        var average = source.SumDurationMs / source.RequestCount;
        var averageMemory = (double)source.SumMemoryBytes / source.RequestCount;
        var withoutStatus = Math.Max(0, source.RequestCount - source.Status2xx - source.Status3xx - source.Status4xx - source.Status5xx);
        var otherErrors = Math.Max(0, source.ErrorCount - source.Status5xx);

        var parts = new[] { (200, source.Status2xx), (300, source.Status3xx), (400, source.Status4xx), (500, source.Status5xx), (0, withoutStatus) };
        foreach (var resolution in new[] { 3600, 86_400 })
        {
            foreach (var (status, count) in parts)
            {
                if (count <= 0) continue;
                var row = new SpanRollup
                {
                    Id = "h" + Guid.NewGuid().ToString("N").Substring(0, 23),
                    BucketUtc = SpanRollupAggregator.FloorToBucket(source.BucketHourUtc, resolution),
                    ResolutionSeconds = resolution,
                    ServiceName = source.ServiceName,
                    Environment = source.Environment,
                    InstanceId = source.InstanceId,
                    IsEntry = true,
                    Kind = source.Category.Equals(TelemetryCategories.Http, StringComparison.OrdinalIgnoreCase) ? TelemetrySpanKind.Server : TelemetrySpanKind.Internal,
                    Category = source.Category,
                    Name = source.Endpoint,
                    StatusCode = status,
                    Count = count,
                    ErrorCount = status == 500 ? count : status == 0 ? Math.Min(count, otherErrors) : 0,
                    SumDurationMs = average * count,
                    MaxDurationMs = source.MaxDurationMs,
                    SumMemoryBytes = (long)(averageMemory * count)
                };
                row.Histogram.Record(average, count);
                yield return row;
            }
        }
    }
}
