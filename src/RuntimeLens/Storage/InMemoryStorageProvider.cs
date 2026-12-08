using System.Collections.Concurrent;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Utils;

namespace RuntimeLens.Storage;

/// <summary>
/// High-performance bounded in-memory ring-buffer store supporting traces, structured logs,
/// custom metrics, runtime snapshots, alert history, and custom dashboard definitions.
/// </summary>
public sealed class InMemoryStorageProvider : IRuntimeLensStore, INotificationConfigStore
{
    private readonly ConcurrentQueue<TraceSnapshot> _snapshots = new();
    private readonly ConcurrentDictionary<string, TraceSnapshot> _index = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<LogRecord> _logs = new();
    private readonly ConcurrentQueue<MetricPoint> _metrics = new();
    private readonly ConcurrentQueue<RuntimeMetricsSnapshot> _runtimeSnapshots = new();
    private readonly ConcurrentQueue<DiagnosticAlert> _alerts = new();
    private readonly ConcurrentDictionary<string, DashboardDefinition> _dashboards = new(StringComparer.OrdinalIgnoreCase);
    private volatile AlertNotificationSettings? _notificationSettings;

    private readonly int _maxTraces;
    private readonly int _maxLogs;
    private readonly int _maxMetrics;
    private readonly int _maxRuntimeSnapshots;
    private readonly int _maxAlerts;

    public string ProviderName => "InMemory";

    public InMemoryStorageProvider(StorageOptions options, RetentionOptions? retention = null)
    {
        _maxTraces = options?.MaxSnapshotsInMemory > 0 ? options.MaxSnapshotsInMemory : 5000;
        _maxLogs = retention?.MaxLogsInMemory > 0 ? retention.MaxLogsInMemory : 20000;
        _maxMetrics = retention?.MaxMetricsInMemory > 0 ? retention.MaxMetricsInMemory : 50000;
        _maxRuntimeSnapshots = retention?.MaxRuntimeSnapshotsInMemory > 0 ? retention.MaxRuntimeSnapshotsInMemory : 2000;
        _maxAlerts = retention?.MaxAlertsInMemory > 0 ? retention.MaxAlertsInMemory : 500;

        foreach (var d in TraceQueryEngine.CreateDefaultDashboards())
        {
            _dashboards[d.Id] = d;
        }
    }

    public ValueTask StoreAsync(TraceSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        EnqueueTrace(snapshot);
        return default;
    }

    public ValueTask StoreTracesBatchAsync(IReadOnlyList<TraceSnapshot> snapshots, CancellationToken cancellationToken = default)
    {
        if (snapshots is null) return default;
        for (var i = 0; i < snapshots.Count; i++)
        {
            EnqueueTrace(snapshots[i]);
        }
        return default;
    }

    private void EnqueueTrace(TraceSnapshot snapshot)
    {
        if (snapshot is null || string.IsNullOrEmpty(snapshot.TraceId))
            return;

        if (NoiseFilter.IsNoisePath(snapshot.OperationName))
            return;

        _snapshots.Enqueue(snapshot);
        var key = !string.IsNullOrEmpty(snapshot.SpanId) ? snapshot.SpanId : snapshot.TraceId;
        _index[key] = snapshot;

        while (_snapshots.Count > _maxTraces && _snapshots.TryDequeue(out var evicted))
        {
            var evictedKey = !string.IsNullOrEmpty(evicted.SpanId) ? evicted.SpanId : evicted.TraceId;
            if (_index.TryGetValue(evictedKey, out var current) && ReferenceEquals(current, evicted))
            {
                _index.TryRemove(evictedKey, out _);
            }
        }
    }

    public ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesAsync(int limit = 100, int offset = 0, CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Max(1, limit);
        var safeOffset = Math.Max(0, offset);
        var list = _snapshots.Reverse().Skip(safeOffset).Take(safeLimit).ToList();
        return new ValueTask<IReadOnlyList<TraceSnapshot>>(list);
    }

    public ValueTask<PagedQueryResult<TraceSnapshot>> QueryTracesAsync(TraceQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        return new ValueTask<PagedQueryResult<TraceSnapshot>>(TraceQueryEngine.QueryTraces(_snapshots, queryOptions));
    }

    public ValueTask<TraceSnapshot?> GetTraceByIdAsync(string traceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(traceId))
            return new ValueTask<TraceSnapshot?>((TraceSnapshot?)null);

        if (_index.TryGetValue(traceId, out var snapshot))
            return new ValueTask<TraceSnapshot?>(snapshot);

        var match = _snapshots.FirstOrDefault(s =>
            s.TraceId.Equals(traceId, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(s.ParentSpanId))
            ?? _snapshots.FirstOrDefault(s => s.TraceId.Equals(traceId, StringComparison.OrdinalIgnoreCase));

        return new ValueTask<TraceSnapshot?>(match);
    }

    public ValueTask<IReadOnlyList<TraceSnapshot>> GetTraceSpansAsync(string traceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(traceId))
            return new ValueTask<IReadOnlyList<TraceSnapshot>>(Array.Empty<TraceSnapshot>());

        var spans = _snapshots
            .Where(s => s.TraceId.Equals(traceId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => s.StartTimestampUtc)
            .ToList();

        return new ValueTask<IReadOnlyList<TraceSnapshot>>(spans);
    }

    public ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesInRangeAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        string? serviceName = null,
        string? environment = null,
        string? instanceId = null,
        int limit = 5000,
        CancellationToken cancellationToken = default)
    {
        IEnumerable<TraceSnapshot> q = _snapshots;
        if (fromUtc.HasValue) q = q.Where(s => s.StartTimestampUtc >= fromUtc.Value);
        if (toUtc.HasValue) q = q.Where(s => s.StartTimestampUtc <= toUtc.Value);
        if (!string.IsNullOrWhiteSpace(serviceName)) q = q.Where(s => s.ServiceName.Equals(serviceName, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(environment)) q = q.Where(s => s.Environment.Equals(environment, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(instanceId)) q = q.Where(s => s.InstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase));

        var result = q.OrderByDescending(s => s.StartTimestampUtc).Take(Math.Max(1, limit)).ToList();
        return new ValueTask<IReadOnlyList<TraceSnapshot>>(result);
    }

    public ValueTask<IReadOnlyList<TraceSnapshot>> SearchTracesAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return GetTracesAsync(100, 0, cancellationToken);

        var q = query.Trim();
        var results = _snapshots
            .Where(s => TraceQueryEngine.MatchesTraceQuery(s, q))
            .Reverse()
            .Take(100)
            .ToList();

        return new ValueTask<IReadOnlyList<TraceSnapshot>>(results);
    }

    public ValueTask StoreLogsBatchAsync(IReadOnlyList<LogRecord> logs, CancellationToken cancellationToken = default)
    {
        if (logs is null) return default;
        for (var i = 0; i < logs.Count; i++)
        {
            var log = logs[i];
            if (log is null) continue;
            _logs.Enqueue(log);
        }
        while (_logs.Count > _maxLogs && _logs.TryDequeue(out _)) { }
        return default;
    }

    public ValueTask<PagedQueryResult<LogRecord>> QueryLogsAsync(LogQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        return new ValueTask<PagedQueryResult<LogRecord>>(TraceQueryEngine.QueryLogs(_logs, queryOptions));
    }

    public ValueTask StoreMetricsBatchAsync(IReadOnlyList<MetricPoint> metrics, CancellationToken cancellationToken = default)
    {
        if (metrics is null) return default;
        for (var i = 0; i < metrics.Count; i++)
        {
            var metric = metrics[i];
            if (metric is null || string.IsNullOrWhiteSpace(metric.Name)) continue;
            _metrics.Enqueue(metric);
        }
        while (_metrics.Count > _maxMetrics && _metrics.TryDequeue(out _)) { }
        return default;
    }

    public ValueTask<IReadOnlyList<MetricPoint>> QueryMetricsAsync(MetricQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        queryOptions ??= new MetricQueryOptions();
        IEnumerable<MetricPoint> q = _metrics;

        if (!string.IsNullOrWhiteSpace(queryOptions.Name))
            q = q.Where(m => m.Name.Equals(queryOptions.Name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (queryOptions.FromUtc.HasValue)
            q = q.Where(m => m.TimestampUtc >= queryOptions.FromUtc.Value);
        if (queryOptions.ToUtc.HasValue)
            q = q.Where(m => m.TimestampUtc <= queryOptions.ToUtc.Value);
        if (!string.IsNullOrWhiteSpace(queryOptions.ServiceName))
            q = q.Where(m => m.ServiceName.Equals(queryOptions.ServiceName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(queryOptions.Environment))
            q = q.Where(m => m.Environment.Equals(queryOptions.Environment.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(queryOptions.InstanceId))
            q = q.Where(m => m.InstanceId.Equals(queryOptions.InstanceId.Trim(), StringComparison.OrdinalIgnoreCase));

        var limit = Math.Max(1, Math.Min(5000, queryOptions.Limit));
        var result = q.OrderByDescending(m => m.TimestampUtc).Take(limit).OrderBy(m => m.TimestampUtc).ToList();
        return new ValueTask<IReadOnlyList<MetricPoint>>(result);
    }

    public ValueTask<IReadOnlyList<string>> GetMetricNamesAsync(CancellationToken cancellationToken = default)
    {
        var names = _metrics
            .Select(m => m.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new ValueTask<IReadOnlyList<string>>(names);
    }

    public ValueTask StoreRuntimeSnapshotsBatchAsync(IReadOnlyList<RuntimeMetricsSnapshot> snapshots, CancellationToken cancellationToken = default)
    {
        if (snapshots is null) return default;
        for (var i = 0; i < snapshots.Count; i++)
        {
            if (snapshots[i] is not null)
            {
                _runtimeSnapshots.Enqueue(snapshots[i]);
            }
        }
        while (_runtimeSnapshots.Count > _maxRuntimeSnapshots && _runtimeSnapshots.TryDequeue(out _)) { }
        return default;
    }

    public ValueTask<IReadOnlyList<RuntimeMetricsSnapshot>> GetRuntimeSnapshotsAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        string? serviceName = null,
        string? environment = null,
        string? instanceId = null,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        IEnumerable<RuntimeMetricsSnapshot> q = _runtimeSnapshots;
        if (fromUtc.HasValue) q = q.Where(r => r.TimestampUtc >= fromUtc.Value);
        if (toUtc.HasValue) q = q.Where(r => r.TimestampUtc <= toUtc.Value);
        if (!string.IsNullOrWhiteSpace(serviceName)) q = q.Where(r => r.ServiceName.Equals(serviceName, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(environment)) q = q.Where(r => r.Environment.Equals(environment, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(instanceId)) q = q.Where(r => r.InstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase));

        var result = q.OrderByDescending(r => r.TimestampUtc).Take(Math.Max(1, Math.Min(2000, limit))).OrderBy(r => r.TimestampUtc).ToList();
        return new ValueTask<IReadOnlyList<RuntimeMetricsSnapshot>>(result);
    }

    public ValueTask StoreAlertAsync(DiagnosticAlert alert, CancellationToken cancellationToken = default)
    {
        if (alert is null) return default;
        _alerts.Enqueue(alert);
        while (_alerts.Count > _maxAlerts && _alerts.TryDequeue(out _)) { }
        return default;
    }

    public ValueTask<bool> UpdateAlertStateAsync(string alertId, AlertState newState, string? acknowledgedBy = null, CancellationToken cancellationToken = default)
    {
        var match = _alerts.FirstOrDefault(a => a.Id.Equals(alertId, StringComparison.OrdinalIgnoreCase));
        if (match is null) return new ValueTask<bool>(false);
        match.State = newState;
        if (newState == AlertState.Acknowledged)
        {
            match.AcknowledgedAtUtc = DateTime.UtcNow;
            match.AcknowledgedBy = acknowledgedBy ?? "dashboard";
        }
        else if (newState == AlertState.Resolved)
        {
            match.ResolvedAtUtc = DateTime.UtcNow;
        }
        return new ValueTask<bool>(true);
    }

    public ValueTask<IReadOnlyList<DiagnosticAlert>> QueryAlertsAsync(AlertQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        queryOptions ??= new AlertQueryOptions();
        IEnumerable<DiagnosticAlert> q = _alerts;
        if (queryOptions.State.HasValue) q = q.Where(a => a.State == queryOptions.State.Value);
        if (queryOptions.Severity.HasValue) q = q.Where(a => a.Severity == queryOptions.Severity.Value);
        if (!string.IsNullOrWhiteSpace(queryOptions.RuleId)) q = q.Where(a => a.RuleId.Equals(queryOptions.RuleId, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(queryOptions.ServiceName)) q = q.Where(a => a.ServiceName.Equals(queryOptions.ServiceName, StringComparison.OrdinalIgnoreCase));
        if (queryOptions.FromUtc.HasValue) q = q.Where(a => a.TimestampUtc >= queryOptions.FromUtc.Value);
        if (queryOptions.ToUtc.HasValue) q = q.Where(a => a.TimestampUtc <= queryOptions.ToUtc.Value);

        var result = q.OrderByDescending(a => a.TimestampUtc).Take(Math.Max(1, queryOptions.Limit)).ToList();
        return new ValueTask<IReadOnlyList<DiagnosticAlert>>(result);
    }

    public ValueTask<IReadOnlyList<DashboardDefinition>> GetDashboardsAsync(CancellationToken cancellationToken = default)
    {
        var list = _dashboards.Values.OrderBy(d => d.SortOrder).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new ValueTask<IReadOnlyList<DashboardDefinition>>(list);
    }

    public ValueTask<DashboardDefinition?> GetDashboardByIdAsync(string dashboardId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dashboardId))
            return new ValueTask<DashboardDefinition?>((DashboardDefinition?)null);

        _dashboards.TryGetValue(dashboardId, out var dash);
        return new ValueTask<DashboardDefinition?>(dash);
    }

    public ValueTask SaveDashboardAsync(DashboardDefinition dashboard, CancellationToken cancellationToken = default)
    {
        if (dashboard is null) return default;
        if (string.IsNullOrWhiteSpace(dashboard.Id)) dashboard.Id = Guid.NewGuid().ToString("N");
        dashboard.UpdatedAtUtc = DateTime.UtcNow;
        if (dashboard.CreatedAtUtc == default) dashboard.CreatedAtUtc = dashboard.UpdatedAtUtc;
        _dashboards[dashboard.Id] = dashboard;
        return default;
    }

    public ValueTask<bool> DeleteDashboardAsync(string dashboardId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dashboardId)) return new ValueTask<bool>(false);
        return new ValueTask<bool>(_dashboards.TryRemove(dashboardId, out _));
    }

    public ValueTask PurgeExpiredAsync(RetentionPolicy policy, CancellationToken cancellationToken = default)
    {
        if (policy is null || !policy.EnforceTimeRetention) return default;
        var now = DateTime.UtcNow;

        var traceCutoff = now - policy.Traces;
        while (_snapshots.TryPeek(out var oldestTrace) && oldestTrace.StartTimestampUtc < traceCutoff)
        {
            if (_snapshots.TryDequeue(out var evicted))
            {
                var k = !string.IsNullOrEmpty(evicted.SpanId) ? evicted.SpanId : evicted.TraceId;
                _index.TryRemove(k, out _);
            }
        }

        var logCutoff = now - policy.Logs;
        while (_logs.TryPeek(out var oldestLog) && oldestLog.TimestampUtc < logCutoff)
        {
            _logs.TryDequeue(out _);
        }

        var metricCutoff = now - policy.Metrics;
        while (_metrics.TryPeek(out var oldestMetric) && oldestMetric.TimestampUtc < metricCutoff)
        {
            _metrics.TryDequeue(out _);
        }

        var rtCutoff = now - policy.RuntimeSnapshots;
        while (_runtimeSnapshots.TryPeek(out var oldestRt) && oldestRt.TimestampUtc < rtCutoff)
        {
            _runtimeSnapshots.TryDequeue(out _);
        }

        var alertCutoff = now - policy.Alerts;
        while (_alerts.TryPeek(out var oldestAlert) && oldestAlert.TimestampUtc < alertCutoff)
        {
            _alerts.TryDequeue(out _);
        }

        return default;
    }

    public ValueTask<StorageStats> GetStorageStatsAsync(CancellationToken cancellationToken = default)
    {
        var estimatedBytes =
            (_snapshots.Count * 1500L) +
            (_logs.Count * 400L) +
            (_metrics.Count * 160L) +
            (_runtimeSnapshots.Count * 320L) +
            (_alerts.Count * 300L);

        return new ValueTask<StorageStats>(new StorageStats
        {
            ProviderName = ProviderName,
            TraceCount = _snapshots.Count,
            LogCount = _logs.Count,
            MetricCount = _metrics.Count,
            RuntimeSnapshotCount = _runtimeSnapshots.Count,
            AlertCount = _alerts.Count,
            DashboardCount = _dashboards.Count,
            EstimatedSizeBytes = estimatedBytes
        });
    }

    public ValueTask<AlertNotificationSettings?> GetNotificationSettingsAsync(CancellationToken cancellationToken = default)
        => new(_notificationSettings?.Clone());

    public ValueTask SaveNotificationSettingsAsync(AlertNotificationSettings settings, CancellationToken cancellationToken = default)
    {
        if (settings != null)
        {
            var copy = settings.Clone();
            copy.UpdatedAtUtc = DateTime.UtcNow;
            _notificationSettings = copy;
        }
        return default;
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        while (_snapshots.TryDequeue(out _)) { }
        _index.Clear();
        while (_logs.TryDequeue(out _)) { }
        while (_metrics.TryDequeue(out _)) { }
        while (_runtimeSnapshots.TryDequeue(out _)) { }
        while (_alerts.TryDequeue(out _)) { }
        return default;
    }
}
