using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Abstractions;

/// <summary>
/// Optional persistence interface implemented by storage providers to retain runtime-configured
/// alert notification channels (SMTP Email, Custom Webhook/API, Telegram Bot) across restarts.
/// </summary>
public interface INotificationConfigStore
{
    ValueTask<AlertNotificationSettings?> GetNotificationSettingsAsync(CancellationToken cancellationToken = default);
    ValueTask SaveNotificationSettingsAsync(AlertNotificationSettings settings, CancellationToken cancellationToken = default);
}
