using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.Dashboard.Analytics;
using RuntimeLens.Dashboard.Security;

namespace RuntimeLens.Dashboard.Middleware;

// Alert history and notification channel endpoints.
public sealed partial class RuntimeLensDashboardMiddleware
{
    private Task<List<DiagnosticAlert>> GetActiveAlertsAsync(AnalyticsScope? scope, CancellationToken cancellationToken)
        => _analytics.GetActiveAlertsAsync(_analysis, scope, cancellationToken);

    private async Task HandleAlertsApiAsync(HttpContext context)
    {
        if (await ResolveScopeAsync(context).ConfigureAwait(false) is not { } scope) return;
        var active = await GetActiveAlertsAsync(scope, context.RequestAborted).ConfigureAwait(false);
        if (!QueryFlag(context, "includeHistory"))
        {
            await WriteJsonAsync(context, active.Select(MapAlertDto)).ConfigureAwait(false);
            return;
        }

        var q = context.Request.Query;
        IReadOnlyList<DiagnosticAlert> history = scope.IsEmpty ? [] : await _store.QueryAlertsAsync(new AlertQueryOptions
        {
            FromUtc = scope.FromUtc,
            ToUtc = scope.ToUtc,
            ServiceName = scope.Service,
            Environment = scope.Environment,
            InstanceId = scope.Instance,
            AllowedServices = scope.AllowedServices,
            Severity = Enum.TryParse<AlertSeverity>(q["severity"].ToString(), true, out var severity) ? severity : null,
            State = Enum.TryParse<AlertState>(q["state"].ToString(), true, out var state) ? state : null,
            RuleId = q["ruleId"].ToString().Trim(),
            Limit = QueryInt(context, "limit", 200, 1, 1000)
        }, context.RequestAborted).ConfigureAwait(false);

        await WriteJsonAsync(context, new
        {
            active = active.Select(MapAlertDto),
            history = history.Select(MapAlertDto),
            rules = _analysis.GetRuleDefinitions()
        }).ConfigureAwait(false);
    }

    private async Task HandleAcknowledgeAlertApiAsync(HttpContext context, string alertId)
    {
        var allowed = DashboardAuthService.GetAllowedServices(context.User);
        if (allowed != null)
        {
            var match = _analysis.GetActiveAlerts().FirstOrDefault(a => string.Equals(a.Id, alertId, StringComparison.OrdinalIgnoreCase))
                ?? (await _store.QueryAlertsAsync(new AlertQueryOptions { Limit = 1000 }, context.RequestAborted).ConfigureAwait(false)).FirstOrDefault(a => string.Equals(a.Id, alertId, StringComparison.OrdinalIgnoreCase));
            if (match != null && !allowed.Contains(match.ServiceName ?? string.Empty))
            {
                await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Access to this service's alert is not permitted for your account.").ConfigureAwait(false);
                return;
            }
        }

        // Alerts raised before a restart exist only in the store, very recent ones possibly only in the engine.
        var actor = context.User?.Identity?.Name ?? "dashboard";
        var isActive = _analysis.AcknowledgeAlert(alertId, actor);
        var isStored = await _store.UpdateAlertStateAsync(alertId, AlertState.Acknowledged, actor, context.RequestAborted).ConfigureAwait(false);
        if (!isActive && !isStored)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { acknowledged = false }).ConfigureAwait(false);
            return;
        }

        _analytics.InvalidateActiveAlerts();
        await _authService.RecordAuditAsync(context, "AlertAcknowledged", alertId, "Acknowledged alert").ConfigureAwait(false);
        await WriteJsonAsync(context, new { acknowledged = true, alertId }).ConfigureAwait(false);
    }

    private async Task HandleClearAlertsApiAsync(HttpContext context)
    {
        var allowed = DashboardAuthService.GetAllowedServices(context.User);
        var scope = allowed is null ? null : new AnalyticsScope(null, null, string.Empty, string.Empty, string.Empty, allowed);
        var alerts = await GetActiveAlertsAsync(scope, context.RequestAborted).ConfigureAwait(false);
        foreach (var alert in alerts)
        {
            await _store.UpdateAlertStateAsync(alert.Id, AlertState.Resolved, null, context.RequestAborted).ConfigureAwait(false);
        }

        if (allowed is null) _analysis.ClearAlerts();
        else (_analysis as RuntimeAnalysisEngine)?.ClearAlerts(alerts.Select(a => a.Id).ToList());
        _analytics.InvalidateActiveAlerts();
        await _authService.RecordAuditAsync(context, "AlertsCleared", "alerts", "Cleared active alerts").ConfigureAwait(false);
        await WriteJsonAsync(context, new { cleared = true }).ConfigureAwait(false);
    }

    private sealed class NotificationTestRequest
    {
        public string Channel { get; set; } = string.Empty;
        public string? ChannelId { get; set; }
        public AlertNotificationChannel? ChannelConfig { get; set; }
        public AlertNotificationSettings? Settings { get; set; }
    }

    private sealed class NotificationCooldownRequest
    {
        public int DefaultCooldownMinutes { get; set; }
    }

    private async Task HandleGetNotificationSettingsApiAsync(HttpContext context)
    {
        var settings = await _notificationDispatcher.GetSettingsAsync(context.RequestAborted).ConfigureAwait(false);
        ApplyDefensiveHeaders(context);
        await WriteJsonAsync(context, BuildNotificationBundlePayload(settings)).ConfigureAwait(false);
    }

    private async Task HandleSaveNotificationSettingsApiAsync(HttpContext context)
    {
        AlertNotificationSettings? incoming;
        try
        {
            incoming = await ReadJsonAsync<AlertNotificationSettings>(context).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid notification configuration JSON payload.").ConfigureAwait(false);
            return;
        }

        if (incoming is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Notification configuration payload is required.").ConfigureAwait(false);
            return;
        }

        try
        {
            var saved = await _notificationDispatcher.SaveSettingsAsync(incoming, preserveBlankSecrets: true, context.RequestAborted).ConfigureAwait(false);
            var enabledNames = saved.Channels.Where(c => c.Enabled).Select(c => $"{c.Name} ({c.Type})").ToList();

            await _authService.RecordAuditAsync(
                context,
                "NotificationConfigUpdated",
                "alerts/notifications",
                enabledNames.Count > 0 ? $"Enabled: {string.Join(", ", enabledNames)}" : "All notification channels disabled").ConfigureAwait(false);

            await WriteJsonAsync(context, BuildNotificationBundlePayload(saved)).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ex.Message).ConfigureAwait(false);
        }
    }

    private async Task HandleUpdateNotificationGlobalSettingsApiAsync(HttpContext context)
    {
        NotificationCooldownRequest? req;
        try
        {
            req = await ReadJsonAsync<NotificationCooldownRequest>(context).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid cooldown settings JSON payload.").ConfigureAwait(false);
            return;
        }

        if (req is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Cooldown settings payload is required.").ConfigureAwait(false);
            return;
        }

        var saved = await _notificationDispatcher.UpdateGlobalCooldownAsync(req.DefaultCooldownMinutes, context.RequestAborted).ConfigureAwait(false);
        await _authService.RecordAuditAsync(
            context,
            "NotificationConfigUpdated",
            "alerts/notifications/settings",
            $"DefaultCooldownMinutes={saved.DefaultCooldownMinutes}").ConfigureAwait(false);

        await WriteJsonAsync(context, BuildNotificationBundlePayload(saved)).ConfigureAwait(false);
    }

    private async Task HandleUpsertNotificationChannelApiAsync(HttpContext context, string? routeChannelId)
    {
        AlertNotificationChannel? incoming;
        try
        {
            incoming = await ReadJsonAsync<AlertNotificationChannel>(context).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid notification channel JSON payload.").ConfigureAwait(false);
            return;
        }

        if (incoming is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Notification channel payload is required.").ConfigureAwait(false);
            return;
        }

        var isUpdate = !string.IsNullOrWhiteSpace(routeChannelId);
        if (isUpdate)
        {
            incoming.Id = routeChannelId!.Trim();
        }
        else if (string.IsNullOrWhiteSpace(incoming.Id))
        {
            incoming.Id = "ch_" + Guid.NewGuid().ToString("N").Substring(0, 12);
        }

        try
        {
            var savedChannel = await _notificationDispatcher.UpsertChannelAsync(incoming, preserveBlankSecrets: true, context.RequestAborted).ConfigureAwait(false);
            var settings = await _notificationDispatcher.GetSettingsAsync(context.RequestAborted).ConfigureAwait(false);

            await _authService.RecordAuditAsync(
                context,
                isUpdate ? "NotificationChannelUpdated" : "NotificationChannelCreated",
                savedChannel.Name,
                $"Type={savedChannel.Type}, Enabled={savedChannel.Enabled}, MinSeverity={savedChannel.MinimumSeverity}, Cooldown={(savedChannel.CooldownMinutes.HasValue ? savedChannel.CooldownMinutes.Value + "m" : "default")}").ConfigureAwait(false);

            if (!isUpdate)
            {
                context.Response.StatusCode = StatusCodes.Status201Created;
            }

            await WriteJsonAsync(context, new
            {
                channel = MapSanitizedNotificationChannel(savedChannel),
                defaultCooldownMinutes = settings.DefaultCooldownMinutes,
                channels = settings.Channels.Select(MapSanitizedNotificationChannel).ToList(),
                settings = MapSanitizedNotificationSettings(settings),
                recentDeliveries = _notificationDispatcher.GetRecentDeliveries(30)
            }).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ex.Message).ConfigureAwait(false);
        }
    }

    private async Task HandleDeleteNotificationChannelApiAsync(HttpContext context, string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Channel ID is required.").ConfigureAwait(false);
            return;
        }

        var existing = (await _notificationDispatcher.GetSettingsAsync(context.RequestAborted).ConfigureAwait(false))
            .Channels.FirstOrDefault(c => string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase));

        var deleted = await _notificationDispatcher.DeleteChannelAsync(channelId, context.RequestAborted).ConfigureAwait(false);
        if (!deleted)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { deleted = false, error = "Notification channel not found." }).ConfigureAwait(false);
            return;
        }

        await _authService.RecordAuditAsync(
            context,
            "NotificationChannelDeleted",
            existing?.Name ?? channelId,
            existing != null ? $"Deleted {existing.Type} channel" : "Deleted notification channel").ConfigureAwait(false);

        var settings = await _notificationDispatcher.GetSettingsAsync(context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, new
        {
            deleted = true,
            id = channelId,
            defaultCooldownMinutes = settings.DefaultCooldownMinutes,
            channels = settings.Channels.Select(MapSanitizedNotificationChannel).ToList(),
            settings = MapSanitizedNotificationSettings(settings),
            recentDeliveries = _notificationDispatcher.GetRecentDeliveries(30)
        }).ConfigureAwait(false);
    }

    private async Task HandleTestNotificationApiAsync(HttpContext context)
    {
        NotificationTestRequest? req;
        try
        {
            req = await ReadJsonAsync<NotificationTestRequest>(context).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid test notification request payload.").ConfigureAwait(false);
            return;
        }

        if (req is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Test notification request payload is required.").ConfigureAwait(false);
            return;
        }

        try
        {
            NotificationDeliveryRecord result;
            if (!string.IsNullOrWhiteSpace(req.ChannelId) || req.ChannelConfig != null)
            {
                result = await _notificationDispatcher.SendTestChannelAsync(req.ChannelId, req.ChannelConfig, context.RequestAborted).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(req.Channel))
            {
                result = await _notificationDispatcher.SendTestAsync(req.Channel, req.Settings, context.RequestAborted).ConfigureAwait(false);
            }
            else
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Specify either channelId, channelConfig, or channel ('email', 'webhook', 'telegram').").ConfigureAwait(false);
                return;
            }

            await _authService.RecordAuditAsync(
                context,
                "NotificationTestSent",
                string.IsNullOrWhiteSpace(result.ChannelName) ? result.Channel : $"{result.ChannelName} ({result.Channel})",
                result.Success ? $"Delivered in {result.DurationMs} ms" : result.ErrorMessage,
                success: result.Success).ConfigureAwait(false);

            await WriteJsonAsync(context, new
            {
                result,
                recentDeliveries = _notificationDispatcher.GetRecentDeliveries(30)
            }).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ex.Message).ConfigureAwait(false);
        }
    }

    private object BuildNotificationBundlePayload(AlertNotificationSettings settings) => new
    {
        defaultCooldownMinutes = settings.DefaultCooldownMinutes,
        updatedAtUtc = settings.UpdatedAtUtc,
        channels = settings.Channels.Select(MapSanitizedNotificationChannel).ToList(),
        settings = MapSanitizedNotificationSettings(settings),
        recentDeliveries = _notificationDispatcher.GetRecentDeliveries(30)
    };

    private static object MapSanitizedNotificationChannel(AlertNotificationChannel ch)
    {
        string targetSummary = ch.Type switch
        {
            NotificationChannelType.Email => ch.Email != null
                ? (!string.IsNullOrWhiteSpace(ch.Email.Recipients) ? ch.Email.Recipients : ch.Email.Host)
                : string.Empty,
            NotificationChannelType.Webhook => ch.Webhook?.Url ?? string.Empty,
            NotificationChannelType.Telegram => ch.Telegram?.ChatId ?? string.Empty,
            _ => string.Empty
        };

        return new
        {
            id = ch.Id,
            name = ch.Name,
            type = ch.Type.ToString(),
            enabled = ch.Enabled,
            minimumSeverity = ch.MinimumSeverity.ToString(),
            cooldownMinutes = ch.CooldownMinutes,
            serviceFilter = ch.ServiceFilter ?? new List<string>(),
            targetSummary,
            createdAtUtc = ch.CreatedAtUtc,
            updatedAtUtc = ch.UpdatedAtUtc,
            email = ch.Email is null ? null : new
            {
                enabled = ch.Enabled,
                host = ch.Email.Host,
                port = ch.Email.Port,
                useSsl = ch.Email.UseSsl,
                username = ch.Email.Username,
                password = string.Empty,
                hasPassword = !string.IsNullOrEmpty(ch.Email.Password),
                fromAddress = ch.Email.FromAddress,
                fromName = ch.Email.FromName,
                recipients = ch.Email.Recipients,
                subjectPrefix = ch.Email.SubjectPrefix,
                dashboardBaseUrl = ch.Email.DashboardBaseUrl,
                minimumSeverity = ch.MinimumSeverity.ToString()
            },
            webhook = ch.Webhook is null ? null : new
            {
                enabled = ch.Enabled,
                url = ch.Webhook.Url,
                httpMethod = ch.Webhook.HttpMethod,
                authType = ch.Webhook.AuthType,
                authHeaderName = ch.Webhook.AuthHeaderName,
                authToken = string.Empty,
                hasAuthToken = !string.IsNullOrEmpty(ch.Webhook.AuthToken),
                customHeaders = ch.Webhook.CustomHeaders,
                customPayloadTemplate = ch.Webhook.CustomPayloadTemplate,
                timeoutSeconds = ch.Webhook.TimeoutSeconds,
                minimumSeverity = ch.MinimumSeverity.ToString()
            },
            telegram = ch.Telegram is null ? null : new
            {
                enabled = ch.Enabled,
                botToken = string.Empty,
                hasBotToken = !string.IsNullOrEmpty(ch.Telegram.BotToken),
                chatId = ch.Telegram.ChatId,
                messageThreadId = ch.Telegram.MessageThreadId,
                disableNotification = ch.Telegram.DisableNotification,
                dashboardBaseUrl = ch.Telegram.DashboardBaseUrl,
                minimumSeverity = ch.MinimumSeverity.ToString()
            }
        };
    }

    private async Task HandlePreviewEmailTemplateApiAsync(HttpContext context)
    {
        EmailNotificationSettings? candidate = null;
        if (context.Request.ContentLength is > 0)
        {
            try
            {
                candidate = await ReadJsonAsync<EmailNotificationSettings>(context).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                candidate = null;
            }
        }

        var saved = await _notificationDispatcher.GetSettingsAsync(context.RequestAborted).ConfigureAwait(false);
        var effective = candidate ?? saved.Email;
        var sample = _notificationDispatcher.CreateSampleTestAlert();
        var subject = AlertEmailTemplateBuilder.BuildSubject(sample, effective, isTest: false);
        var html = AlertEmailTemplateBuilder.BuildHtml(sample, effective, isTest: false);

        await WriteJsonAsync(context, new { subject, html }).ConfigureAwait(false);
    }

    private static object MapSanitizedNotificationSettings(AlertNotificationSettings settings) => new
    {
        updatedAtUtc = settings.UpdatedAtUtc,
        email = new
        {
            enabled = settings.Email.Enabled,
            host = settings.Email.Host,
            port = settings.Email.Port,
            useSsl = settings.Email.UseSsl,
            username = settings.Email.Username,
            password = string.Empty,
            hasPassword = !string.IsNullOrEmpty(settings.Email.Password),
            fromAddress = settings.Email.FromAddress,
            fromName = settings.Email.FromName,
            recipients = settings.Email.Recipients,
            subjectPrefix = settings.Email.SubjectPrefix,
            dashboardBaseUrl = settings.Email.DashboardBaseUrl,
            minimumSeverity = settings.Email.MinimumSeverity.ToString()
        },
        webhook = new
        {
            enabled = settings.Webhook.Enabled,
            url = settings.Webhook.Url,
            httpMethod = settings.Webhook.HttpMethod,
            authType = settings.Webhook.AuthType,
            authHeaderName = settings.Webhook.AuthHeaderName,
            authToken = string.Empty,
            hasAuthToken = !string.IsNullOrEmpty(settings.Webhook.AuthToken),
            customHeaders = settings.Webhook.CustomHeaders,
            customPayloadTemplate = settings.Webhook.CustomPayloadTemplate,
            timeoutSeconds = settings.Webhook.TimeoutSeconds,
            minimumSeverity = settings.Webhook.MinimumSeverity.ToString()
        },
        telegram = new
        {
            enabled = settings.Telegram.Enabled,
            botToken = string.Empty,
            hasBotToken = !string.IsNullOrEmpty(settings.Telegram.BotToken),
            chatId = settings.Telegram.ChatId,
            messageThreadId = settings.Telegram.MessageThreadId,
            disableNotification = settings.Telegram.DisableNotification,
            dashboardBaseUrl = settings.Telegram.DashboardBaseUrl,
            minimumSeverity = settings.Telegram.MinimumSeverity.ToString()
        }
    };

    private static object MapAlertDto(DiagnosticAlert a) => new
    {
        id = a.Id,
        ruleId = a.RuleId,
        ruleName = a.RuleName,
        message = a.Message,
        severity = a.Severity.ToString(),
        state = a.State.ToString(),
        traceId = a.TraceId,
        operationName = a.OperationName,
        serviceName = a.ServiceName,
        environment = a.Environment,
        instanceId = a.InstanceId,
        triggerValue = a.TriggerValue,
        thresholdValue = a.ThresholdValue,
        timestampUtc = a.TimestampUtc,
        acknowledgedAtUtc = a.AcknowledgedAtUtc,
        acknowledgedBy = a.AcknowledgedBy,
        resolvedAtUtc = a.ResolvedAtUtc
    };
}
