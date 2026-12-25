using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;

namespace RuntimeLens.Storage;

/// <summary>
/// Bounded in-memory rollup history. Keeps throughput, latency, and topology statistics accurate after individual spans
/// have been evicted from the ring buffer.
/// </summary>
internal sealed class InMemoryRollupStore
{
    private const int MaxRowsPerResolution = 12_000;

    private readonly SpanRollupAggregator _aggregator = new();
    private readonly object _lock = new();
    private readonly Dictionary<int, Dictionary<string, SpanRollup>> _rows = SpanRollupAggregator.DefaultResolutions.ToDictionary(r => r, _ => new Dictionary<string, SpanRollup>());
    private readonly Dictionary<int, DateTime> _evictedUntil = new();

    public void Add(TraceSnapshot span) => _aggregator.Add(span);

    public IReadOnlyList<SpanRollup> Query(SpanRollupQuery query, DateTime nowUtc)
    {
        lock (_lock)
        {
            Collect(nowUtc);

            var resolution = SpanRollupAggregator.SelectResolution(query.FromUtc, query.ToUtc, nowUtc);
            foreach (var candidate in SpanRollupAggregator.DefaultResolutions)
            {
                // Fall back to a coarser resolution when the finer one was trimmed by the row cap.
                if (candidate < resolution) continue;
                resolution = candidate;
                if (!_evictedUntil.TryGetValue(candidate, out var evicted) || evicted < query.FromUtc) break;
            }

            var from = SpanRollupAggregator.FloorToBucket(query.FromUtc, resolution);
            return _rows[resolution].Values.Where(r => r.BucketUtc >= from && r.BucketUtc <= query.ToUtc && RollupFilter.Matches(r, query)).ToList();
        }
    }

    public void Trim(DateTime nowUtc)
    {
        lock (_lock) Collect(nowUtc);
    }

    public void Clear()
    {
        lock (_lock)
        {
            _aggregator.Clear();
            foreach (var rows in _rows.Values) rows.Clear();
            _evictedUntil.Clear();
        }
    }

    private void Collect(DateTime nowUtc)
    {
        foreach (var row in _aggregator.TakeDirty(nowUtc))
        {
            _rows[row.ResolutionSeconds][row.Id] = row;
        }

        for (var i = 0; i < SpanRollupAggregator.DefaultResolutions.Length; i++)
        {
            var resolution = SpanRollupAggregator.DefaultResolutions[i];
            var retention = SpanRollupAggregator.DefaultRetention[i];
            var rows = _rows[resolution];

            if (retention != TimeSpan.MaxValue && rows.Count > 0)
            {
                Evict(rows, resolution, nowUtc - retention);
            }

            if (rows.Count > MaxRowsPerResolution)
            {
                var ordered = rows.Values.Select(r => r.BucketUtc).OrderBy(b => b).ToArray();
                Evict(rows, resolution, ordered[ordered.Length - (MaxRowsPerResolution * 3 / 4)]);
            }
        }
    }

    private void Evict(Dictionary<string, SpanRollup> rows, int resolution, DateTime cutoff)
    {
        var expired = rows.Values.Where(r => r.BucketUtc < cutoff).Select(r => r.Id).ToList();
        if (expired.Count == 0) return;
        foreach (var id in expired) rows.Remove(id);
        _evictedUntil[resolution] = cutoff;
    }
}

internal static class RollupFilter
{
    public static bool Matches(SpanRollup row, SpanRollupQuery query)
        => (string.IsNullOrEmpty(query.ServiceName) || row.ServiceName.Equals(query.ServiceName, StringComparison.OrdinalIgnoreCase)) &&
           (string.IsNullOrEmpty(query.Environment) || row.Environment.Equals(query.Environment, StringComparison.OrdinalIgnoreCase)) &&
           (string.IsNullOrEmpty(query.InstanceId) || row.InstanceId.Equals(query.InstanceId, StringComparison.OrdinalIgnoreCase)) &&
           IsAllowed(row.ServiceName, query.AllowedServices);

    public static bool IsAllowed(string service, IReadOnlyCollection<string>? allowed)
    {
        if (allowed is null) return true;
        foreach (var candidate in allowed)
        {
            if (candidate.Equals(service, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
