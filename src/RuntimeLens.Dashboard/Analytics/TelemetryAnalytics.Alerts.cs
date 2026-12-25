using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Dashboard.Analytics;

// Open alerts.
internal sealed partial class TelemetryAnalytics
{
    private const string OpenAlertsKey = "alerts:open";
    private const int MaxOpenAlerts = 1000;
    private static readonly TimeSpan OpenAlertsLifetime = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Alerts that are not resolved. The rule engine knows its own alerts first; the store adds those from before a restart and
    /// those of other instances that share the database.
    /// </summary>
    public async Task<List<DiagnosticAlert>> GetActiveAlertsAsync(IRuntimeAnalysisEngine engine, AnalyticsScope? scope, CancellationToken cancellationToken)
    {
        if (scope?.IsEmpty == true) return [];

        var stored = await CachedAsync(OpenAlertsKey, OpenAlertsLifetime, async ct =>
        {
            // Acknowledged alerts stay in the history. They are only open as long as the incident is recent.
            var recent = _options.Alerting.AutoResolveAfter > TimeSpan.Zero ? _options.Alerting.AutoResolveAfter : TimeSpan.FromDays(1);
            var firing = await _store.QueryAlertsAsync(new AlertQueryOptions { State = AlertState.Firing, Limit = MaxOpenAlerts }, ct).ConfigureAwait(false);
            var acknowledged = await _store.QueryAlertsAsync(new AlertQueryOptions { State = AlertState.Acknowledged, FromUtc = DateTime.UtcNow - recent, Limit = MaxOpenAlerts }, ct).ConfigureAwait(false);
            return firing.Concat(acknowledged).ToList();
        }, cancellationToken).ConfigureAwait(false);

        var known = new HashSet<string>(engine.GetAlertHistory(new AlertQueryOptions { Limit = MaxOpenAlerts }).Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
        return engine.GetActiveAlerts().Concat(stored.Where(a => !known.Contains(a.Id)))
            .Where(a => scope is null || IsInScope(scope, a))
            .GroupBy(a => string.IsNullOrEmpty(a.TraceId) ? a.Id : $"{a.TraceId}_{a.RuleName}", StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderByDescending(a => a.Severity).ThenByDescending(a => a.TimestampUtc)
            .ToList();
    }

    /// <summary>Reads the open alerts again after one of them was changed.</summary>
    public void InvalidateActiveAlerts() => _cache.TryRemove(OpenAlertsKey, out _);

    /// <summary>Alerts of a whole service carry no environment or instance and belong to every selection of that service.</summary>
    private static bool IsInScope(AnalyticsScope scope, DiagnosticAlert alert)
        => Matches(scope.Service, alert.ServiceName, isOptional: false) &&
           Matches(scope.Environment, alert.Environment, isOptional: true) &&
           Matches(scope.Instance, alert.InstanceId, isOptional: true) &&
           (scope.AllowedServices is null || scope.AllowedServices.Contains(alert.ServiceName ?? string.Empty, StringComparer.OrdinalIgnoreCase));

    private static bool Matches(string selected, string? value, bool isOptional)
        => selected.Length == 0 || (string.IsNullOrEmpty(value) ? isOptional : selected.Equals(value, StringComparison.OrdinalIgnoreCase));
}
