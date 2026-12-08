using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Collectors;
using RuntimeLens.Metrics;
using RuntimeLens.Options;

namespace RuntimeLens.AspNetCore.Background;

/// <summary>
/// Hosted background service managing DiagnosticSource listener lifecycle, plugin initialization,
/// periodic .NET runtime metrics sampling, periodic threshold alert evaluation, and storage retention cleanup.
/// </summary>
public sealed class RuntimeLensBackgroundService : BackgroundService
{
    private readonly IRuntimeLens _engine;
    private readonly IRuntimeLensStore _store;
    private readonly IRuntimeAnalysisEngine _analysis;
    private readonly RuntimeMetricsCollector _runtimeCollector;
    private readonly DiagnosticSourceListener _diagnosticListener;
    private readonly RuntimeLensOptions _options;
    private readonly ILogger<RuntimeLensBackgroundService> _logger;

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
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("RuntimeLens background diagnostics engine initialized for service '{ServiceName}'.", _options.ServiceName);

        // 1. Subscribe DiagnosticSource listener safely (disposed on shutdown)
        if (_options.EnableTracing && (_options.EnableHttpTracking || _options.EnableSqlTracking || _options.EnableRedisTracking))
        {
            _diagnosticListener.Subscribe();
        }

        // 2. Initialize registered IPlugin instances
        if (_engine is RuntimeLensEngine coreEngine)
        {
            await coreEngine.InitializePluginsAsync(stoppingToken).ConfigureAwait(false);
        }

        var runtimeInterval = _options.Performance.RuntimeCollectionInterval >= TimeSpan.FromSeconds(1)
            ? _options.Performance.RuntimeCollectionInterval
            : TimeSpan.FromSeconds(10);

        var alertInterval = _options.Alerting.EvaluationInterval >= TimeSpan.FromSeconds(2)
            ? _options.Alerting.EvaluationInterval
            : TimeSpan.FromSeconds(15);

        var cleanupInterval = _options.Retention.CleanupInterval >= TimeSpan.FromMinutes(1)
            ? _options.Retention.CleanupInterval
            : TimeSpan.FromMinutes(15);

        var tickInterval = TimeSpan.FromSeconds(Math.Min(runtimeInterval.TotalSeconds, alertInterval.TotalSeconds));
        var lastRuntimeUtc = DateTime.MinValue;
        var lastAlertUtc = DateTime.MinValue;
        var lastCleanupUtc = DateTime.MinValue;
        var isPersistentStore = !_store.ProviderName.Equals("InMemory", StringComparison.OrdinalIgnoreCase);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;

                // Collect & store live .NET runtime metrics snapshot
                if (_options.EnableRuntimeMetrics && (now - lastRuntimeUtc) >= runtimeInterval)
                {
                    lastRuntimeUtc = now;
                    var snapshot = _runtimeCollector.Collect();

                    if (_engine is RuntimeLensEngine engineImpl)
                    {
                        engineImpl.RecordRuntimeSnapshot(snapshot);
                    }
                }

                // Evaluate periodic metric/runtime alert rules
                if (_options.EnableAlerting && _options.Alerting.Enabled && (now - lastAlertUtc) >= alertInterval)
                {
                    lastAlertUtc = now;
                    var windowStart = now - TimeSpan.FromMinutes(1);
                    var recentTraces = await _store.GetTracesInRangeAsync(windowStart, now, limit: 1000, cancellationToken: stoppingToken).ConfigureAwait(false);
                    var recentMetrics = _engine.Metrics.GetLatestSnapshots();
                    var latestRuntime = _options.EnableRuntimeMetrics ? _runtimeCollector.Collect() : null;

                    var alerts = _analysis.EvaluatePeriodicMetrics(latestRuntime, recentTraces, recentMetrics);
                    foreach (var alert in alerts)
                    {
                        await _store.StoreAlertAsync(alert, stoppingToken).ConfigureAwait(false);
                    }
                }

                // Run startup and periodic retention cleanup
                if ((now - lastCleanupUtc) >= cleanupInterval)
                {
                    lastCleanupUtc = now;
                    var policy = isPersistentStore
                        ? _options.Retention.ToPersistentPolicy()
                        : _options.Retention.ToPolicy(_options.Storage.MaxSnapshotsInMemory);
                    await _store.PurgeExpiredAsync(policy, stoppingToken).ConfigureAwait(false);
                }

                await Task.Delay(tickInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred in RuntimeLens background service loop.");
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _diagnosticListener.Dispose();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }
}
