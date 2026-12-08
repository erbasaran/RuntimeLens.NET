namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Supported alert notification delivery transports.
/// </summary>
public enum NotificationChannelType
{
    Email = 0,
    Webhook = 1,
    Telegram = 2
}

/// <summary>
/// Configurable alert notification channels persisted across restarts (SQLite/JSONL)
/// and manageable either in code/configuration or directly from the Dashboard Alerts tab.
/// Supports multiple independent channels of any type plus manageable repeat-alert cooldowns.
/// </summary>
public sealed class AlertNotificationSettings
{
    /// <summary>
    /// Default minimum minutes between repeated notifications for the same alert rule + service
    /// on the same channel. Set to 0 to disable repeat suppression globally. Default is 15 minutes.
    /// </summary>
    public int DefaultCooldownMinutes { get; set; } = 15;

    /// <summary>
    /// Configured notification channels. Multiple Email, Webhook, and Telegram channels can coexist.
    /// </summary>
    public List<AlertNotificationChannel> Channels { get; set; } = new();

    // Legacy single-channel configuration properties retained for backward-compatible appsettings / code setup.
    public EmailNotificationSettings Email { get; set; } = new();
    public WebhookNotificationSettings Webhook { get; set; } = new();
    public TelegramNotificationSettings Telegram { get; set; } = new();
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public AlertNotificationSettings Clone()
    {
        var channels = new List<AlertNotificationChannel>(Channels?.Count ?? 0);
        if (Channels != null)
        {
            for (var i = 0; i < Channels.Count; i++)
            {
                if (Channels[i] != null)
                    channels.Add(Channels[i].Clone());
            }
        }

        return new AlertNotificationSettings
        {
            DefaultCooldownMinutes = DefaultCooldownMinutes,
            Channels = channels,
            Email = (Email ?? new EmailNotificationSettings()).Clone(),
            Webhook = (Webhook ?? new WebhookNotificationSettings()).Clone(),
            Telegram = (Telegram ?? new TelegramNotificationSettings()).Clone(),
            UpdatedAtUtc = UpdatedAtUtc
        };
    }
}

/// <summary>
/// A single named alert notification channel (Email, Webhook / API, or Telegram Bot)
/// with independent severity threshold, optional service allow-list, and repeat cooldown override.
/// </summary>
public sealed class AlertNotificationChannel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public NotificationChannelType Type { get; set; } = NotificationChannelType.Email;
    public bool Enabled { get; set; } = true;
    public AlertSeverity MinimumSeverity { get; set; } = AlertSeverity.Warning;

    /// <summary>
    /// Optional per-channel repeat cooldown override in minutes.
    /// Null inherits <see cref="AlertNotificationSettings.DefaultCooldownMinutes"/>; 0 disables suppression for this channel.
    /// </summary>
    public int? CooldownMinutes { get; set; }

    /// <summary>
    /// Optional list of service names this channel listens to. Empty means all services.
    /// </summary>
    public List<string> ServiceFilter { get; set; } = new();

    public EmailNotificationSettings? Email { get; set; }
    public WebhookNotificationSettings? Webhook { get; set; }
    public TelegramNotificationSettings? Telegram { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public AlertNotificationChannel Clone() => new()
    {
        Id = Id,
        Name = Name,
        Type = Type,
        Enabled = Enabled,
        MinimumSeverity = MinimumSeverity,
        CooldownMinutes = CooldownMinutes,
        ServiceFilter = ServiceFilter != null ? new List<string>(ServiceFilter) : new List<string>(),
        Email = Email?.Clone(),
        Webhook = Webhook?.Clone(),
        Telegram = Telegram?.Clone(),
        CreatedAtUtc = CreatedAtUtc,
        UpdatedAtUtc = UpdatedAtUtc
    };
}

/// <summary>
/// SMTP Email alert notification settings with responsive enterprise HTML template support.
/// </summary>
public sealed class EmailNotificationSettings
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;
    public bool UseSsl { get; set; } = true;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string FromAddress { get; set; } = string.Empty;
    public string FromName { get; set; } = "RuntimeLens Alerts";
    public string Recipients { get; set; } = string.Empty;
    public string SubjectPrefix { get; set; } = "[RuntimeLens]";
    public string DashboardBaseUrl { get; set; } = string.Empty;
    public AlertSeverity MinimumSeverity { get; set; } = AlertSeverity.Warning;

    public EmailNotificationSettings Clone() => new()
    {
        Enabled = Enabled,
        Host = Host,
        Port = Port,
        UseSsl = UseSsl,
        Username = Username,
        Password = Password,
        FromAddress = FromAddress,
        FromName = FromName,
        Recipients = Recipients,
        SubjectPrefix = SubjectPrefix,
        DashboardBaseUrl = DashboardBaseUrl,
        MinimumSeverity = MinimumSeverity
    };
}

/// <summary>
/// Custom HTTP Webhook / API endpoint notification settings supporting custom methods, auth modes, headers, and templates.
/// </summary>
public sealed class WebhookNotificationSettings
{
    public bool Enabled { get; set; }
    public string Url { get; set; } = string.Empty;
    public string HttpMethod { get; set; } = "POST";
    public string AuthType { get; set; } = "None";
    public string AuthHeaderName { get; set; } = "X-API-Key";
    public string AuthToken { get; set; } = string.Empty;
    public Dictionary<string, string> CustomHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string CustomPayloadTemplate { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 10;
    public AlertSeverity MinimumSeverity { get; set; } = AlertSeverity.Warning;

    public WebhookNotificationSettings Clone() => new()
    {
        Enabled = Enabled,
        Url = Url,
        HttpMethod = HttpMethod,
        AuthType = AuthType,
        AuthHeaderName = AuthHeaderName,
        AuthToken = AuthToken,
        CustomHeaders = new Dictionary<string, string>(CustomHeaders, StringComparer.OrdinalIgnoreCase),
        CustomPayloadTemplate = CustomPayloadTemplate,
        TimeoutSeconds = TimeoutSeconds,
        MinimumSeverity = MinimumSeverity
    };
}

/// <summary>
/// Telegram Bot alert notification settings delivering instant formatted alerts to chats, groups, or forum topics.
/// </summary>
public sealed class TelegramNotificationSettings
{
    public bool Enabled { get; set; }
    public string BotToken { get; set; } = string.Empty;
    public string ChatId { get; set; } = string.Empty;
    public int? MessageThreadId { get; set; }
    public bool DisableNotification { get; set; }
    public string DashboardBaseUrl { get; set; } = string.Empty;
    public AlertSeverity MinimumSeverity { get; set; } = AlertSeverity.Warning;

    public TelegramNotificationSettings Clone() => new()
    {
        Enabled = Enabled,
        BotToken = BotToken,
        ChatId = ChatId,
        MessageThreadId = MessageThreadId,
        DisableNotification = DisableNotification,
        DashboardBaseUrl = DashboardBaseUrl,
        MinimumSeverity = MinimumSeverity
    };
}

/// <summary>
/// Recorded outcome of a single alert notification delivery attempt (live or test).
/// </summary>
public sealed class NotificationDeliveryRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string ChannelId { get; set; } = string.Empty;
    public string ChannelName { get; set; } = string.Empty;
    public string Channel { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string RuleName { get; set; } = string.Empty;
    public AlertSeverity Severity { get; set; } = AlertSeverity.Warning;
    public bool IsTest { get; set; }
    public bool Success { get; set; }
    public int? StatusCode { get; set; }
    public double DurationMs { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;
}
