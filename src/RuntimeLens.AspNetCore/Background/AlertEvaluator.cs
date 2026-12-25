using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.Metrics;
using RuntimeLens.Options;
using RuntimeLens.Storage;

namespace RuntimeLens.AspNetCore.Background;

/// <summary>
/// Evaluates the periodic alert rules and stores the resulting alerts. When several processes use the same database, each of them
/// watches its own process, and exactly one of them watches the requests of a service.
/// </summary>
internal sealed class AlertEvaluator
{
    private static readonly TimeSpan EvaluationWindow = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MinimumLeaseDuration = TimeSpan.FromMinutes(1);
    private const int MaxOpenAlerts = 1000;
    private const int MaxUnsavedAlerts = 1000;

    private readonly IRuntimeLens _engine;
    private readonly IRuntimeLensStore _store;
    private readonly IRuntimeAnalysisEngine _analysis;
    private readonly RuntimeMetricsCollector _runtimeCollector;
    private readonly RuntimeLensOptions _options;
    private readonly string _leaseOwner = Guid.NewGuid().ToString("N");
    private readonly TimeSpan _leaseDuration;

    /// <summary>Services watched by this process, with the time until which its lease is valid.</summary>
    private readonly Dictionary<(string Service, string Environment), DateTime> _watched = new();

    /// <summary>Alerts that could not be stored yet, oldest first.</summary>
    private readonly List<DiagnosticAlert> _unsaved = new();

    public AlertEvaluator(IRuntimeLens engine, IRuntimeLensStore store, IRuntimeAnalysisEngine analysis, RuntimeMetricsCollector runtimeCollector, RuntimeLensOptions options)
    {
        _engine = engine;
        _store = store;
        _analysis = analysis;
        _runtimeCollector = runtimeCollector;
        _options = options;

        var threeRuns = TimeSpan.FromTicks(options.Alerting.EvaluationInterval.Ticks * 3);
        _leaseDuration = threeRuns > MinimumLeaseDuration ? threeRuns : MinimumLeaseDuration;
    }

    public async ValueTask RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_analysis is RuntimeAnalysisEngine analysis && _store is ISpanRollupStore rollupStore)
            {
                await EvaluateAsync(analysis, rollupStore, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var now = DateTime.UtcNow;
                var recentTraces = await _store.GetTracesInRangeAsync(now - EvaluationWindow, now, limit: 2000, cancellationToken: cancellationToken).ConfigureAwait(false);
                foreach (var alert in _analysis.EvaluatePeriodicMetrics(_options.EnableRuntimeMetrics ? _runtimeCollector.Collect() : null, recentTraces, _engine.Metrics.GetLatestSnapshots()))
                {
                    Enqueue(alert);
                }
            }
        }
        finally
        {
            await SaveAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask EvaluateAsync(RuntimeAnalysisEngine analysis, ISpanRollupStore rollupStore, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var isCollector = _engine is RuntimeLensEngine { ReceivesRemoteTelemetry: true };
        var own = _options.EnableRuntimeMetrics ? _runtimeCollector.Collect() : null;

        IReadOnlyList<SpanRollup> rollups = Array.Empty<SpanRollup>();
        var remote = new List<RuntimeMetricsSnapshot>();
        Exception? error = null;
        try
        {
            var query = new SpanRollupQuery { FromUtc = now - EvaluationWindow, ToUtc = now };
            if (!isCollector)
            {
                query.ServiceName = _options.ServiceName;
                query.Environment = _options.Environment;
            }
            rollups = await rollupStore.QuerySpanRollupsAsync(query, cancellationToken).ConfigureAwait(false);
            if (isCollector) remote = await GetRemoteSnapshotsAsync(now, cancellationToken).ConfigureAwait(false);

            var services = rollups.Select(static r => (r.ServiceName, r.Environment))
                .Concat(remote.Select(static r => (r.ServiceName, r.Environment)))
                .Append((_options.ServiceName, _options.Environment))
                .Distinct()
                .ToList();
            foreach (var service in services) await UpdateLeaseAsync(analysis, service, now, cancellationToken).ConfigureAwait(false);

            rollups = rollups.Where(r => IsWatched(r.ServiceName, r.Environment)).ToList();
            remote.RemoveAll(r => !IsWatched(r.ServiceName, r.Environment));

            await SynchronizeAsync(analysis, isCollector, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The rules of this process do not need the database. Its problems may even be the reason why it is slow.
            error = ex;
            rollups = Array.Empty<SpanRollup>();
            remote.Clear();
        }

        if (own != null) remote.Add(own);
        var evaluation = analysis.EvaluatePeriodicMetrics(remote, rollups, _engine.Metrics.GetLatestSnapshots(), closeSilent: error is null);
        foreach (var alert in evaluation.Updated) Enqueue(alert);
        foreach (var alert in evaluation.Created) Enqueue(alert);

        if (error != null) throw new InvalidOperationException($"Alert rules could not be evaluated completely: {error.Message}", error);
    }

    private bool IsWatched(string service, string environment) => _watched.ContainsKey((service, environment));

    private async ValueTask UpdateLeaseAsync(RuntimeAnalysisEngine analysis, (string Service, string Environment) service, DateTime now, CancellationToken cancellationToken)
    {
        if (_store is not ILeaseStore leases)
        {
            _watched[service] = DateTime.MaxValue;
            return;
        }

        // Extended when half of the time has passed, so most evaluations need no additional command.
        if (_watched.TryGetValue(service, out var expiresUtc) && expiresUtc - now > TimeSpan.FromTicks(_leaseDuration.Ticks / 2)) return;

        if (await leases.TryAcquireLeaseAsync($"alerts:{service.Environment}:{service.Service}", _leaseOwner, _leaseDuration, cancellationToken).ConfigureAwait(false))
        {
            _watched[service] = now + _leaseDuration;
        }
        else if (_watched.Remove(service))
        {
            analysis.Release(service.Service, service.Environment, _options.InstanceId);
        }
    }

    private async ValueTask SynchronizeAsync(RuntimeAnalysisEngine analysis, bool isCollector, CancellationToken cancellationToken)
    {
        var firing = await _store.QueryAlertsAsync(new AlertQueryOptions { State = AlertState.Firing, Limit = MaxOpenAlerts }, cancellationToken).ConfigureAwait(false);
        var acknowledged = await _store.QueryAlertsAsync(new AlertQueryOptions { State = AlertState.Acknowledged, Limit = MaxOpenAlerts }, cancellationToken).ConfigureAwait(false);

        analysis.SynchronizeOpenAlerts(
            firing.Concat(acknowledged).ToList(),
            isComplete: firing.Count < MaxOpenAlerts && acknowledged.Count < MaxOpenAlerts,
            isUnsaved: alert => _unsaved.Any(a => a.Id == alert.Id),
            isResponsible: alert => alert.InstanceId.Length == 0 || (isCollector && alert.InstanceId != _options.InstanceId)
                ? IsWatched(alert.ServiceName, alert.Environment)
                : alert.InstanceId == _options.InstanceId && alert.ServiceName == _options.ServiceName);
    }

    /// <summary>Returns the latest sample of every other instance that reports to this collector.</summary>
    private async ValueTask<List<RuntimeMetricsSnapshot>> GetRemoteSnapshotsAsync(DateTime now, CancellationToken cancellationToken)
    {
        var recent = await _store.GetRuntimeSnapshotsAsync(now - EvaluationWindow, now, limit: 2000, cancellationToken: cancellationToken).ConfigureAwait(false);
        return recent
            .Where(r => r.ServiceName != _options.ServiceName || r.InstanceId != _options.InstanceId)
            .GroupBy(r => (r.ServiceName, r.Environment, r.InstanceId))
            .Select(g => g.OrderByDescending(r => r.TimestampUtc).First())
            .ToList();
    }

    private void Enqueue(DiagnosticAlert alert)
    {
        _unsaved.RemoveAll(a => a.Id == alert.Id);
        _unsaved.Add(alert);
        if (_unsaved.Count > MaxUnsavedAlerts) _unsaved.RemoveAt(0);
    }

    /// <summary>Stores new alerts. Those that fail are kept for the next run, so that no incident and no recovery gets lost.</summary>
    private async ValueTask SaveAsync(CancellationToken cancellationToken)
    {
        while (_unsaved.Count > 0)
        {
            var alert = _unsaved[0];
            if (alert.ResolvesAlertId.Length > 0)
            {
                await _store.UpdateAlertStateAsync(alert.ResolvesAlertId, AlertState.Resolved, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            await _store.StoreAlertAsync(alert, cancellationToken).ConfigureAwait(false);
            _unsaved.RemoveAt(0);
        }
    }
}
