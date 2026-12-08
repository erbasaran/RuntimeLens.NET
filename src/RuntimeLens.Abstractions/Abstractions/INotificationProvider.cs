using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Abstractions;

/// <summary>
/// Extensible alert notification delivery channel (e.g. Webhook, Email, Slack, PagerDuty).
/// Failures must be isolated so notification outages never affect host applications.
/// </summary>
public interface INotificationProvider
{
    string Name { get; }
    ValueTask NotifyAsync(DiagnosticAlert alert, CancellationToken cancellationToken = default);
}
