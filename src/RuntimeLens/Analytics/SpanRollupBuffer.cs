using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Analytics;

/// <summary>
/// Collects rollups between database writes. Rows carry absolute values, so rows returned after a failed write are simply
/// superseded by newer versions and nothing is lost or counted twice.
/// </summary>
internal sealed class SpanRollupBuffer
{
    private const int DefaultMaxPendingRows = 100_000;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(2);

    private readonly int _maxPendingRows;

    private readonly SpanRollupAggregator _aggregator = new();
    private readonly object _lock = new();
    private Dictionary<string, SpanRollup> _pending = new(StringComparer.Ordinal);
    private DateTime _nextFlushUtc;

    public SpanRollupBuffer(int maxPendingRows = DefaultMaxPendingRows) => _maxPendingRows = Math.Max(1, maxPendingRows);

    public void Add(TraceSnapshot span) => _aggregator.Add(span);

    /// <summary>
    /// Takes the rows that must be written. Returns <c>false</c> when nothing changed or the last write was moments ago.
    /// </summary>
    public bool TryTake(DateTime nowUtc, bool force, out IReadOnlyList<SpanRollup> rows)
    {
        rows = Array.Empty<SpanRollup>();
        lock (_lock)
        {
            if (!force && nowUtc < _nextFlushUtc) return false;
            _nextFlushUtc = nowUtc + FlushInterval;

            foreach (var row in _aggregator.TakeDirty(nowUtc)) _pending[row.Id] = row;
            if (_pending.Count == 0) return false;

            rows = _pending.Values.ToList();
            _pending = new Dictionary<string, SpanRollup>(StringComparer.Ordinal);
            return true;
        }
    }

    /// <summary>
    /// Returns rows that could not be written so that the next attempt includes them. When a database is away for hours, the rows
    /// of the finest resolution are given up first: they only serve the live views.
    /// </summary>
    public void Restore(IReadOnlyList<SpanRollup> rows)
    {
        lock (_lock)
        {
            foreach (var row in rows)
            {
                if (!_pending.ContainsKey(row.Id)) _pending[row.Id] = row;
            }

            if (_pending.Count <= _maxPendingRows) return;
            foreach (var row in _pending.Values.OrderBy(static r => r.ResolutionSeconds).ThenBy(static r => r.BucketUtc).Take(_pending.Count - _maxPendingRows).ToList())
            {
                _pending.Remove(row.Id);
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _aggregator.Clear();
            _pending.Clear();
        }
    }
}
