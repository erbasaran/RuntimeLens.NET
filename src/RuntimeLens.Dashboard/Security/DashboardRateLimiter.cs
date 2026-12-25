using System.Collections.Concurrent;

namespace RuntimeLens.Dashboard.Security;

/// <summary>
/// Lightweight bounded sliding-window rate limiter protecting expensive dashboard API endpoints.
/// </summary>
public sealed class DashboardRateLimiter
{
    private sealed class CounterBucket
    {
        public long WindowStartTick;
        public int Count;
    }

    private readonly ConcurrentDictionary<string, CounterBucket> _buckets = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxPerMinute;

    public DashboardRateLimiter(int maxPerMinute = 180)
    {
        _maxPerMinute = Math.Max(1, maxPerMinute);
    }

    /// <summary>Whether <see cref="Allow"/> would refuse the client now. Does not count as a request.</summary>
    internal bool IsExhausted(string clientKey)
    {
        if (!_buckets.TryGetValue(clientKey, out var bucket)) return false;
        lock (bucket)
        {
            return bucket.Count >= _maxPerMinute && DateTime.UtcNow.Ticks - bucket.WindowStartTick < TimeSpan.TicksPerMinute;
        }
    }

    public bool Allow(string clientKey)
    {
        if (string.IsNullOrEmpty(clientKey)) clientKey = "unknown";

        if (_buckets.Count > 4096)
        {
            _buckets.Clear();
        }

        var nowTicks = DateTime.UtcNow.Ticks;
        var windowTicks = TimeSpan.FromMinutes(1).Ticks;

        var bucket = _buckets.GetOrAdd(clientKey, _ => new CounterBucket { WindowStartTick = nowTicks, Count = 0 });
        lock (bucket)
        {
            if (nowTicks - bucket.WindowStartTick >= windowTicks)
            {
                bucket.WindowStartTick = nowTicks;
                bucket.Count = 1;
                return true;
            }

            bucket.Count++;
            return bucket.Count <= _maxPerMinute;
        }
    }
}
