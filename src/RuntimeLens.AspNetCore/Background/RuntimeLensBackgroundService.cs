using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.Collectors;
using RuntimeLens.Metrics;
using RuntimeLens.Options;
using RuntimeLens.Tracing;

namespace RuntimeLens.AspNetCore.Background;

/// <summary>
/// Hosted background service managing collector lifecycle, plugin initialization, periodic .NET runtime metrics sampling,
/// periodic threshold alert evaluation, and storage retention cleanup.
/// </summary>
public sealed class RuntimeLensBackgroundService : BackgroundService
{
    private const int MaxResolvedPerRun = 500;

    /// <summary>Tasks that keep failing are reported again after this time.</summary>
    private static readonly TimeSpan FailureReportInterval = TimeSpan.FromMinutes(10);

    private readonly IRuntimeLens _engine;
    private readonly IRuntimeLensStore _store;
    private readonly IRuntimeAnalysisEngine _analysis;
    private readonly RuntimeMetricsCollector _runtimeCollector;
    private readonly DiagnosticSourceListener _diagnosticListener;
    private readonly RuntimeLensOptions _options;
    private readonly ILogger<RuntimeLensBackgroundService> _logger;
    private readonly AlertEvaluator _alertEvaluator;
    private long _reportedFailures;
    private long _reportedDrops;
    private long _reportedBatches;

    public RuntimeLensBackgroundService(
        IRuntimeLens engine,
        IRuntimeLensStore store,
        IRuntimeAnalysisEngine analysis,
        RuntimeMetricsCollector runtimeCollector,
        DiagnosticSourceListener diagnosticListener,
        IOptions<RuntimeLensOptions> options,
        ILogger<RuntimeLensBackgroundService> logger)
    {
        _engine = engine;
        _store = store;
        _analysis = analysis;
        _runtimeCollector = runtimeCollector;
        _diagnosticListener = diagnosticListener;
        _options = options.Value;
        _logger = logger;
        _alertEvaluator = new AlertEvaluator(engine, store, analysis, runtimeCollector, _options);
    }

    /// <summary>
    /// Subscribes to diagnostics before the server accepts requests, so that the first requests are complete.
    /// </summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.EnableTracing)
        {
            _diagnosticListener.Subscribe();
        }

        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Leave the startup path immediately: slow storage must never delay the host.
        await Task.Yield();

        // Queries issued by RuntimeLens itself must not appear in the telemetry of the application.
        using var suppression = RuntimeLensActivityContext.SuppressInstrumentation();

        _logger.LogInformation("RuntimeLens started for service '{ServiceName}' using {StorageProvider} storage.", _options.ServiceName, _store.ProviderName);

        if (_engine is RuntimeLensEngine coreEngine)
        {
            await coreEngine.InitializePluginsAsync(stoppingToken).ConfigureAwait(false);
        }

        var runtime = new Schedule(AtLeast(_options.Performance.RuntimeCollectionInterval, TimeSpan.FromSeconds(1)), RecordRuntimeSnapshotAsync, _options.EnableRuntimeMetrics);
        var alerts = new Schedule(AtLeast(_options.Alerting.EvaluationInterval, TimeSpan.FromSeconds(2)), _alertEvaluator.RunAsync, _options.EnableAlerting && _options.Alerting.Enabled);
        var expiry = new Schedule(TimeSpan.FromMinutes(1), ResolveStaleAlertsAsync, _options.Alerting.AutoResolveAfter > TimeSpan.Zero);
        var cleanup = new Schedule(AtLeast(_options.Retention.CleanupInterval, TimeSpan.FromMinutes(1)), PurgeAsync, enabled: true);
        var loss = new Schedule(TimeSpan.FromMinutes(1), ReportLossAsync, enabled: true);
        var schedules = new[] { runtime, alerts, expiry, cleanup, loss };

        while (!stoppingToken.IsCancellationRequested)
        {
            foreach (var schedule in schedules)
            {
                try
                {
                    await schedule.RunIfDueAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // While a database is away, some tasks fail every few seconds.
                    var now = DateTime.UtcNow;
                    if (schedule.LastFailureReportUtc is { } last && now - last < FailureReportInterval) continue;
                    schedule.LastFailureReportUtc = now;
                    _logger.LogWarning(ex, "A RuntimeLens background task failed and will be retried.");
                }
            }

            try
            {
                await Task.Delay(schedules.Min(s => s.TimeUntilDue), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static TimeSpan AtLeast(TimeSpan value, TimeSpan minimum) => value < minimum ? minimum : value;

    private ValueTask RecordRuntimeSnapshotAsync(CancellationToken cancellationToken)
    {
        (_engine as RuntimeLensEngine)?.RecordRuntimeSnapshot(_runtimeCollector.Collect());
        return default;
    }

    /// <summary>
    /// Reports telemetry that got lost. Without this message, a wrong password of the telemetry database would only be visible as an
    /// empty dashboard.
    /// </summary>
    private ValueTask ReportLossAsync(CancellationToken cancellationToken)
    {
        if (_engine is not RuntimeLensEngine engine) return default;

        var stats = engine.GetPipelineStats();
        var failed = stats.FailedCount - _reportedFailures;
        var dropped = stats.DroppedCount - _reportedDrops;
        if (failed > 0 || dropped > 0)
        {
            _reportedFailures = stats.FailedCount;
            _reportedDrops = stats.DroppedCount;
            _logger.LogWarning(
                "RuntimeLens lost telemetry: {FailedCount} records could not be stored and {DroppedCount} did not fit into the queue. Latest storage error: {StorageError}",
                failed, dropped, engine.LastStorageError ?? "none");
        }

        if (engine.GetCollectorStatus() is { } collector && collector.DroppedBatches > _reportedBatches)
        {
            _logger.LogWarning(
                "RuntimeLens could not deliver {DroppedBatches} batches to the central collector. Latest error: {CollectorError}",
                collector.DroppedBatches - _reportedBatches, collector.LastError.Length > 0 ? collector.LastError : "none");
            _reportedBatches = collector.DroppedBatches;
        }
        return default;
    }

    /// <summary>
    /// Resolves alerts of finished incidents: single events nobody acknowledged and conditions left open by a restart.
    /// </summary>
    private async ValueTask ResolveStaleAlertsAsync(CancellationToken cancellationToken)
    {
        var analysis = _analysis as RuntimeAnalysisEngine;
        var stale = await _store.QueryAlertsAsync(
            new AlertQueryOptions { State = AlertState.Firing, ToUtc = DateTime.UtcNow - _options.Alerting.AutoResolveAfter, Limit = MaxResolvedPerRun }, cancellationToken).ConfigureAwait(false);

        foreach (var alert in stale)
        {
            // Another process may still observe the condition. It updates the alert once a minute.
            if (analysis?.IsOngoing(alert.Id) == true || DateTime.UtcNow - alert.LastObservedUtc < AtLeast(_options.Alerting.AutoResolveAfter, TimeSpan.FromMinutes(5))) continue;
            await _store.UpdateAlertStateAsync(alert.Id, AlertState.Resolved, cancellationToken: cancellationToken).ConfigureAwait(false);
            analysis?.MarkResolved(alert.Id);
        }
    }

    private async ValueTask PurgeAsync(CancellationToken cancellationToken)
    {
        var policy = _store.ProviderName.Equals("InMemory", StringComparison.OrdinalIgnoreCase)
            ? _options.Retention.ToPolicy(_options.Storage.MaxSnapshotsInMemory)
            : _options.Retention.ToPersistentPolicy();
        await _store.PurgeExpiredAsync(policy, cancellationToken).ConfigureAwait(false);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        _diagnosticListener.Dispose();
    }

    private sealed class Schedule
    {
        private readonly TimeSpan _interval;
        private readonly Func<CancellationToken, ValueTask> _action;
        private readonly bool _enabled;
        private DateTime _nextRunUtc = DateTime.MinValue;

        public Schedule(TimeSpan interval, Func<CancellationToken, ValueTask> action, bool enabled)
        {
            _interval = interval;
            _action = action;
            _enabled = enabled;
        }

        public DateTime? LastFailureReportUtc { get; set; }

        public TimeSpan TimeUntilDue
        {
            get
            {
                if (!_enabled) return TimeSpan.FromMinutes(1);
                var remaining = _nextRunUtc - DateTime.UtcNow;
                return remaining < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : remaining > _interval ? _interval : remaining;
            }
        }

        public async ValueTask RunIfDueAsync(CancellationToken cancellationToken)
        {
            var now = DateTime.UtcNow;
            // A clock that was set back must not pause the schedule.
            if (!_enabled || (now < _nextRunUtc && _nextRunUtc - now <= _interval)) return;
            _nextRunUtc = now + _interval;
            await _action(cancellationToken).ConfigureAwait(false);
            LastFailureReportUtc = null;
        }
    }
}
