using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;
using RuntimeLens.Options;

namespace RuntimeLens.Storage;

/// <summary>
/// Adapter enabling legacy custom <see cref="IStorageProvider"/> implementations to work seamlessly
/// with <see cref="IRuntimeLensStore"/> features (logs, metrics, runtime snapshots, dashboards, alerts, analytics, topology).
/// Spans are kept by the custom provider; recent spans are also aggregated in memory so that analytics never have to load them.
/// </summary>
public sealed class StorageProviderAdapter : IRuntimeLensStore, ISpanRollupStore, IServiceLinkStore, IMetricNameStore
{
    private const int SeedLimit = 5000;

    private readonly IStorageProvider _inner;
    private readonly InMemoryStorageProvider _fallback;
    private readonly SemaphoreSlim _seedLock = new(1, 1);
    private volatile bool _seeded;

    public string ProviderName => $"Custom ({_inner.GetType().Name})";

    public StorageProviderAdapter(IStorageProvider inner, StorageOptions? storageOptions = null, RetentionOptions? retentionOptions = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _fallback = new InMemoryStorageProvider(storageOptions ?? new StorageOptions(), retentionOptions);
    }

    public async ValueTask StoreAsync(TraceSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        if (!TelemetryNormalizer.TryPrepareForStorage(snapshot)) return;
        await _inner.StoreAsync(snapshot, cancellationToken).ConfigureAwait(false);
        _fallback.Add(snapshot);
    }

    public async ValueTask StoreTracesBatchAsync(IReadOnlyList<TraceSnapshot> snapshots, CancellationToken cancellationToken = default)
    {
        if (snapshots is null) return;
        for (var i = 0; i < snapshots.Count; i++)
        {
            await StoreAsync(snapshots[i], cancellationToken).ConfigureAwait(false);
        }
    }

    public ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesAsync(int limit = 100, int offset = 0, CancellationToken cancellationToken = default)
        => _inner.GetTracesAsync(limit, offset, cancellationToken);

    public ValueTask<PagedQueryResult<TraceSnapshot>> QueryTracesAsync(TraceQueryOptions queryOptions, CancellationToken cancellationToken = default)
        => _inner.QueryTracesAsync(queryOptions, cancellationToken);

    public ValueTask<TraceSnapshot?> GetTraceByIdAsync(string traceId, CancellationToken cancellationToken = default)
        => _inner.GetTraceByIdAsync(traceId, cancellationToken);

    public async ValueTask<IReadOnlyList<TraceSnapshot>> GetTraceSpansAsync(string traceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(traceId)) return [];
        var stored = await _inner.SearchTracesAsync(traceId, cancellationToken).ConfigureAwait(false);
        var recent = await _fallback.GetTraceSpansAsync(traceId, cancellationToken).ConfigureAwait(false);
        return recent.Concat(stored.Where(s => s.TraceId.Equals(traceId, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(s => s.SpanId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(s => s.StartTimestampUtc)
            .ToList();
    }

    public async ValueTask<IReadOnlyList<SpanRollup>> QuerySpanRollupsAsync(SpanRollupQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureSeededAsync(cancellationToken).ConfigureAwait(false);
        return await _fallback.QuerySpanRollupsAsync(query, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<ServiceLink>> GetServiceLinksAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        await EnsureSeededAsync(cancellationToken).ConfigureAwait(false);
        return await _fallback.GetServiceLinksAsync(fromUtc, toUtc, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Aggregates spans that the custom provider kept from earlier runs, once and only when analytics are requested.</summary>
    private async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        if (_seeded) return;
        await _seedLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_seeded) return;
            var stored = await _inner.GetTracesAsync(SeedLimit, 0, cancellationToken).ConfigureAwait(false);
            foreach (var span in stored.OrderBy(s => s.StartTimestampUtc)) _fallback.Add(span);
            _seeded = true;
        }
        finally
        {
            _seedLock.Release();
        }
    }

    public async ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesInRangeAsync(DateTime? fromUtc, DateTime? toUtc, string? serviceName = null, string? environment = null, string? instanceId = null, int limit = 5000, CancellationToken cancellationToken = default)
    {
        var all = await _inner.GetTracesAsync(limit, 0, cancellationToken).ConfigureAwait(false);
        IEnumerable<TraceSnapshot> q = all;
        if (fromUtc.HasValue) q = q.Where(s => s.StartTimestampUtc >= fromUtc.Value);
        if (toUtc.HasValue) q = q.Where(s => s.StartTimestampUtc <= toUtc.Value);
        if (!string.IsNullOrWhiteSpace(serviceName)) q = q.Where(s => s.ServiceName.Equals(serviceName, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(environment)) q = q.Where(s => s.Environment.Equals(environment, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(instanceId)) q = q.Where(s => s.InstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase));
        return q.ToList();
    }

    public ValueTask<IReadOnlyList<TraceSnapshot>> SearchTracesAsync(string query, CancellationToken cancellationToken = default)
        => _inner.SearchTracesAsync(query, cancellationToken);

    public ValueTask StoreLogsBatchAsync(IReadOnlyList<LogRecord> logs, CancellationToken cancellationToken = default)
        => _fallback.StoreLogsBatchAsync(logs, cancellationToken);

    public ValueTask<PagedQueryResult<LogRecord>> QueryLogsAsync(LogQueryOptions queryOptions, CancellationToken cancellationToken = default)
        => _fallback.QueryLogsAsync(queryOptions, cancellationToken);

    public ValueTask StoreMetricsBatchAsync(IReadOnlyList<MetricPoint> metrics, CancellationToken cancellationToken = default)
        => _fallback.StoreMetricsBatchAsync(metrics, cancellationToken);

    public ValueTask<IReadOnlyList<MetricPoint>> QueryMetricsAsync(MetricQueryOptions queryOptions, CancellationToken cancellationToken = default)
        => _fallback.QueryMetricsAsync(queryOptions, cancellationToken);

    public ValueTask<IReadOnlyList<string>> GetMetricNamesAsync(CancellationToken cancellationToken = default)
        => _fallback.GetMetricNamesAsync(cancellationToken);

    ValueTask<IReadOnlyList<string>> IMetricNameStore.GetMetricNamesAsync(IReadOnlyCollection<string> serviceNames, CancellationToken cancellationToken)
        => ((IMetricNameStore)_fallback).GetMetricNamesAsync(serviceNames, cancellationToken);

    public ValueTask StoreRuntimeSnapshotsBatchAsync(IReadOnlyList<RuntimeMetricsSnapshot> snapshots, CancellationToken cancellationToken = default)
        => _fallback.StoreRuntimeSnapshotsBatchAsync(snapshots, cancellationToken);

    public ValueTask<IReadOnlyList<RuntimeMetricsSnapshot>> GetRuntimeSnapshotsAsync(DateTime? fromUtc, DateTime? toUtc, string? serviceName = null, string? environment = null, string? instanceId = null, int limit = 500, CancellationToken cancellationToken = default)
        => _fallback.GetRuntimeSnapshotsAsync(fromUtc, toUtc, serviceName, environment, instanceId, limit, cancellationToken);

    public ValueTask StoreAlertAsync(DiagnosticAlert alert, CancellationToken cancellationToken = default)
        => _fallback.StoreAlertAsync(alert, cancellationToken);

    public ValueTask<bool> UpdateAlertStateAsync(string alertId, AlertState newState, string? acknowledgedBy = null, CancellationToken cancellationToken = default)
        => _fallback.UpdateAlertStateAsync(alertId, newState, acknowledgedBy, cancellationToken);

    public ValueTask<IReadOnlyList<DiagnosticAlert>> QueryAlertsAsync(AlertQueryOptions queryOptions, CancellationToken cancellationToken = default)
        => _fallback.QueryAlertsAsync(queryOptions, cancellationToken);

    public ValueTask<IReadOnlyList<DashboardDefinition>> GetDashboardsAsync(CancellationToken cancellationToken = default)
        => _fallback.GetDashboardsAsync(cancellationToken);

    public ValueTask<DashboardDefinition?> GetDashboardByIdAsync(string dashboardId, CancellationToken cancellationToken = default)
        => _fallback.GetDashboardByIdAsync(dashboardId, cancellationToken);

    public ValueTask SaveDashboardAsync(DashboardDefinition dashboard, CancellationToken cancellationToken = default)
        => _fallback.SaveDashboardAsync(dashboard, cancellationToken);

    public ValueTask<bool> DeleteDashboardAsync(string dashboardId, CancellationToken cancellationToken = default)
        => _fallback.DeleteDashboardAsync(dashboardId, cancellationToken);

    public ValueTask PurgeExpiredAsync(RetentionPolicy policy, CancellationToken cancellationToken = default)
        => _fallback.PurgeExpiredAsync(policy, cancellationToken);

    public async ValueTask<StorageStats> GetStorageStatsAsync(CancellationToken cancellationToken = default)
    {
        var fallbackStats = await _fallback.GetStorageStatsAsync(cancellationToken).ConfigureAwait(false);
        var traces = await _inner.GetTracesAsync(10000, 0, cancellationToken).ConfigureAwait(false);
        fallbackStats.ProviderName = ProviderName;
        fallbackStats.TraceCount = traces.Count;
        return fallbackStats;
    }

    public async ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        await _inner.ClearAsync(cancellationToken).ConfigureAwait(false);
        await _fallback.ClearAsync(cancellationToken).ConfigureAwait(false);
    }
}
