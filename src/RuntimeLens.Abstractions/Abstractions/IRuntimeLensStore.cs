using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Abstractions;

/// <summary>
/// Unified observability storage abstraction extending <see cref="IStorageProvider"/> for traces,
/// structured logs, metrics, runtime snapshots, alerts, and dashboard definitions.
/// </summary>
public interface IRuntimeLensStore : IStorageProvider
{
    string ProviderName { get; }

    ValueTask StoreTracesBatchAsync(IReadOnlyList<TraceSnapshot> snapshots, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<TraceSnapshot>> GetTraceSpansAsync(string traceId, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesInRangeAsync(DateTime? fromUtc, DateTime? toUtc, string? serviceName = null, string? environment = null, string? instanceId = null, int limit = 5000, CancellationToken cancellationToken = default);

    ValueTask StoreLogsBatchAsync(IReadOnlyList<LogRecord> logs, CancellationToken cancellationToken = default);
    ValueTask<PagedQueryResult<LogRecord>> QueryLogsAsync(LogQueryOptions queryOptions, CancellationToken cancellationToken = default);

    ValueTask StoreMetricsBatchAsync(IReadOnlyList<MetricPoint> metrics, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<MetricPoint>> QueryMetricsAsync(MetricQueryOptions queryOptions, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<string>> GetMetricNamesAsync(CancellationToken cancellationToken = default);

    ValueTask StoreRuntimeSnapshotsBatchAsync(IReadOnlyList<RuntimeMetricsSnapshot> snapshots, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<RuntimeMetricsSnapshot>> GetRuntimeSnapshotsAsync(DateTime? fromUtc, DateTime? toUtc, string? serviceName = null, string? environment = null, string? instanceId = null, int limit = 500, CancellationToken cancellationToken = default);

    /// <summary>Stores an alert. An alert with the same id is replaced.</summary>
    ValueTask StoreAlertAsync(DiagnosticAlert alert, CancellationToken cancellationToken = default);
    ValueTask<bool> UpdateAlertStateAsync(string alertId, AlertState newState, string? acknowledgedBy = null, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<DiagnosticAlert>> QueryAlertsAsync(AlertQueryOptions queryOptions, CancellationToken cancellationToken = default);

    ValueTask<IReadOnlyList<DashboardDefinition>> GetDashboardsAsync(CancellationToken cancellationToken = default);
    ValueTask<DashboardDefinition?> GetDashboardByIdAsync(string dashboardId, CancellationToken cancellationToken = default);
    ValueTask SaveDashboardAsync(DashboardDefinition dashboard, CancellationToken cancellationToken = default);
    ValueTask<bool> DeleteDashboardAsync(string dashboardId, CancellationToken cancellationToken = default);

    ValueTask PurgeExpiredAsync(RetentionPolicy policy, CancellationToken cancellationToken = default);
    ValueTask<StorageStats> GetStorageStatsAsync(CancellationToken cancellationToken = default);
}
