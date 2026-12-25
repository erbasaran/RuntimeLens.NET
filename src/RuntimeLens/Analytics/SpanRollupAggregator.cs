using RuntimeLens.Abstractions.Models;
using RuntimeLens.Storage.Relational;

namespace RuntimeLens.Analytics;

/// <summary>
/// Aggregates spans into fixed time buckets at several resolutions. Rows are identified by a writer-unique key and are always
/// written with absolute values, so persisting the same row again after a failure cannot double-count.
/// </summary>
internal sealed class SpanRollupAggregator
{
    /// <summary>10 seconds for live views, 2 minutes for intraday views, 1 hour for weeks, and 1 day for quarters and years.</summary>
    public static readonly int[] DefaultResolutions = { 10, 120, 3600, 86_400 };

    /// <summary>How long each entry of <see cref="DefaultResolutions"/> is retained. The coarse ones follow trace retention.</summary>
    public static readonly TimeSpan[] DefaultRetention = { TimeSpan.FromHours(2), TimeSpan.FromHours(50), TimeSpan.MaxValue, TimeSpan.MaxValue };

    private const int MaxNameLength = 200;
    private const string OverflowName = "(other)";

    private readonly int[] _resolutions;
    private readonly int _maxOpenRows;
    private readonly string _writerId = Guid.NewGuid().ToString("N").Substring(0, 12);
    private readonly Dictionary<RollupKey, OpenRow> _open = new();
    private readonly object _lock = new();
    private long _sequence;

    public SpanRollupAggregator(int[]? resolutions = null, int maxOpenRows = 20_000)
    {
        _resolutions = resolutions ?? DefaultResolutions;
        _maxOpenRows = Math.Max(100, maxOpenRows);
    }

    private readonly record struct RollupKey(
        int Resolution,
        long Bucket,
        string Service,
        string Environment,
        string Instance,
        bool IsEntry,
        TelemetrySpanKind Kind,
        string Category,
        string Name,
        string DependencySystem,
        string DependencyTarget,
        string DependencyName,
        int StatusCode,
        string ErrorType);

    private sealed class OpenRow
    {
        public OpenRow(SpanRollup row) => Row = row;
        public SpanRollup Row { get; }
        public bool Dirty { get; set; }
    }

    /// <summary>
    /// Selects the finest resolution that still covers <paramref name="fromUtc"/> and is not finer than necessary.
    /// </summary>
    public static int SelectResolution(DateTime fromUtc, DateTime toUtc, DateTime nowUtc)
    {
        var range = toUtc - fromUtc;
        if (range <= TimeSpan.FromMinutes(70) && nowUtc - fromUtc <= DefaultRetention[0]) return DefaultResolutions[0];
        if (range <= TimeSpan.FromHours(25) && nowUtc - fromUtc <= DefaultRetention[1]) return DefaultResolutions[1];
        return range <= TimeSpan.FromDays(45) ? DefaultResolutions[2] : DefaultResolutions[3];
    }

    public static DateTime FloorToBucket(DateTime time, int resolutionSeconds)
    {
        var utc = SqlDialect.ToUtc(time);
        var ticks = TimeSpan.TicksPerSecond * resolutionSeconds;
        return new DateTime(utc.Ticks - (utc.Ticks % ticks), DateTimeKind.Utc);
    }

    public void Add(TraceSnapshot span)
    {
        if (span is null) return;

        var isEntry = span.IsEntrySpan();
        var isError = span.IsError();
        var dependency = span.Dependency;
        var name = TelemetryNormalizer.GetGroupName(span);
        if (name.Length > MaxNameLength) name = name.Substring(0, MaxNameLength);
        var errorType = isError ? (span.Exception?.Type is { Length: > 0 } type ? type : $"HTTP {span.HttpStatusCode}") : string.Empty;

        // Inbound requests keep their host so that callers can be matched to this service on the topology map.
        var target = dependency?.Target ?? (span.Kind == TelemetrySpanKind.Server ? span.HttpDetails?.Host ?? string.Empty : string.Empty);

        lock (_lock)
        {
            foreach (var resolution in _resolutions)
            {
                var bucket = FloorToBucket(span.StartTimestampUtc, resolution);
                var key = new RollupKey(
                    resolution, bucket.Ticks, span.ServiceName, span.Environment, span.InstanceId, isEntry, span.Kind, span.Category, name,
                    dependency?.System ?? string.Empty, target, dependency?.Name ?? string.Empty, span.HttpStatusCode ?? 0, errorType);

                if (!_open.TryGetValue(key, out var open))
                {
                    if (_open.Count >= _maxOpenRows)
                    {
                        key = key with { Name = OverflowName, DependencyTarget = string.Empty, DependencyName = string.Empty, StatusCode = 0, ErrorType = isError ? OverflowName : string.Empty };
                        _open.TryGetValue(key, out open);
                    }

                    if (open is null)
                    {
                        open = new OpenRow(new SpanRollup
                        {
                            Id = _writerId + (++_sequence).ToString("x"),
                            BucketUtc = bucket,
                            ResolutionSeconds = resolution,
                            ServiceName = key.Service,
                            Environment = key.Environment,
                            InstanceId = key.Instance,
                            IsEntry = isEntry,
                            Kind = span.Kind,
                            Category = key.Category,
                            Name = key.Name,
                            DependencyType = dependency?.Type ?? string.Empty,
                            DependencySystem = key.DependencySystem,
                            DependencyTarget = key.DependencyTarget,
                            DependencyName = key.DependencyName,
                            StatusCode = key.StatusCode,
                            ErrorType = key.ErrorType
                        });
                        _open[key] = open;
                    }
                }

                var row = open.Row;
                row.Count++;
                if (isError) row.ErrorCount++;
                row.SumDurationMs += span.DurationMs;
                if (span.DurationMs > row.MaxDurationMs) row.MaxDurationMs = span.DurationMs;
                row.SumMemoryBytes += span.MemoryAllocatedBytes;
                row.Histogram.Record(span.DurationMs);
                open.Dirty = true;
            }
        }
    }

    /// <summary>
    /// Returns copies of all rows modified since the previous call and forgets buckets that can no longer receive spans.
    /// </summary>
    public List<SpanRollup> TakeDirty(DateTime nowUtc)
    {
        var result = new List<SpanRollup>();
        lock (_lock)
        {
            List<RollupKey>? closed = null;
            foreach (var pair in _open)
            {
                if (pair.Value.Dirty)
                {
                    pair.Value.Dirty = false;
                    result.Add(Clone(pair.Value.Row));
                }

                if (nowUtc - pair.Value.Row.BucketUtc > TimeSpan.FromSeconds(pair.Key.Resolution * 2L + 60))
                {
                    (closed ??= new List<RollupKey>()).Add(pair.Key);
                }
            }

            if (closed != null)
            {
                foreach (var key in closed) _open.Remove(key);
            }
        }
        return result;
    }

    public void Clear()
    {
        lock (_lock) _open.Clear();
    }

    /// <summary>
    /// Aggregates a bounded set of spans in one pass for stores that do not maintain rollups themselves.
    /// </summary>
    public static List<SpanRollup> Aggregate(IEnumerable<TraceSnapshot> spans, int resolutionSeconds)
    {
        var aggregator = new SpanRollupAggregator(new[] { resolutionSeconds });
        foreach (var span in spans)
        {
            TelemetryNormalizer.Normalize(span);
            aggregator.Add(span);
        }

        lock (aggregator._lock)
        {
            return aggregator._open.Values.Select(o => o.Row).ToList();
        }
    }

    private static SpanRollup Clone(SpanRollup row)
    {
        var histogram = new LatencyHistogram();
        histogram.Merge(row.Histogram);
        return new SpanRollup
        {
            Id = row.Id,
            BucketUtc = row.BucketUtc,
            ResolutionSeconds = row.ResolutionSeconds,
            ServiceName = row.ServiceName,
            Environment = row.Environment,
            InstanceId = row.InstanceId,
            IsEntry = row.IsEntry,
            Kind = row.Kind,
            Category = row.Category,
            Name = row.Name,
            DependencyType = row.DependencyType,
            DependencySystem = row.DependencySystem,
            DependencyTarget = row.DependencyTarget,
            DependencyName = row.DependencyName,
            StatusCode = row.StatusCode,
            ErrorType = row.ErrorType,
            Count = row.Count,
            ErrorCount = row.ErrorCount,
            SumDurationMs = row.SumDurationMs,
            MaxDurationMs = row.MaxDurationMs,
            SumMemoryBytes = row.SumMemoryBytes,
            Histogram = histogram
        };
    }
}
