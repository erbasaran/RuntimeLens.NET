using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Abstractions;

/// <summary>
/// Optional capability interface implemented by high-scale storage providers (such as partitioned SQLite)
/// that maintain pre-aggregated hourly rollups for fast multi-week and 1-year analytical dashboards.
/// </summary>
public interface ITelemetryRollupStore
{
    ValueTask<IReadOnlyList<HourlyTelemetryRollup>> GetHourlyRollupsAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        string? serviceName = null,
        string? environment = null,
        string? instanceId = null,
        CancellationToken cancellationToken = default);
}
