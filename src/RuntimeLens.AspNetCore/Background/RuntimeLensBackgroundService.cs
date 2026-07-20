using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RuntimeLens.Abstractions;

namespace RuntimeLens.AspNetCore.Background;

/// <summary>
/// Hosted background service managing periodic health checks and background profiling tasks.
/// </summary>
public sealed class RuntimeLensBackgroundService : BackgroundService
{
    private readonly IRuntimeLens _engine;
    private readonly ILogger<RuntimeLensBackgroundService> _logger;

    public RuntimeLensBackgroundService(IRuntimeLens engine, ILogger<RuntimeLensBackgroundService> logger)
    {
        _engine = engine;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("RuntimeLens background diagnostics engine initialized.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Record background heartbeat metric
                _engine.RecordMetric("system.heartbeat", 1.0, "count");
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred in RuntimeLens background service loop.");
            }
        }
    }
}
