using System.Collections.Concurrent;
using System.Globalization;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;
using RuntimeLens.Options;

namespace RuntimeLens.Dashboard.Analytics;

/// <summary>
/// Single source of every aggregated number shown by the dashboard. It reads pre-aggregated rollups, so results are exact for
/// any traffic volume and their cost depends on the number of distinct operations instead of the number of requests.
/// Identical requests that arrive at the same time, for example from the widgets of one dashboard, share one store query.
/// </summary>
internal sealed partial class TelemetryAnalytics
{
    private const int FallbackSpanLimit = 5000;
    private const int MaxCacheEntries = 256;
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LongestRange = TimeSpan.FromDays(366);
    private static readonly TimeSpan DimensionRange = TimeSpan.FromDays(7);
    private static readonly TimeSpan DimensionLifetime = TimeSpan.FromSeconds(20);
    private const long EmptyLifetimeMs = 1000;

    private readonly IRuntimeLensStore _store;
    private readonly RuntimeLensOptions _options;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    public TelemetryAnalytics(IRuntimeLensStore store, RuntimeLensOptions options)
    {
        _store = store;
        _options = options;
    }

    private sealed class CacheEntry(long lifetimeMs, Func<Task<object>> factory)
    {
        private readonly Lazy<Task<object>> _value = new(factory);
        private long _expiresAt = System.Environment.TickCount64 + lifetimeMs;

        public Task<object> Value => _value.Value;

        /// <summary>A query that is still running is never repeated, otherwise a slow store would receive ever more work.</summary>
        public bool IsExpired => System.Environment.TickCount64 >= Interlocked.Read(ref _expiresAt) && (!_value.IsValueCreated || _value.Value.IsCompleted);

        public void ExpireAfter(long milliseconds)
        {
            var expiresAt = System.Environment.TickCount64 + milliseconds;
            if (expiresAt < Interlocked.Read(ref _expiresAt)) Interlocked.Exchange(ref _expiresAt, expiresAt);
        }
    }

    /// <summary>Forgets all cached results, for example after telemetry was cleared.</summary>
    public void Invalidate() => _cache.Clear();

    private async Task<T> CachedAsync<T>(
        string key, TimeSpan lifetime, Func<CancellationToken, Task<T>> query, CancellationToken cancellationToken, Func<T, bool>? isEmpty = null)
        where T : class
    {
        if (_cache.Count > MaxCacheEntries)
        {
            foreach (var pair in _cache)
            {
                if (pair.Value.IsExpired) _cache.TryRemove(pair);
            }
            if (_cache.Count > MaxCacheEntries) _cache.Clear();
        }

        while (true)
        {
            var entry = _cache.GetOrAdd(key, _ => new CacheEntry((long)lifetime.TotalMilliseconds, async () =>
            {
                // Other requests may wait for the same result, so a client that disconnects must not cancel it.
                using var timeout = new CancellationTokenSource(QueryTimeout);
                return await query(timeout.Token).ConfigureAwait(false);
            }));

            if (entry.IsExpired)
            {
                _cache.TryRemove(new KeyValuePair<string, CacheEntry>(key, entry));
                continue;
            }

            try
            {
                var result = (T)await entry.Value.WaitAsync(cancellationToken).ConfigureAwait(false);

                // Queries without a result are cheap, and the first telemetry of a new installation should show up at once.
                if (isEmpty?.Invoke(result) == true) entry.ExpireAfter(EmptyLifetimeMs);
                return result;
            }
            catch when (entry.Value.IsFaulted || entry.Value.IsCanceled)
            {
                _cache.TryRemove(new KeyValuePair<string, CacheEntry>(key, entry));
                throw;
            }
        }
    }

    /// <summary>Loads the rollups of a scope. Ranges without a start begin with the oldest stored data.</summary>
    public async Task<AnalyticsData> LoadAsync(AnalyticsScope scope, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var to = scope.ToUtc is { } end && end < now ? end : now;
        if (scope.IsEmpty) return new AnalyticsData([], scope.FromUtc ?? to.AddMinutes(-15), to);

        var from = scope.FromUtc ?? await FindOldestAsync(scope, to, cancellationToken).ConfigureAwait(false);
        if (from > to) return new AnalyticsData([], from, to);
        return await QueryAsync(scope, from, to, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Loads the equally long range that precedes <paramref name="current"/>, which gives each number a reference.</summary>
    public async Task<AnalyticsData?> LoadPreviousAsync(AnalyticsScope scope, AnalyticsData current, CancellationToken cancellationToken)
    {
        if (scope.FromUtc is null || scope.IsEmpty) return null;
        var from = current.FromUtc - (current.ToUtc - current.FromUtc);
        var data = await QueryAsync(scope, from, current.FromUtc, cancellationToken).ConfigureAwait(false);

        // The bucket that contains the boundary belongs to the current range.
        return data with { Rows = data.Rows.Where(r => r.BucketUtc.AddSeconds(r.ResolutionSeconds) <= current.FromUtc.AddSeconds(r.ResolutionSeconds / 2.0)).ToList() };
    }

    private async Task<DateTime> FindOldestAsync(AnalyticsScope scope, DateTime to, CancellationToken cancellationToken)
    {
        // Narrow down step by step: the first query reads daily rows, the next ones reach the finest resolution that is available.
        var from = to - LongestRange;
        for (var i = 0; i < 3; i++)
        {
            var data = await QueryAsync(scope, from, to, cancellationToken).ConfigureAwait(false);
            if (data.Rows.Count == 0) return i == 0 ? to.AddMinutes(-15) : from;
            var oldest = data.Rows.Min(r => r.BucketUtc);
            if (oldest <= from) return oldest;
            from = oldest;
        }
        return from;
    }

    private Task<AnalyticsData> QueryAsync(AnalyticsScope scope, DateTime from, DateTime to, CancellationToken cancellationToken)
    {
        var range = to - from;
        var lifetime = range <= TimeSpan.FromHours(2) ? TimeSpan.FromSeconds(1) : range <= TimeSpan.FromDays(2) ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(20);
        var key = string.Join("\u001f", "rollups", Slot(from, lifetime), Slot(to, lifetime), scope.Service, scope.Environment, scope.Instance, AllowedKey(scope.AllowedServices));
        return CachedAsync(key, lifetime, async ct => new AnalyticsData(await QueryStoreAsync(scope, from, to, ct).ConfigureAwait(false), from, to), cancellationToken, data => data.Rows.Count == 0);
    }

    private async Task<IReadOnlyList<SpanRollup>> QueryStoreAsync(AnalyticsScope scope, DateTime from, DateTime to, CancellationToken cancellationToken)
    {
        if (_store is ISpanRollupStore rollups)
        {
            return await rollups.QuerySpanRollupsAsync(new SpanRollupQuery
            {
                FromUtc = from,
                ToUtc = to,
                ServiceName = scope.Service,
                Environment = scope.Environment,
                InstanceId = scope.Instance,
                AllowedServices = scope.AllowedServices
            }, cancellationToken).ConfigureAwait(false);
        }

        // Custom stores without rollups: aggregate the newest spans, which is the best that can be done without loading everything.
        var spans = await _store.GetTracesInRangeAsync(from, to, scope.Service, scope.Environment, scope.Instance, FallbackSpanLimit, cancellationToken).ConfigureAwait(false);
        var permitted = scope.AllowedServices is null ? spans : spans.Where(s => scope.AllowedServices.Contains(s.ServiceName, StringComparer.OrdinalIgnoreCase));
        return SpanRollupAggregator.Aggregate(permitted, SpanRollupAggregator.SelectResolution(from, to, DateTime.UtcNow));
    }

    /// <summary>
    /// Values for the filter bar. They cover the last week and ignore the active filters, so selecting one value
    /// does not remove the others and a service stays selectable while it is idle.
    /// </summary>
    public Task<DimensionSet> GetDimensionsAsync(IReadOnlyCollection<string>? allowedServices, CancellationToken cancellationToken)
        => CachedAsync("dimensions\u001f" + AllowedKey(allowedServices), DimensionLifetime, async ct =>
        {
            var now = DateTime.UtcNow;
            var scope = new AnalyticsScope(now - DimensionRange, now, string.Empty, string.Empty, string.Empty, allowedServices);
            var rows = scope.IsEmpty ? [] : (await QueryAsync(scope, now - DimensionRange, now, ct).ConfigureAwait(false)).Rows;

            var includeHost = allowedServices is null || allowedServices.Contains(_options.ServiceName, StringComparer.OrdinalIgnoreCase);
            return new DimensionSet
            {
                Services = allowedServices is null ? Distinct(rows.Select(r => r.ServiceName).Append(_options.ServiceName)) : Distinct(allowedServices),
                Environments = Distinct(rows.Select(r => r.Environment).Append(includeHost ? _options.Environment : string.Empty)),
                Instances = Distinct(rows.Select(r => r.InstanceId).Append(includeHost ? _options.InstanceId : string.Empty)),
                Categories = Distinct(rows.Select(r => r.Category))
            };
        }, cancellationToken);

    private static List<string> Distinct(IEnumerable<string?> values)
        => values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Groups rollups into at most about <paramref name="targetPoints"/> evenly spaced points, including empty ones.</summary>
    public static TimeSeries CreateSeries(IEnumerable<SpanRollup> rows, DateTime from, DateTime to, int targetPoints = 60)
    {
        var buckets = new Dictionary<long, RollupStats>();
        var materialized = rows as IReadOnlyCollection<SpanRollup> ?? rows.ToList();
        var resolution = materialized.Count > 0 ? materialized.Max(r => r.ResolutionSeconds) : SpanRollupAggregator.SelectResolution(from, to, DateTime.UtcNow);
        var step = SelectStep(to - from, resolution, targetPoints);
        var stepTicks = step * TimeSpan.TicksPerSecond;

        foreach (var row in materialized)
        {
            var slot = row.BucketUtc.Ticks / stepTicks;
            if (!buckets.TryGetValue(slot, out var stats)) buckets[slot] = stats = new RollupStats();
            stats.Add(row);
        }

        var points = new List<SeriesPoint>();
        for (var slot = from.Ticks / stepTicks; slot <= to.Ticks / stepTicks; slot++)
        {
            buckets.TryGetValue(slot, out var stats);
            points.Add(new SeriesPoint
            {
                TimestampUtc = new DateTime(slot * stepTicks, DateTimeKind.Utc),
                Count = stats?.Count ?? 0,
                ErrorCount = stats?.Errors ?? 0,
                AvgMs = RollupStats.Round(stats?.AverageMs ?? 0),
                P50Ms = RollupStats.Round(stats?.Percentile(50) ?? 0),
                P95Ms = RollupStats.Round(stats?.Percentile(95) ?? 0),
                P99Ms = RollupStats.Round(stats?.Percentile(99) ?? 0)
            });
        }

        return new TimeSeries { StepSeconds = step, Points = points };
    }

    private static readonly int[] Steps =
    [
        10, 20, 30, 60, 120, 240, 360, 600, 1200, 1800, 3600, 7200, 10_800, 21_600, 43_200, 86_400, 172_800, 604_800, 1_209_600, 2_592_000
    ];

    internal static int SelectStep(TimeSpan range, int resolutionSeconds, int targetPoints)
    {
        // A range is widened to whole buckets, so an hour is a little longer than an hour and must not fall into the next step.
        var ideal = range.TotalSeconds / Math.Max(1, targetPoints) * 0.95;
        foreach (var step in Steps)
        {
            if (step >= ideal && step >= resolutionSeconds && step % resolutionSeconds == 0) return step;
        }
        return Math.Max(resolutionSeconds, Steps[^1]);
    }

    /// <summary>Groups entry spans by operation, most time-consuming first.</summary>
    public List<OperationStats> GetOperations(AnalyticsData data, bool perService = false)
        => ToOperations(data.Entries, data.Seconds, _options.Filters.SlowRequestThresholdMs, perService);

    private static List<OperationStats> ToOperations(IEnumerable<SpanRollup> rows, double seconds, double slowThresholdMs, bool perService = false, int limit = int.MaxValue)
    {
        var groups = rows
            .GroupBy(r => (Name: r.Name.ToUpperInvariant(), Service: perService ? r.ServiceName.ToUpperInvariant() : string.Empty))
            .Select(g => (Sample: g.First(), Stats: RollupStats.From(g), Services: g))
            .OrderByDescending(g => g.Stats.TotalMs)
            .ToList();
        var total = groups.Sum(g => g.Stats.TotalMs);

        return groups.Take(limit).Select(g => new OperationStats
        {
            OperationName = g.Sample.Name,
            Category = g.Sample.Category,
            Kind = g.Sample.Kind.ToString(),
            ServiceName = g.Sample.ServiceName,
            Count = g.Stats.Count,
            Rps = Math.Round(g.Stats.Count / seconds, 3),
            ErrorCount = g.Stats.Errors,
            ErrorRatePercent = RollupStats.Round(g.Stats.ErrorRatePercent),
            SlowCount = g.Stats.CountAbove(slowThresholdMs),
            AvgLatencyMs = RollupStats.Round(g.Stats.AverageMs),
            P50LatencyMs = RollupStats.Round(g.Stats.Percentile(50)),
            P95LatencyMs = RollupStats.Round(g.Stats.Percentile(95)),
            P99LatencyMs = RollupStats.Round(g.Stats.Percentile(99)),
            MaxLatencyMs = RollupStats.Round(g.Stats.MaxMs),
            AvgMemoryBytes = g.Stats.AverageMemoryBytes,
            ImpactPercent = total > 0 ? Math.Round(g.Stats.TotalMs / total * 100.0, 1) : 0
        }).ToList();
    }

    /// <summary>Groups outbound and consumed calls by the component they talk to, most time-consuming first.</summary>
    public List<DependencyStats> GetDependencies(AnalyticsData data, int operationsPerDependency = 25)
    {
        var groups = data.Rows
            .Where(r => r.DependencySystem.Length > 0)
            .GroupBy(r => (r.DependencyType, r.DependencySystem, Target: r.DependencyTarget.ToUpperInvariant(), Name: r.DependencyName.ToUpperInvariant()))
            .Select(g => (Sample: g.First(), Rows: g.ToList(), Stats: RollupStats.From(g)))
            .OrderByDescending(g => g.Stats.TotalMs)
            .ToList();
        var total = groups.Sum(g => g.Stats.TotalMs);

        return groups.Select(g => new DependencyStats
        {
            Id = DependencyId(g.Sample),
            Type = g.Sample.DependencyType,
            System = g.Sample.DependencySystem,
            Target = g.Sample.DependencyTarget,
            Name = g.Sample.DependencyName,
            Count = g.Stats.Count,
            Rps = Math.Round(g.Stats.Count / data.Seconds, 3),
            ErrorCount = g.Stats.Errors,
            ErrorRatePercent = RollupStats.Round(g.Stats.ErrorRatePercent),
            SlowCount = g.Stats.CountAbove(GetSlowThreshold(g.Sample.DependencyType)),
            AvgLatencyMs = RollupStats.Round(g.Stats.AverageMs),
            P95LatencyMs = RollupStats.Round(g.Stats.Percentile(95)),
            MaxLatencyMs = RollupStats.Round(g.Stats.MaxMs),
            ImpactPercent = total > 0 ? Math.Round(g.Stats.TotalMs / total * 100.0, 1) : 0,
            Services = Distinct(g.Rows.Select(r => r.ServiceName)),
            Operations = ToOperations(g.Rows, data.Seconds, GetSlowThreshold(g.Sample.DependencyType), limit: operationsPerDependency)
        }).ToList();
    }

    public double GetSlowThreshold(string dependencyType) => dependencyType switch
    {
        DependencyTypes.Database => _options.Alerting.SlowSqlThresholdMs,
        DependencyTypes.Cache => _options.Alerting.SlowRedisThresholdMs,
        _ => _options.Filters.SlowRequestThresholdMs
    };

    private static string DependencyId(SpanRollup row)
        => string.Join('|', row.DependencyType, row.DependencySystem, row.DependencyTarget, row.DependencyName).ToLowerInvariant();

    /// <summary>
    /// Counts failures per exception type. An exception that leaves a dependency call and then the request itself is recorded
    /// on both spans, so the larger of both counts is the number of failures.
    /// </summary>
    public static List<(string Type, long Count, List<string> Operations, List<string> Services)> GetExceptions(AnalyticsData data)
        => data.Rows
            .Where(r => r.ErrorCount > 0 && r.ErrorType.Length > 0 && !r.ErrorType.StartsWith("HTTP ", StringComparison.Ordinal))
            .GroupBy(r => r.ErrorType, StringComparer.OrdinalIgnoreCase)
            .Select(g => (
                Type: g.First().ErrorType,
                Count: Math.Max(g.Where(r => r.IsEntry).Sum(r => r.ErrorCount), g.Where(r => !r.IsEntry).Sum(r => r.ErrorCount)),
                Operations: g.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.First().IsEntry).ThenByDescending(n => n.Sum(r => r.ErrorCount)).Select(n => n.Key).Take(5).ToList(),
                Services: Distinct(g.Select(r => r.ServiceName))))
            .OrderByDescending(g => g.Count)
            .ToList();

    private static string Slot(DateTime value, TimeSpan size) => (value.Ticks / size.Ticks).ToString(CultureInfo.InvariantCulture);

    private static string AllowedKey(IReadOnlyCollection<string>? allowed)
        => allowed is null ? "*" : string.Join('\u001e', allowed.Select(a => a.ToUpperInvariant()).OrderBy(a => a, StringComparer.Ordinal));
}
