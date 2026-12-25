using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;

namespace RuntimeLens.Analysis;

/// <summary>
/// Built-in multi-channel alert notification dispatcher supporting multiple independent SMTP Email,
/// Custom HTTP Webhook / API (Standard JSON, Slack, Microsoft Teams Workflows Adaptive Card, Discord),
/// and Telegram Bot channels with live persistence, manageable repeat-alert cooldown (anti-spam),
/// per-channel service filtering, test-send verification, secret redaction, and bounded delivery history.
/// </summary>
public sealed class AlertNotificationDispatcher : INotificationProvider, IDisposable
{
    private static readonly string UserAgent = "RuntimeLens/" + typeof(AlertNotificationDispatcher).Assembly.GetName().Version?.ToString(2);
    private const int MaxDeliveryHistory = 100;
    private const int MaxCooldownEntries = 2048;
    private const int TelegramMaxHtmlLength = 4000;

    private readonly RuntimeLensOptions _runtimeOptions;
    private readonly INotificationConfigStore? _configStore;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Func<MailMessage, EmailNotificationSettings, CancellationToken, Task>? _customSmtpSender;
    private readonly string _telegramApiBaseUrl;
    private readonly Func<DateTime> _utcNow;

    private readonly SemaphoreSlim _configGate = new(1, 1);
    private readonly object _cooldownLock = new();
    private readonly Dictionary<string, DateTime> _cooldownLastSentUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<NotificationDeliveryRecord> _history = new();
    private AlertNotificationSettings? _cachedSettings;
    private bool _loadedFromStore;
    private bool _disposed;

    public string Name => "RuntimeLens.Notifications";

    public AlertNotificationDispatcher(
        RuntimeLensOptions runtimeOptions,
        IRuntimeLensStore? store = null,
        HttpClient? httpClient = null,
        Func<MailMessage, EmailNotificationSettings, CancellationToken, Task>? customSmtpSender = null,
        string telegramApiBaseUrl = "https://api.telegram.org",
        Func<DateTime>? utcNowProvider = null)
    {
        _runtimeOptions = runtimeOptions ?? new RuntimeLensOptions();
        _configStore = store as INotificationConfigStore;
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _customSmtpSender = customSmtpSender;
        _telegramApiBaseUrl = (telegramApiBaseUrl ?? "https://api.telegram.org").TrimEnd('/');
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    public async ValueTask<AlertNotificationSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        if (_loadedFromStore && _cachedSettings != null)
        {
            return _cachedSettings.Clone();
        }

        await _configGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loadedFromStore && _cachedSettings != null)
            {
                return _cachedSettings.Clone();
            }

            AlertNotificationSettings? stored = null;
            if (_configStore != null)
            {
                try
                {
                    stored = await _configStore.GetNotificationSettingsAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // Fall back cleanly to configured options
                }
            }

            _cachedSettings = stored != null ? Normalize(stored) : Normalize(_runtimeOptions.Alerting.Notifications);
            _loadedFromStore = true;
            return _cachedSettings.Clone();
        }
        finally
        {
            _configGate.Release();
        }
    }

    public async ValueTask<AlertNotificationSettings> SaveSettingsAsync(
        AlertNotificationSettings incoming,
        bool preserveBlankSecrets = true,
        CancellationToken cancellationToken = default)
    {
        if (incoming is null) throw new ArgumentNullException(nameof(incoming));

        var current = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var merged = MergeSettings(current, incoming, preserveBlankSecrets);
        merged.UpdatedAtUtc = _utcNow();

        ValidateSettings(merged);

        await _configGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_configStore != null)
            {
                await _configStore.SaveNotificationSettingsAsync(merged, cancellationToken).ConfigureAwait(false);
            }

            _cachedSettings = merged.Clone();
            _loadedFromStore = true;
            return _cachedSettings.Clone();
        }
        finally
        {
            _configGate.Release();
        }
    }

    public async ValueTask<AlertNotificationSettings> UpdateGlobalCooldownAsync(
        int defaultCooldownMinutes,
        CancellationToken cancellationToken = default)
    {
        var current = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        current.DefaultCooldownMinutes = ClampCooldownMinutes(defaultCooldownMinutes);
        current.UpdatedAtUtc = _utcNow();

        await _configGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_configStore != null)
            {
                await _configStore.SaveNotificationSettingsAsync(current, cancellationToken).ConfigureAwait(false);
            }

            _cachedSettings = current.Clone();
            _loadedFromStore = true;
            return _cachedSettings.Clone();
        }
        finally
        {
            _configGate.Release();
        }
    }

    public async ValueTask<AlertNotificationChannel> UpsertChannelAsync(
        AlertNotificationChannel incoming,
        bool preserveBlankSecrets = true,
        CancellationToken cancellationToken = default)
    {
        if (incoming is null) throw new ArgumentNullException(nameof(incoming));

        var current = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var existing = !string.IsNullOrWhiteSpace(incoming.Id)
            ? current.Channels.FirstOrDefault(c => string.Equals(c.Id, incoming.Id.Trim(), StringComparison.OrdinalIgnoreCase))
            : null;

        var normalized = NormalizeChannel(incoming, existing, preserveBlankSecrets, _utcNow());
        ValidateChannel(normalized);

        if (existing != null)
        {
            var idx = current.Channels.IndexOf(existing);
            current.Channels[idx] = normalized;
        }
        else
        {
            current.Channels.Add(normalized);
        }

        SyncLegacyFromChannels(current);
        current.UpdatedAtUtc = _utcNow();

        await _configGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_configStore != null)
            {
                await _configStore.SaveNotificationSettingsAsync(current, cancellationToken).ConfigureAwait(false);
            }

            _cachedSettings = current.Clone();
            _loadedFromStore = true;
            return normalized.Clone();
        }
        finally
        {
            _configGate.Release();
        }
    }

    public async ValueTask<bool> DeleteChannelAsync(string channelId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(channelId)) return false;

        var current = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var trimmedId = channelId.Trim();
        var removed = current.Channels.RemoveAll(c => string.Equals(c.Id, trimmedId, StringComparison.OrdinalIgnoreCase)) > 0;
        if (!removed) return false;

        SyncLegacyFromChannels(current);
        current.UpdatedAtUtc = _utcNow();
        RemoveCooldownEntriesForChannel(trimmedId);

        await _configGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_configStore != null)
            {
                await _configStore.SaveNotificationSettingsAsync(current, cancellationToken).ConfigureAwait(false);
            }

            _cachedSettings = current.Clone();
            _loadedFromStore = true;
            return true;
        }
        finally
        {
            _configGate.Release();
        }
    }

    public void ClearCooldownState()
    {
        lock (_cooldownLock)
        {
            _cooldownLastSentUtc.Clear();
        }
    }

    public IReadOnlyList<NotificationDeliveryRecord> GetRecentDeliveries(int limit = 50)
    {
        var take = Math.Max(1, Math.Min(MaxDeliveryHistory, limit));
        return _history.Reverse().Take(take).ToList();
    }

    public async ValueTask NotifyAsync(DiagnosticAlert alert, CancellationToken cancellationToken = default)
    {
        if (_disposed || alert is null) return;

        var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (settings.Channels.Count == 0) return;

        var tasks = new List<Task>(settings.Channels.Count);
        for (var i = 0; i < settings.Channels.Count; i++)
        {
            var channel = settings.Channels[i];
            if (!channel.Enabled) continue;
            if (alert.Severity < channel.MinimumSeverity) continue;
            if (!MatchesServiceFilter(channel, alert.ServiceName)) continue;

            var effectiveCooldownMin = channel.CooldownMinutes.HasValue
                ? ClampCooldownMinutes(channel.CooldownMinutes.Value)
                : ClampCooldownMinutes(settings.DefaultCooldownMinutes);

            var cooldownKey = BuildCooldownKey(channel.Id, alert);
            DateTime? previousStamp = null;
            var hasPreviousStamp = false;
            var now = _utcNow();

            if (effectiveCooldownMin > 0)
            {
                if (!TryReserveCooldownSlot(cooldownKey, TimeSpan.FromMinutes(effectiveCooldownMin), now, out previousStamp, out hasPreviousStamp))
                {
                    continue;
                }
            }

            tasks.Add(DispatchChannelWithRollbackAsync(channel, alert, effectiveCooldownMin > 0 ? cooldownKey : null, previousStamp, hasPreviousStamp, cancellationToken));
        }

        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
    }

    private async Task DispatchChannelWithRollbackAsync(
        AlertNotificationChannel channel,
        DiagnosticAlert alert,
        string? cooldownKey,
        DateTime? previousStamp,
        bool hasPreviousStamp,
        CancellationToken cancellationToken)
    {
        var record = await SendToChannelInternalAsync(alert, channel, isTest: false, cancellationToken).ConfigureAwait(false);

        // If delivery failed, roll back the cooldown reservation so the next alert retries immediately.
        if (!record.Success && !string.IsNullOrEmpty(cooldownKey))
        {
            RestoreCooldownSlot(cooldownKey!, previousStamp, hasPreviousStamp);
        }
    }

    public async Task<NotificationDeliveryRecord> SendTestChannelAsync(
        string? channelId = null,
        AlertNotificationChannel? candidateChannel = null,
        CancellationToken cancellationToken = default)
    {
        var saved = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        AlertNotificationChannel? existing = null;
        if (!string.IsNullOrWhiteSpace(channelId))
        {
            existing = saved.Channels.FirstOrDefault(c => string.Equals(c.Id, channelId!.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        else if (candidateChannel != null && !string.IsNullOrWhiteSpace(candidateChannel.Id))
        {
            existing = saved.Channels.FirstOrDefault(c => string.Equals(c.Id, candidateChannel.Id.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        AlertNotificationChannel target;
        if (candidateChannel != null)
        {
            target = NormalizeChannel(candidateChannel, existing, preserveBlankSecrets: true, _utcNow());
        }
        else if (existing != null)
        {
            target = existing.Clone();
        }
        else
        {
            throw new ArgumentException("Notification channel not found.", nameof(channelId));
        }

        var testAlert = CreateSampleTestAlert();
        return await SendToChannelInternalAsync(testAlert, target, isTest: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task<NotificationDeliveryRecord> SendTestAsync(
        string channel,
        AlertNotificationSettings? candidateSettings = null,
        CancellationToken cancellationToken = default)
    {
        var saved = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var effective = candidateSettings != null
            ? MergeSettings(saved, candidateSettings, preserveBlankSecrets: true)
            : saved;

        var testAlert = CreateSampleTestAlert();

        var normalizedChannel = (channel ?? string.Empty).Trim().ToLowerInvariant();
        return normalizedChannel switch
        {
            "email" or "smtp" => await SendEmailInternalAsync(
                testAlert,
                effective.Email,
                channelId: "legacy-email",
                channelName: "Email",
                isTest: true,
                cancellationToken).ConfigureAwait(false),
            "webhook" or "api" => await SendWebhookInternalAsync(
                testAlert,
                effective.Webhook,
                channelId: "legacy-webhook",
                channelName: "Webhook",
                isTest: true,
                cancellationToken).ConfigureAwait(false),
            "telegram" => await SendTelegramInternalAsync(
                testAlert,
                effective.Telegram,
                channelId: "legacy-telegram",
                channelName: "Telegram",
                isTest: true,
                cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentException($"Unsupported notification channel '{channel}'. Expected: email, webhook, or telegram.", nameof(channel))
        };
    }

    public async Task<string> PreviewEmailHtmlAsync(EmailNotificationSettings? candidateEmail = null, CancellationToken cancellationToken = default)
    {
        var saved = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var fallbackEmail = saved.Channels.FirstOrDefault(c => c.Type == NotificationChannelType.Email && c.Email != null)?.Email ?? saved.Email;
        var effective = candidateEmail ?? fallbackEmail;
        return AlertEmailTemplateBuilder.BuildHtml(CreateSampleTestAlert(), effective, isTest: false);
    }

    public DiagnosticAlert CreateSampleTestAlert() => new()
    {
        Id = "test_" + Guid.NewGuid().ToString("N").Substring(0, 12),
        RuleId = "RL_TEST_NOTIFICATION",
        RuleName = "High P95 Latency Alert",
        Severity = AlertSeverity.Warning,
        State = AlertState.Firing,
        ServiceName = string.IsNullOrWhiteSpace(_runtimeOptions.ServiceName) ? "RuntimeLens" : _runtimeOptions.ServiceName,
        TriggerValue = 1248.5,
        ThresholdValue = 500.0,
        TraceId = "4bf92f3577b34da6a3ce929d0e0e4736",
        TimestampUtc = _utcNow(),
        Message = "P95 latency reached 1,248.5 ms (threshold: 500 ms) on POST /api/orders/checkout. This is a sample alert from RuntimeLens notification verification."
    };

    private Task<NotificationDeliveryRecord> SendToChannelInternalAsync(
        DiagnosticAlert alert,
        AlertNotificationChannel channel,
        bool isTest,
        CancellationToken cancellationToken)
    {
        var displayName = string.IsNullOrWhiteSpace(channel.Name) ? channel.Type.ToString() : channel.Name.Trim();
        return channel.Type switch
        {
            NotificationChannelType.Email => SendEmailInternalAsync(
                alert,
                channel.Email ?? new EmailNotificationSettings(),
                channel.Id,
                displayName,
                isTest,
                cancellationToken),
            NotificationChannelType.Webhook => SendWebhookInternalAsync(
                alert,
                channel.Webhook ?? new WebhookNotificationSettings(),
                channel.Id,
                displayName,
                isTest,
                cancellationToken),
            NotificationChannelType.Telegram => SendTelegramInternalAsync(
                alert,
                channel.Telegram ?? new TelegramNotificationSettings(),
                channel.Id,
                displayName,
                isTest,
                cancellationToken),
            _ => Task.FromResult(new NotificationDeliveryRecord
            {
                ChannelId = channel.Id,
                ChannelName = displayName,
                Channel = channel.Type.ToString(),
                RuleName = alert.RuleName,
                Severity = alert.Severity,
                IsTest = isTest,
                Success = false,
                ErrorMessage = $"Unsupported channel type '{channel.Type}'."
            })
        };
    }

    private async Task<NotificationDeliveryRecord> SendEmailInternalAsync(
        DiagnosticAlert alert,
        EmailNotificationSettings cfg,
        string channelId,
        string channelName,
        bool isTest,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var recipients = ParseAddressList(cfg.Recipients);
        var targetSummary = recipients.Count > 0
            ? (recipients.Count == 1 ? recipients[0] : $"{recipients[0]} (+{recipients.Count - 1})")
            : cfg.Host;

        var record = new NotificationDeliveryRecord
        {
            ChannelId = channelId,
            ChannelName = channelName,
            Channel = "Email",
            Target = targetSummary,
            RuleName = alert.RuleName,
            Severity = alert.Severity,
            IsTest = isTest,
            TimestampUtc = _utcNow()
        };

        try
        {
            if (string.IsNullOrWhiteSpace(cfg.Host))
                throw new InvalidOperationException("SMTP host is required.");
            if (string.IsNullOrWhiteSpace(cfg.FromAddress))
                throw new InvalidOperationException("Sender email address (FromAddress) is required.");
            if (recipients.Count == 0)
                throw new InvalidOperationException("At least one recipient email address is required.");

            var from = string.IsNullOrWhiteSpace(cfg.FromName)
                ? new MailAddress(cfg.FromAddress.Trim())
                : new MailAddress(cfg.FromAddress.Trim(), cfg.FromName.Trim(), Encoding.UTF8);

            using var msg = new MailMessage
            {
                From = from,
                Subject = AlertEmailTemplateBuilder.BuildSubject(alert, cfg, isTest),
                SubjectEncoding = Encoding.UTF8,
                BodyEncoding = Encoding.UTF8,
                IsBodyHtml = true
            };

            foreach (var rcpt in recipients)
            {
                msg.To.Add(new MailAddress(rcpt));
            }

            var plainBody = AlertEmailTemplateBuilder.BuildPlainText(alert, cfg, isTest);
            var htmlBody = AlertEmailTemplateBuilder.BuildHtml(alert, cfg, isTest);

            msg.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(plainBody, Encoding.UTF8, "text/plain"));
            msg.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(htmlBody, Encoding.UTF8, "text/html"));

            if (_customSmtpSender != null)
            {
                await _customSmtpSender(msg, cfg, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var port = ClampPort(cfg.Port);
                using var smtp = new SmtpClient(cfg.Host.Trim(), port)
                {
                    EnableSsl = cfg.UseSsl,
                    DeliveryMethod = SmtpDeliveryMethod.Network,
                    Timeout = 15_000,
                    UseDefaultCredentials = false
                };

                if (!string.IsNullOrWhiteSpace(cfg.Username))
                {
                    smtp.Credentials = new NetworkCredential(cfg.Username.Trim(), cfg.Password ?? string.Empty);
                }

#if NET5_0_OR_GREATER
                await smtp.SendMailAsync(msg, cancellationToken).ConfigureAwait(false);
#else
                await smtp.SendMailAsync(msg).ConfigureAwait(false);
#endif
            }

            record.Success = true;
            record.StatusCode = 250;
        }
        catch (Exception ex)
        {
            record.Success = false;
            var msgText = ex.Message;
            if (ClampPort(cfg.Port) == 465)
            {
                msgText += " (Hint: .NET SmtpClient uses Explicit STARTTLS on port 587/2525, not Implicit SSL on port 465.)";
            }
            record.ErrorMessage = SanitizeError(msgText, cfg.Password);
        }
        finally
        {
            sw.Stop();
            record.DurationMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
            RecordDelivery(record);
        }

        return record;
    }

    private async Task<NotificationDeliveryRecord> SendWebhookInternalAsync(
        DiagnosticAlert alert,
        WebhookNotificationSettings cfg,
        string channelId,
        string channelName,
        bool isTest,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var record = new NotificationDeliveryRecord
        {
            ChannelId = channelId,
            ChannelName = channelName,
            Channel = "Webhook",
            Target = ExtractSafeHost(cfg.Url),
            RuleName = alert.RuleName,
            Severity = alert.Severity,
            IsTest = isTest,
            TimestampUtc = _utcNow()
        };

        try
        {
            if (!TryValidateHttpUrl(cfg.Url, out var uri))
                throw new InvalidOperationException("A valid HTTP or HTTPS webhook endpoint URL is required.");

            var method = ResolveWebhookMethod(cfg.HttpMethod);
            var payload = BuildWebhookPayload(alert, cfg, isTest);

            using var request = new HttpRequestMessage(method, uri)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

            ApplyWebhookAuth(request, cfg);

            if (cfg.CustomHeaders != null)
            {
                foreach (var kv in cfg.CustomHeaders)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                    var key = kv.Key.Trim();
                    if (string.Equals(key, "Host", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    request.Headers.TryAddWithoutValidation(key, kv.Value ?? string.Empty);
                }
            }

            var timeoutSec = ClampTimeout(cfg.TimeoutSeconds);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

            using var response = await _httpClient.SendAsync(request, linkedCts.Token).ConfigureAwait(false);
            record.StatusCode = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                record.Success = true;
            }
            else
            {
                var body = await ReadSnippetAsync(response, linkedCts.Token).ConfigureAwait(false);
                record.Success = false;
                record.ErrorMessage = string.IsNullOrEmpty(body)
                    ? $"Endpoint responded with HTTP {(int)response.StatusCode} ({response.ReasonPhrase})."
                    : $"HTTP {(int)response.StatusCode}: {body}";
            }
        }
        catch (Exception ex)
        {
            record.Success = false;
            record.ErrorMessage = SanitizeError(ex.Message, cfg.AuthToken);
        }
        finally
        {
            sw.Stop();
            record.DurationMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
            RecordDelivery(record);
        }

        return record;
    }

    private async Task<NotificationDeliveryRecord> SendTelegramInternalAsync(
        DiagnosticAlert alert,
        TelegramNotificationSettings cfg,
        string channelId,
        string channelName,
        bool isTest,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var chatIds = ParseAddressList(cfg.ChatId);
        var targetSummary = chatIds.Count > 0
            ? (chatIds.Count == 1 ? MaskChatId(chatIds[0]) : $"{MaskChatId(chatIds[0])} (+{chatIds.Count - 1})")
            : "Telegram";

        var record = new NotificationDeliveryRecord
        {
            ChannelId = channelId,
            ChannelName = channelName,
            Channel = "Telegram",
            Target = targetSummary,
            RuleName = alert.RuleName,
            Severity = alert.Severity,
            IsTest = isTest,
            TimestampUtc = _utcNow()
        };

        try
        {
            if (string.IsNullOrWhiteSpace(cfg.BotToken))
                throw new InvalidOperationException("Telegram Bot Token is required.");
            if (chatIds.Count == 0)
                throw new InvalidOperationException("At least one Telegram Chat ID is required.");

            var messageHtml = BuildTelegramHtml(alert, cfg, isTest);
            var endpoint = $"{_telegramApiBaseUrl}/bot{cfg.BotToken.Trim()}/sendMessage";

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(15));

            var errors = new List<string>();
            int? lastStatus = null;

            foreach (var chatId in chatIds)
            {
                var bodyJson = BuildTelegramRequestJson(chatId, messageHtml, cfg.MessageThreadId, cfg.DisableNotification);
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
                };
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

                using var response = await _httpClient.SendAsync(request, linkedCts.Token).ConfigureAwait(false);
                lastStatus = (int)response.StatusCode;
                if (!response.IsSuccessStatusCode)
                {
                    var errSnippet = await ReadTelegramErrorAsync(response, linkedCts.Token).ConfigureAwait(false);
                    errors.Add($"Chat {MaskChatId(chatId)}: HTTP {(int)response.StatusCode} {errSnippet}".Trim());
                }
            }

            record.StatusCode = lastStatus;
            if (errors.Count == 0)
            {
                record.Success = true;
            }
            else
            {
                record.Success = false;
                record.ErrorMessage = SanitizeError(string.Join(" | ", errors), cfg.BotToken);
            }
        }
        catch (Exception ex)
        {
            record.Success = false;
            record.ErrorMessage = SanitizeError(ex.Message, cfg.BotToken);
        }
        finally
        {
            sw.Stop();
            record.DurationMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
            RecordDelivery(record);
        }

        return record;
    }

    public static string BuildTelegramHtml(DiagnosticAlert alert, TelegramNotificationSettings cfg, bool isTest = false)
    {
        var sevHeader = alert.Severity switch
        {
            AlertSeverity.Critical => "🔴 <b>CRITICAL ALERT</b>",
            AlertSeverity.Warning => "🟠 <b>WARNING ALERT</b>",
            _ => "🔵 <b>INFO ALERT</b>"
        };

        var header = new StringBuilder(512);
        if (isTest)
        {
            header.AppendLine("🧪 <b>[TEST NOTIFICATION]</b>");
        }

        header.AppendLine(sevHeader);
        header.Append("<b>Rule:</b> ").AppendLine(WebUtility.HtmlEncode(alert.RuleName ?? string.Empty));

        if (!string.IsNullOrWhiteSpace(alert.ServiceName))
        {
            header.Append("<b>Service:</b> <code>").Append(WebUtility.HtmlEncode(alert.ServiceName)).AppendLine("</code>");
        }

        header.Append("<b>State:</b> ").AppendLine(WebUtility.HtmlEncode(alert.State.ToString()));

        if (alert.TriggerValue.HasValue || alert.ThresholdValue.HasValue)
        {
            var obs = alert.TriggerValue.HasValue ? alert.TriggerValue.Value.ToString("0.##", CultureInfo.InvariantCulture) : "—";
            var thr = alert.ThresholdValue.HasValue ? alert.ThresholdValue.Value.ToString("0.##", CultureInfo.InvariantCulture) : "—";
            header.Append("<b>Value:</b> <code>").Append(obs).Append("</code> / Threshold <code>").Append(thr).AppendLine("</code>");
        }

        header.Append("<b>Time (UTC):</b> <code>")
              .Append(alert.TimestampUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
              .AppendLine(" UTC</code>");

        if (!string.IsNullOrWhiteSpace(alert.TraceId))
        {
            header.Append("<b>Trace ID:</b> <code>").Append(WebUtility.HtmlEncode(alert.TraceId)).AppendLine("</code>");
        }

        var footer = string.Empty;
        var link = AlertEmailTemplateBuilder.BuildAlertLink(cfg.DashboardBaseUrl, alert, isTest);
        if (!string.IsNullOrEmpty(link))
        {
            footer = "\n\n<a href=\"" + WebUtility.HtmlEncode(link) + "\">Open in RuntimeLens Dashboard</a>";
        }

        // Enforce Telegram Bot API 4096-character limit safely without breaking HTML tags
        var headerText = header.ToString().TrimEnd();
        var rawMsg = alert.Message ?? string.Empty;
        var encodedMsg = WebUtility.HtmlEncode(rawMsg);
        var overhead = headerText.Length + 2 + footer.Length;
        var maxMsgBudget = Math.Max(120, TelegramMaxHtmlLength - overhead);

        if (encodedMsg.Length > maxMsgBudget)
        {
            var cutLen = Math.Max(60, Math.Min(rawMsg.Length, maxMsgBudget - 20));
            var truncatedRaw = rawMsg.Substring(0, cutLen).TrimEnd() + "…";
            encodedMsg = WebUtility.HtmlEncode(truncatedRaw);
            while (encodedMsg.Length > maxMsgBudget && cutLen > 40)
            {
                cutLen -= 32;
                encodedMsg = WebUtility.HtmlEncode(rawMsg.Substring(0, cutLen).TrimEnd() + "…");
            }
        }

        return (headerText + "\n\n" + encodedMsg + footer).TrimEnd();
    }

    public static string BuildWebhookPayload(DiagnosticAlert alert, WebhookNotificationSettings cfg, bool isTest)
    {
        if (!string.IsNullOrWhiteSpace(cfg.CustomPayloadTemplate))
        {
            var severityColor = alert.Severity switch
            {
                AlertSeverity.Critical => "#dc2626",
                AlertSeverity.Warning => "#d97706",
                _ => "#2563eb"
            };
            var severityColorDec = alert.Severity switch
            {
                AlertSeverity.Critical => "14427686",
                AlertSeverity.Warning => "14251782",
                _ => "2450411"
            };

            var tpl = cfg.CustomPayloadTemplate;
            tpl = tpl.Replace("{{alertId}}", JsonEscape(alert.Id));
            tpl = tpl.Replace("{{ruleId}}", JsonEscape(alert.RuleId));
            tpl = tpl.Replace("{{ruleName}}", JsonEscape(alert.RuleName));
            tpl = tpl.Replace("{{severity}}", JsonEscape(alert.Severity.ToString()));
            tpl = tpl.Replace("{{severityColor}}", severityColor);
            tpl = tpl.Replace("{{severityColorInt}}", severityColorDec);
            tpl = tpl.Replace("{{state}}", JsonEscape(alert.State.ToString()));
            tpl = tpl.Replace("{{message}}", JsonEscape(alert.Message));
            tpl = tpl.Replace("{{serviceName}}", JsonEscape(alert.ServiceName));
            tpl = tpl.Replace("{{traceId}}", JsonEscape(alert.TraceId ?? string.Empty));
            tpl = tpl.Replace("{{triggerValue}}", alert.TriggerValue.HasValue ? alert.TriggerValue.Value.ToString(CultureInfo.InvariantCulture) : "null");
            tpl = tpl.Replace("{{thresholdValue}}", alert.ThresholdValue.HasValue ? alert.ThresholdValue.Value.ToString(CultureInfo.InvariantCulture) : "null");
            tpl = tpl.Replace("{{timestampUtc}}", JsonEscape(alert.TimestampUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
            tpl = tpl.Replace("{{isTest}}", isTest ? "true" : "false");
            return tpl;
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("source", "RuntimeLens");
            writer.WriteBoolean("isTest", isTest);
            writer.WriteString("alertId", alert.Id);
            writer.WriteString("ruleId", alert.RuleId);
            writer.WriteString("ruleName", alert.RuleName);
            writer.WriteString("severity", alert.Severity.ToString());
            writer.WriteString("state", alert.State.ToString());
            writer.WriteString("serviceName", alert.ServiceName);
            writer.WriteString("message", alert.Message);
            if (!string.IsNullOrEmpty(alert.TraceId))
                writer.WriteString("traceId", alert.TraceId);
            if (alert.TriggerValue.HasValue)
                writer.WriteNumber("triggerValue", alert.TriggerValue.Value);
            if (alert.ThresholdValue.HasValue)
                writer.WriteNumber("thresholdValue", alert.ThresholdValue.Value);
            writer.WriteString("timestampUtc", alert.TimestampUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildTelegramRequestJson(string chatId, string htmlText, int? threadId, bool disableNotification)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("chat_id", chatId);
            writer.WriteString("text", htmlText);
            writer.WriteString("parse_mode", "HTML");
            // Telegram Bot API 7.0+ official link_preview_options (replaces deprecated disable_web_page_preview)
            writer.WriteStartObject("link_preview_options");
            writer.WriteBoolean("is_disabled", true);
            writer.WriteEndObject();
            if (disableNotification)
                writer.WriteBoolean("disable_notification", true);
            if (threadId.HasValue && threadId.Value > 0)
                writer.WriteNumber("message_thread_id", threadId.Value);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void ApplyWebhookAuth(HttpRequestMessage request, WebhookNotificationSettings cfg)
    {
        var token = cfg.AuthToken ?? string.Empty;
        if (string.IsNullOrEmpty(token)) return;

        var mode = (cfg.AuthType ?? "None").Trim();
        if (string.Equals(mode, "Bearer", StringComparison.OrdinalIgnoreCase))
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        }
        else if (string.Equals(mode, "Basic", StringComparison.OrdinalIgnoreCase))
        {
            var encoded = token.IndexOf(':') >= 0
                ? Convert.ToBase64String(Encoding.UTF8.GetBytes(token))
                : token;
            request.Headers.TryAddWithoutValidation("Authorization", "Basic " + encoded);
        }
        else if (string.Equals(mode, "ApiKeyHeader", StringComparison.OrdinalIgnoreCase))
        {
            var headerName = string.IsNullOrWhiteSpace(cfg.AuthHeaderName) ? "X-API-Key" : cfg.AuthHeaderName.Trim();
            request.Headers.TryAddWithoutValidation(headerName, token);
        }
    }

    private bool TryReserveCooldownSlot(
        string key,
        TimeSpan cooldown,
        DateTime now,
        out DateTime? previousStamp,
        out bool hadPrevious)
    {
        lock (_cooldownLock)
        {
            if (_cooldownLastSentUtc.TryGetValue(key, out var lastSent))
            {
                if (now - lastSent < cooldown)
                {
                    previousStamp = lastSent;
                    hadPrevious = true;
                    return false;
                }

                previousStamp = lastSent;
                hadPrevious = true;
            }
            else
            {
                previousStamp = null;
                hadPrevious = false;
            }

            if (_cooldownLastSentUtc.Count >= MaxCooldownEntries)
            {
                var cutoff = now - TimeSpan.FromDays(1);
                var expiredKeys = new List<string>();
                foreach (var kv in _cooldownLastSentUtc)
                {
                    if (kv.Value < cutoff) expiredKeys.Add(kv.Key);
                }
                for (var i = 0; i < expiredKeys.Count; i++)
                {
                    _cooldownLastSentUtc.Remove(expiredKeys[i]);
                }
            }

            _cooldownLastSentUtc[key] = now;
            return true;
        }
    }

    private void RestoreCooldownSlot(string key, DateTime? previousStamp, bool hadPrevious)
    {
        lock (_cooldownLock)
        {
            if (hadPrevious && previousStamp.HasValue)
            {
                _cooldownLastSentUtc[key] = previousStamp.Value;
            }
            else
            {
                _cooldownLastSentUtc.Remove(key);
            }
        }
    }

    private void RemoveCooldownEntriesForChannel(string channelId)
    {
        var prefix = channelId + "|";
        lock (_cooldownLock)
        {
            var toRemove = new List<string>();
            foreach (var key in _cooldownLastSentUtc.Keys)
            {
                if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    toRemove.Add(key);
                }
            }
            for (var i = 0; i < toRemove.Count; i++)
            {
                _cooldownLastSentUtc.Remove(toRemove[i]);
            }
        }
    }

    private static string BuildCooldownKey(string channelId, DiagnosticAlert alert)
    {
        var ruleKey = !string.IsNullOrWhiteSpace(alert.RuleId) ? alert.RuleId.Trim() : (alert.RuleName ?? string.Empty).Trim();
        var svcKey = (alert.ServiceName ?? string.Empty).Trim();
        // A warning that becomes critical is news and must not wait for the repeat interval of the warning.
        return $"{channelId}|{ruleKey}|{svcKey}|{(alert.Environment ?? string.Empty).Trim()}|{(int)alert.State}|{(int)alert.Severity}";
    }

    private static bool MatchesServiceFilter(AlertNotificationChannel channel, string? serviceName)
    {
        if (channel.ServiceFilter is null || channel.ServiceFilter.Count == 0)
            return true;

        var svc = (serviceName ?? string.Empty).Trim();
        if (svc.Length == 0) return false;

        for (var i = 0; i < channel.ServiceFilter.Count; i++)
        {
            if (string.Equals(channel.ServiceFilter[i], svc, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static AlertNotificationSettings MergeSettings(
        AlertNotificationSettings current,
        AlertNotificationSettings incoming,
        bool preserveBlankSecrets)
    {
        var hasIncomingChannels = incoming.Channels != null && incoming.Channels.Count > 0;
        var now = DateTime.UtcNow;

        var copy = incoming.Clone();
        copy.DefaultCooldownMinutes = ClampCooldownMinutes(copy.DefaultCooldownMinutes);
        copy.Email = NormalizeEmail(copy.Email);
        copy.Webhook = NormalizeWebhook(copy.Webhook);
        copy.Telegram = NormalizeTelegram(copy.Telegram);

        if (preserveBlankSecrets)
        {
            if (string.IsNullOrEmpty(copy.Email.Password))
                copy.Email.Password = current.Email.Password;
            if (string.IsNullOrEmpty(copy.Webhook.AuthToken))
                copy.Webhook.AuthToken = current.Webhook.AuthToken;
            if (string.IsNullOrEmpty(copy.Telegram.BotToken))
                copy.Telegram.BotToken = current.Telegram.BotToken;
        }

        if (hasIncomingChannels)
        {
            var mergedChannels = new List<AlertNotificationChannel>(incoming.Channels!.Count);
            foreach (var ch in incoming.Channels!)
            {
                if (ch is null) continue;
                var existing = current.Channels.FirstOrDefault(e => string.Equals(e.Id, ch.Id, StringComparison.OrdinalIgnoreCase));
                mergedChannels.Add(NormalizeChannel(ch, existing, preserveBlankSecrets, now));
            }
            copy.Channels = mergedChannels;
            SyncLegacyFromChannels(copy);
        }
        else
        {
            // Legacy save path (Email/Webhook/Telegram fields updated directly) -> sync into Channels cleanly
            copy.Channels = BuildChannelsFromLegacy(copy, current.Channels, now);
        }

        return copy;
    }

    private static AlertNotificationSettings Normalize(AlertNotificationSettings? src)
    {
        var copy = (src ?? new AlertNotificationSettings()).Clone();
        copy.DefaultCooldownMinutes = ClampCooldownMinutes(copy.DefaultCooldownMinutes);
        copy.Email = NormalizeEmail(copy.Email);
        copy.Webhook = NormalizeWebhook(copy.Webhook);
        copy.Telegram = NormalizeTelegram(copy.Telegram);

        var now = DateTime.UtcNow;
        if (copy.Channels != null && copy.Channels.Count > 0)
        {
            var normalized = new List<AlertNotificationChannel>(copy.Channels.Count);
            foreach (var ch in copy.Channels)
            {
                if (ch != null)
                {
                    normalized.Add(NormalizeChannel(ch, existing: null, preserveBlankSecrets: false, now));
                }
            }
            copy.Channels = normalized;
            SyncLegacyFromChannels(copy);
        }
        else
        {
            copy.Channels = BuildChannelsFromLegacy(copy, existingChannels: null, now);
        }

        return copy;
    }

    private static List<AlertNotificationChannel> BuildChannelsFromLegacy(
        AlertNotificationSettings copy,
        List<AlertNotificationChannel>? existingChannels,
        DateTime now)
    {
        var list = new List<AlertNotificationChannel>();

        // Preserve any non-legacy channels already present
        if (existingChannels != null)
        {
            foreach (var ch in existingChannels)
            {
                if (!string.Equals(ch.Id, "legacy-email", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(ch.Id, "legacy-webhook", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(ch.Id, "legacy-telegram", StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(ch.Clone());
                }
            }
        }

        if (copy.Email.Enabled || !string.IsNullOrWhiteSpace(copy.Email.Host) || !string.IsNullOrWhiteSpace(copy.Email.Recipients))
        {
            list.Add(new AlertNotificationChannel
            {
                Id = "legacy-email",
                Name = "Primary Email (SMTP)",
                Type = NotificationChannelType.Email,
                Enabled = copy.Email.Enabled,
                MinimumSeverity = copy.Email.MinimumSeverity,
                Email = copy.Email.Clone(),
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
        }

        if (copy.Webhook.Enabled || !string.IsNullOrWhiteSpace(copy.Webhook.Url))
        {
            list.Add(new AlertNotificationChannel
            {
                Id = "legacy-webhook",
                Name = "Primary Webhook",
                Type = NotificationChannelType.Webhook,
                Enabled = copy.Webhook.Enabled,
                MinimumSeverity = copy.Webhook.MinimumSeverity,
                Webhook = copy.Webhook.Clone(),
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
        }

        if (copy.Telegram.Enabled || !string.IsNullOrWhiteSpace(copy.Telegram.BotToken) || !string.IsNullOrWhiteSpace(copy.Telegram.ChatId))
        {
            list.Add(new AlertNotificationChannel
            {
                Id = "legacy-telegram",
                Name = "Primary Telegram Bot",
                Type = NotificationChannelType.Telegram,
                Enabled = copy.Telegram.Enabled,
                MinimumSeverity = copy.Telegram.MinimumSeverity,
                Telegram = copy.Telegram.Clone(),
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
        }

        return list;
    }

    private static void SyncLegacyFromChannels(AlertNotificationSettings settings)
    {
        var firstEmail = settings.Channels.FirstOrDefault(c => c.Type == NotificationChannelType.Email && c.Email != null);
        if (firstEmail?.Email != null)
        {
            settings.Email = firstEmail.Email.Clone();
            settings.Email.Enabled = firstEmail.Enabled;
            settings.Email.MinimumSeverity = firstEmail.MinimumSeverity;
        }
        else
        {
            settings.Email.Enabled = false;
        }

        var firstWebhook = settings.Channels.FirstOrDefault(c => c.Type == NotificationChannelType.Webhook && c.Webhook != null);
        if (firstWebhook?.Webhook != null)
        {
            settings.Webhook = firstWebhook.Webhook.Clone();
            settings.Webhook.Enabled = firstWebhook.Enabled;
            settings.Webhook.MinimumSeverity = firstWebhook.MinimumSeverity;
        }
        else
        {
            settings.Webhook.Enabled = false;
        }

        var firstTelegram = settings.Channels.FirstOrDefault(c => c.Type == NotificationChannelType.Telegram && c.Telegram != null);
        if (firstTelegram?.Telegram != null)
        {
            settings.Telegram = firstTelegram.Telegram.Clone();
            settings.Telegram.Enabled = firstTelegram.Enabled;
            settings.Telegram.MinimumSeverity = firstTelegram.MinimumSeverity;
        }
        else
        {
            settings.Telegram.Enabled = false;
        }
    }

    private static AlertNotificationChannel NormalizeChannel(
        AlertNotificationChannel incoming,
        AlertNotificationChannel? existing,
        bool preserveBlankSecrets,
        DateTime now)
    {
        var ch = incoming.Clone();
        ch.Id = string.IsNullOrWhiteSpace(ch.Id) ? Guid.NewGuid().ToString("N") : ch.Id.Trim();
        ch.Name = string.IsNullOrWhiteSpace(ch.Name) ? DefaultChannelName(ch.Type) : ch.Name.Trim();
        ch.CooldownMinutes = ch.CooldownMinutes.HasValue ? ClampCooldownMinutes(ch.CooldownMinutes.Value) : (int?)null;
        ch.ServiceFilter = (ch.ServiceFilter ?? new List<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();
        ch.CreatedAtUtc = existing?.CreatedAtUtc ?? (ch.CreatedAtUtc == default ? now : ch.CreatedAtUtc);
        ch.UpdatedAtUtc = now;

        switch (ch.Type)
        {
            case NotificationChannelType.Email:
                ch.Email = NormalizeEmail(ch.Email);
                ch.Email.Enabled = ch.Enabled;
                ch.Email.MinimumSeverity = ch.MinimumSeverity;
                if (preserveBlankSecrets && string.IsNullOrEmpty(ch.Email.Password) && existing?.Email != null)
                {
                    ch.Email.Password = existing.Email.Password;
                }
                ch.Webhook = null;
                ch.Telegram = null;
                break;

            case NotificationChannelType.Webhook:
                ch.Webhook = NormalizeWebhook(ch.Webhook);
                ch.Webhook.Enabled = ch.Enabled;
                ch.Webhook.MinimumSeverity = ch.MinimumSeverity;
                if (preserveBlankSecrets && string.IsNullOrEmpty(ch.Webhook.AuthToken) && existing?.Webhook != null)
                {
                    ch.Webhook.AuthToken = existing.Webhook.AuthToken;
                }
                ch.Email = null;
                ch.Telegram = null;
                break;

            case NotificationChannelType.Telegram:
                ch.Telegram = NormalizeTelegram(ch.Telegram);
                ch.Telegram.Enabled = ch.Enabled;
                ch.Telegram.MinimumSeverity = ch.MinimumSeverity;
                if (preserveBlankSecrets && string.IsNullOrEmpty(ch.Telegram.BotToken) && existing?.Telegram != null)
                {
                    ch.Telegram.BotToken = existing.Telegram.BotToken;
                }
                ch.Email = null;
                ch.Webhook = null;
                break;
        }

        return ch;
    }

    private static string DefaultChannelName(NotificationChannelType type) => type switch
    {
        NotificationChannelType.Email => "Email (SMTP)",
        NotificationChannelType.Webhook => "Webhook / API",
        NotificationChannelType.Telegram => "Telegram Bot",
        _ => "Notification Channel"
    };

    private static EmailNotificationSettings NormalizeEmail(EmailNotificationSettings? src)
    {
        var copy = (src ?? new EmailNotificationSettings()).Clone();
        copy.Host = (copy.Host ?? string.Empty).Trim();
        copy.Port = ClampPort(copy.Port);
        copy.Username = (copy.Username ?? string.Empty).Trim();
        copy.FromAddress = (copy.FromAddress ?? string.Empty).Trim();
        copy.FromName = string.IsNullOrWhiteSpace(copy.FromName) ? "RuntimeLens Alerts" : copy.FromName.Trim();
        copy.Recipients = (copy.Recipients ?? string.Empty).Trim();
        copy.SubjectPrefix = string.IsNullOrWhiteSpace(copy.SubjectPrefix) ? "[RuntimeLens]" : copy.SubjectPrefix.Trim();
        copy.DashboardBaseUrl = (copy.DashboardBaseUrl ?? string.Empty).Trim();
        return copy;
    }

    private static WebhookNotificationSettings NormalizeWebhook(WebhookNotificationSettings? src)
    {
        var copy = (src ?? new WebhookNotificationSettings()).Clone();
        copy.Url = (copy.Url ?? string.Empty).Trim();
        copy.HttpMethod = NormalizeWebhookMethod(copy.HttpMethod);
        copy.AuthType = NormalizeAuthType(copy.AuthType);
        copy.AuthHeaderName = string.IsNullOrWhiteSpace(copy.AuthHeaderName) ? "X-API-Key" : copy.AuthHeaderName.Trim();
        copy.TimeoutSeconds = ClampTimeout(copy.TimeoutSeconds);
        return copy;
    }

    private static TelegramNotificationSettings NormalizeTelegram(TelegramNotificationSettings? src)
    {
        var copy = (src ?? new TelegramNotificationSettings()).Clone();
        copy.BotToken = (copy.BotToken ?? string.Empty).Trim();
        copy.ChatId = (copy.ChatId ?? string.Empty).Trim();
        copy.DashboardBaseUrl = (copy.DashboardBaseUrl ?? string.Empty).Trim();
        return copy;
    }

    private static void ValidateSettings(AlertNotificationSettings cfg)
    {
        if (cfg.Channels != null)
        {
            for (var i = 0; i < cfg.Channels.Count; i++)
            {
                ValidateChannel(cfg.Channels[i]);
            }
        }
    }

    private static void ValidateChannel(AlertNotificationChannel ch)
    {
        if (!ch.Enabled) return;

        switch (ch.Type)
        {
            case NotificationChannelType.Email:
            {
                var email = ch.Email ?? new EmailNotificationSettings();
                if (string.IsNullOrWhiteSpace(email.Host))
                    throw new ArgumentException("SMTP host is required when Email channel is enabled.");
                if (string.IsNullOrWhiteSpace(email.FromAddress) || !IsValidEmailAddress(email.FromAddress))
                    throw new ArgumentException("A valid From email address is required when Email channel is enabled.");
                var recipients = ParseAddressList(email.Recipients);
                if (recipients.Count == 0)
                    throw new ArgumentException("At least one recipient email address is required when Email channel is enabled.");
                for (var i = 0; i < recipients.Count; i++)
                {
                    if (!IsValidEmailAddress(recipients[i]))
                        throw new ArgumentException($"Invalid recipient email address: '{recipients[i]}'.");
                }
                break;
            }
            case NotificationChannelType.Webhook:
            {
                var wh = ch.Webhook ?? new WebhookNotificationSettings();
                if (!TryValidateHttpUrl(wh.Url, out _))
                    throw new ArgumentException("A valid HTTP or HTTPS endpoint URL is required when Webhook channel is enabled.");
                break;
            }
            case NotificationChannelType.Telegram:
            {
                var tg = ch.Telegram ?? new TelegramNotificationSettings();
                if (string.IsNullOrWhiteSpace(tg.BotToken))
                    throw new ArgumentException("Telegram Bot Token is required when Telegram channel is enabled.");
                if (ParseAddressList(tg.ChatId).Count == 0)
                    throw new ArgumentException("At least one Telegram Chat ID is required when Telegram channel is enabled.");
                break;
            }
        }
    }

    private static bool IsValidEmailAddress(string address)
    {
        try
        {
            var parsed = new MailAddress(address.Trim());
            return string.Equals(parsed.Address, address.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void RecordDelivery(NotificationDeliveryRecord record)
    {
        _history.Enqueue(record);
        while (_history.Count > MaxDeliveryHistory)
        {
            _history.TryDequeue(out _);
        }
    }

    private static int ClampPort(int port)
        => port <= 0 ? 587 : port > 65535 ? 65535 : port;

    private static int ClampTimeout(int seconds)
        => seconds < 2 ? 2 : seconds > 30 ? 30 : seconds;

    private static int ClampCooldownMinutes(int minutes)
        => minutes < 0 ? 0 : minutes > 10080 ? 10080 : minutes;

    private static string NormalizeWebhookMethod(string? method)
    {
        var m = (method ?? "POST").Trim().ToUpperInvariant();
        return m == "PUT" || m == "PATCH" ? m : "POST";
    }

    private static HttpMethod ResolveWebhookMethod(string? method)
        => NormalizeWebhookMethod(method) switch
        {
            "PUT" => HttpMethod.Put,
            "PATCH" => new HttpMethod("PATCH"),
            _ => HttpMethod.Post
        };

    private static string NormalizeAuthType(string? authType)
    {
        var a = (authType ?? "None").Trim();
        if (string.Equals(a, "Bearer", StringComparison.OrdinalIgnoreCase)) return "Bearer";
        if (string.Equals(a, "Basic", StringComparison.OrdinalIgnoreCase)) return "Basic";
        if (string.Equals(a, "ApiKeyHeader", StringComparison.OrdinalIgnoreCase)) return "ApiKeyHeader";
        return "None";
    }

    private static bool TryValidateHttpUrl(string? url, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url!.Trim(), UriKind.Absolute, out var parsed)) return false;
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        uri = parsed;
        return true;
    }

    private static List<string> ParseAddressList(string? raw)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        var parts = raw!.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var trimmed = parts[i].Trim();
            if (trimmed.Length > 0 && !list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(trimmed);
            }
        }
        return list;
    }

    private static string ExtractSafeHost(string? url)
    {
        if (TryValidateHttpUrl(url, out var uri) && uri != null)
        {
            return uri.IsDefaultPort ? $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}" : $"{uri.Scheme}://{uri.Host}:{uri.Port}{uri.AbsolutePath}";
        }
        return string.IsNullOrWhiteSpace(url) ? "Webhook" : url!.Trim();
    }

    private static string MaskChatId(string chatId)
    {
        if (chatId.Length <= 4) return chatId;
        return chatId.Substring(0, 3) + "…" + chatId.Substring(chatId.Length - 3);
    }

    private static string SanitizeError(string message, string? secretToMask)
    {
        var clean = string.IsNullOrWhiteSpace(message) ? "Notification delivery failed." : message.Trim();
        if (!string.IsNullOrEmpty(secretToMask) && clean.IndexOf(secretToMask!, StringComparison.Ordinal) >= 0)
        {
            clean = clean.Replace(secretToMask!, "***REDACTED***");
        }
        return clean.Length > 320 ? clean.Substring(0, 320) + "..." : clean;
    }

    private static async Task<string> ReadTelegramErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
#if NET5_0_OR_GREATER
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
#else
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
#endif
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String)
                {
                    var desc = descProp.GetString();
                    if (!string.IsNullOrWhiteSpace(desc)) return desc!;
                }
            }
            catch
            {
                // Fall back to trimmed snippet below
            }

            text = text.Trim().Replace('\r', ' ').Replace('\n', ' ');
            return text.Length > 180 ? text.Substring(0, 180) + "..." : text;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task<string> ReadSnippetAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
#if NET5_0_OR_GREATER
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
#else
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
#endif
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            text = text.Trim().Replace('\r', ' ').Replace('\n', ' ');
            return text.Length > 180 ? text.Substring(0, 180) + "..." : text;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string JsonEscape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return JsonEncodedText.Encode(value!).ToString();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _configGate.Dispose();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
