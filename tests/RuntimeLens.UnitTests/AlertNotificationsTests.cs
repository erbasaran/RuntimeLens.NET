using System.Net;
using System.Net.Http;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.Options;
using RuntimeLens.Storage;
using RuntimeLens.Storage.SQLite;
using Xunit;

namespace RuntimeLens.UnitTests;

public class AlertNotificationsTests
{
    private sealed class CapturingHttpHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, string Body)> Requests { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers)
            {
                headers[h.Key] = string.Join(", ", h.Value);
            }
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            Requests.Add((request.Method, request.RequestUri!, headers, body));
            return Responder(request);
        }
    }

    [Fact]
    public void AlertEmailTemplateBuilder_ShouldEncodeUntrustedInputAndRejectUnsafeLinks()
    {
        var alert = new DiagnosticAlert
        {
            RuleName = "SQL Injection <script>alert(1)</script>",
            Severity = AlertSeverity.Critical,
            State = AlertState.Firing,
            ServiceName = "Orders<Api>",
            TriggerValue = 98.4,
            ThresholdValue = 50.0,
            TraceId = "trace-123",
            Message = "Failure on <b>checkout</b> endpoint",
            TimestampUtc = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc)
        };

        var unsafeCfg = new EmailNotificationSettings
        {
            SubjectPrefix = "[Prod]",
            DashboardBaseUrl = "javascript:alert(1)"
        };

        var htmlUnsafe = AlertEmailTemplateBuilder.BuildHtml(alert, unsafeCfg, isTest: true);
        htmlUnsafe.Should().NotContain("<script>");
        htmlUnsafe.Should().Contain("&lt;script&gt;alert(1)&lt;/script&gt;");
        htmlUnsafe.Should().NotContain("javascript:alert(1)");
        htmlUnsafe.Should().Contain("CRITICAL");
        htmlUnsafe.Should().Contain("TEST DELIVERY");

        var safeCfg = new EmailNotificationSettings
        {
            SubjectPrefix = "[Prod]",
            DashboardBaseUrl = "https://obs.internal.company/runtimelens"
        };
        var htmlSafe = AlertEmailTemplateBuilder.BuildHtml(alert, safeCfg, isTest: false);
        htmlSafe.Should().Contain("https://obs.internal.company/runtimelens");

        var subject = AlertEmailTemplateBuilder.BuildSubject(alert, safeCfg, isTest: false);
        subject.Should().Contain("[Prod]").And.Contain("[CRITICAL]").And.Contain("Orders<Api>");

        var plain = AlertEmailTemplateBuilder.BuildPlainText(alert, safeCfg, isTest: false);
        plain.Should().Contain("RUNTIMELENS ALERT NOTIFICATION");
        plain.Should().Contain("trace-123");
        plain.Should().Contain("https://obs.internal.company/runtimelens?view=traces&trace=trace-123");
        htmlSafe.Should().Contain("https://obs.internal.company/runtimelens?view=traces&amp;trace=trace-123");

        alert.TraceId = string.Empty;
        AlertEmailTemplateBuilder.BuildPlainText(alert, safeCfg).Should().Contain("runtimelens?view=alerts");
    }

    [Fact]
    public void AlertEmailSubject_ShouldBeAValidMailHeaderForAnyRuleName()
    {
        var alert = new DiagnosticAlert { RuleName = "Queue\r\nBcc: attacker@example.com", ServiceName = "Orders\nApi", Severity = AlertSeverity.Warning };

        var subject = AlertEmailTemplateBuilder.BuildSubject(alert, new EmailNotificationSettings());

        subject.Should().NotContainAny("\r", "\n");
        using var mail = new MailMessage { Subject = subject };
        mail.Subject.Should().Contain("Queue");
    }

    [Fact]
    public async Task AlertNotificationDispatcher_ShouldFanOutEmailWebhookTelegramAndEnforceSeverity()
    {
        var ct = TestContext.Current.CancellationToken;
        var sentEmails = new List<(string Subject, List<string> To, int AlternateViewsCount)>();
        var handler = new CapturingHttpHandler();
        using var httpClient = new HttpClient(handler);

        var store = new InMemoryStorageProvider(new StorageOptions(), new RetentionOptions());
        using var dispatcher = new AlertNotificationDispatcher(
            new RuntimeLensOptions { ServiceName = "BillingApi" },
            store,
            httpClient,
            customSmtpSender: (msg, _, _) =>
            {
                sentEmails.Add((msg.Subject, msg.To.Select(a => a.Address).ToList(), msg.AlternateViews.Count));
                return Task.CompletedTask;
            },
            telegramApiBaseUrl: "https://telegram.test.local");

        await dispatcher.SaveSettingsAsync(new AlertNotificationSettings
        {
            Email = new EmailNotificationSettings
            {
                Enabled = true,
                Host = "smtp.company.local",
                Port = 587,
                UseSsl = true,
                FromAddress = "alerts@company.local",
                FromName = "RuntimeLens",
                Recipients = "sre@company.local; oncall@company.local",
                MinimumSeverity = AlertSeverity.Warning
            },
            Webhook = new WebhookNotificationSettings
            {
                Enabled = true,
                Url = "https://hooks.company.local/alerts",
                HttpMethod = "PUT",
                AuthType = "Bearer",
                AuthToken = "super-secret-bearer",
                CustomHeaders = new Dictionary<string, string> { ["X-Env"] = "prod" },
                CustomPayloadTemplate = "{\"title\":\"{{ruleName}}\",\"sev\":\"{{severity}}\",\"msg\":\"{{message}}\"}",
                MinimumSeverity = AlertSeverity.Critical
            },
            Telegram = new TelegramNotificationSettings
            {
                Enabled = true,
                BotToken = "999999:TEST_BOT_TOKEN",
                ChatId = "-100111222333, -100444555666",
                MessageThreadId = 7,
                DisableNotification = true,
                DashboardBaseUrl = "https://obs.company.local/runtimelens",
                MinimumSeverity = AlertSeverity.Warning
            }
        }, preserveBlankSecrets: true, ct);

        // 1. Warning alert -> triggers Email + Telegram (2 chats), skips Critical-only Webhook
        var warningAlert = new DiagnosticAlert
        {
            RuleName = "Slow SQL Query",
            Severity = AlertSeverity.Warning,
            State = AlertState.Firing,
            ServiceName = "BillingApi",
            Message = "SELECT took 820ms",
            TriggerValue = 820,
            ThresholdValue = 300,
            TraceId = "abc123"
        };

        await dispatcher.NotifyAsync(warningAlert, ct);

        sentEmails.Should().HaveCount(1);
        sentEmails[0].To.Should().BeEquivalentTo(new[] { "sre@company.local", "oncall@company.local" });
        sentEmails[0].AlternateViewsCount.Should().Be(2); // text/plain + text/html

        handler.Requests.Should().HaveCount(2); // 2 Telegram chat IDs, 0 Webhook
        handler.Requests.Should().AllSatisfy(r =>
        {
            r.Uri.ToString().Should().Be("https://telegram.test.local/bot999999:TEST_BOT_TOKEN/sendMessage");
            using var doc = JsonDocument.Parse(r.Body);
            doc.RootElement.GetProperty("parse_mode").GetString().Should().Be("HTML");
            doc.RootElement.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean().Should().BeTrue();
            doc.RootElement.GetProperty("message_thread_id").GetInt32().Should().Be(7);
            doc.RootElement.GetProperty("disable_notification").GetBoolean().Should().BeTrue();
            doc.RootElement.GetProperty("text").GetString().Should().Contain("Slow SQL Query");
        });

        // 2. Critical alert -> ALSO triggers Webhook with PUT + Bearer + Custom Header + Template
        handler.Requests.Clear();
        var criticalAlert = new DiagnosticAlert
        {
            RuleName = "High \"Error\" Rate",
            Severity = AlertSeverity.Critical,
            State = AlertState.Firing,
            ServiceName = "BillingApi",
            Message = "Error rate hit 25%",
            TriggerValue = 25,
            ThresholdValue = 10
        };

        await dispatcher.NotifyAsync(criticalAlert, ct);

        var webhookReq = handler.Requests.Single(r => r.Uri.Host == "hooks.company.local");
        webhookReq.Method.Should().Be(HttpMethod.Put);
        webhookReq.Headers["Authorization"].Should().Be("Bearer super-secret-bearer");
        webhookReq.Headers["X-Env"].Should().Be("prod");
        using var whDoc = JsonDocument.Parse(webhookReq.Body);
        whDoc.RootElement.GetProperty("title").GetString().Should().Be("High \"Error\" Rate");
        whDoc.RootElement.GetProperty("sev").GetString().Should().Be("Critical");

        var deliveries = dispatcher.GetRecentDeliveries(20);
        deliveries.Should().HaveCountGreaterThanOrEqualTo(5);
        deliveries.Should().AllSatisfy(d => d.Success.Should().BeTrue());
    }

    [Fact]
    public async Task AlertNotificationDispatcher_ShouldPreserveSecretsPersistAcrossSqliteRestartAndRedactErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "rl_notif_sqlite_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "rl.db");

        try
        {
            var handler = new CapturingHttpHandler
            {
                Responder = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("Telegram error for token 777:SUPER_SECRET_TG_TOKEN", Encoding.UTF8, "text/plain")
                }
            };
            using var httpClient = new HttpClient(handler);

            using (var sqlite = new SqliteStorageProvider(new SqliteStorageOptions { FilePath = dbPath }))
            using (var dispatcher = new AlertNotificationDispatcher(new RuntimeLensOptions(), sqlite, httpClient, telegramApiBaseUrl: "https://tg.test.local"))
            {
                await dispatcher.SaveSettingsAsync(new AlertNotificationSettings
                {
                    Email = new EmailNotificationSettings
                    {
                        Enabled = true,
                        Host = "smtp.local",
                        Port = 587,
                        FromAddress = "a@b.com",
                        Recipients = "c@d.com",
                        Password = "SMTP_SECRET_PASSWORD"
                    },
                    Webhook = new WebhookNotificationSettings
                    {
                        Enabled = true,
                        Url = "https://api.local/hook",
                        AuthType = "ApiKeyHeader",
                        AuthHeaderName = "X-Key",
                        AuthToken = "WEBHOOK_SECRET_KEY"
                    },
                    Telegram = new TelegramNotificationSettings
                    {
                        Enabled = true,
                        BotToken = "777:SUPER_SECRET_TG_TOKEN",
                        ChatId = "-100999888"
                    }
                }, preserveBlankSecrets: true, ct);

                // Updating with blank secret fields MUST preserve existing stored secrets
                var updated = await dispatcher.SaveSettingsAsync(new AlertNotificationSettings
                {
                    Email = new EmailNotificationSettings
                    {
                        Enabled = true,
                        Host = "smtp2.local",
                        Port = 465,
                        FromAddress = "a@b.com",
                        Recipients = "c@d.com",
                        Password = ""
                    },
                    Webhook = new WebhookNotificationSettings
                    {
                        Enabled = true,
                        Url = "https://api.local/hook",
                        AuthType = "ApiKeyHeader",
                        AuthHeaderName = "X-Key",
                        AuthToken = ""
                    },
                    Telegram = new TelegramNotificationSettings
                    {
                        Enabled = true,
                        BotToken = "",
                        ChatId = "-100999888"
                    }
                }, preserveBlankSecrets: true, ct);

                updated.Email.Password.Should().Be("SMTP_SECRET_PASSWORD");
                updated.Webhook.AuthToken.Should().Be("WEBHOOK_SECRET_KEY");
                updated.Telegram.BotToken.Should().Be("777:SUPER_SECRET_TG_TOKEN");

                // Test Telegram failure redacts BotToken from delivery error message
                var failedResult = await dispatcher.SendTestAsync("telegram", null, ct);
                failedResult.Success.Should().BeFalse();
                failedResult.StatusCode.Should().Be(500);
                failedResult.ErrorMessage.Should().NotContain("777:SUPER_SECRET_TG_TOKEN");
                failedResult.ErrorMessage.Should().Contain("***REDACTED***");

                // ClearAsync MUST preserve notification settings
                await sqlite.ClearAsync(ct);
            }

            // Reopen SQLite and verify notification config persisted
            using (var reopened = new SqliteStorageProvider(new SqliteStorageOptions { FilePath = dbPath }))
            {
                var persisted = await reopened.GetNotificationSettingsAsync(ct);
                persisted.Should().NotBeNull();
                persisted!.Email.Host.Should().Be("smtp2.local");
                persisted.Email.Password.Should().Be("SMTP_SECRET_PASSWORD");
                persisted.Telegram.BotToken.Should().Be("777:SUPER_SECRET_TG_TOKEN");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task JsonLinesStorageProvider_ShouldPersistNotificationSettingsAcrossRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "rl_notif_jsonl_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var filePath = Path.Combine(tempDir, "telemetry.jsonl");

        try
        {
            var opts = new StorageOptions { FilePath = filePath };
            using (var jsonl = new JsonLinesStorageProvider(opts, new RetentionOptions()))
            {
                await jsonl.SaveNotificationSettingsAsync(new AlertNotificationSettings
                {
                    Telegram = new TelegramNotificationSettings
                    {
                        Enabled = true,
                        BotToken = "123:ABC",
                        ChatId = "-10012345"
                    }
                }, ct);
                await jsonl.ClearAsync(ct);
            }

            using (var reopened = new JsonLinesStorageProvider(opts, new RetentionOptions()))
            {
                var loaded = await reopened.GetNotificationSettingsAsync(ct);
                loaded.Should().NotBeNull();
                loaded!.Telegram.Enabled.Should().BeTrue();
                loaded.Telegram.ChatId.Should().Be("-10012345");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AlertNotificationDispatcher_ShouldSupportMultipleChannelsRepeatCooldownServiceFilterAndTelegramTruncation()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        var sentEmails = new List<(string Recipients, string Subject)>();
        var handler = new CapturingHttpHandler();
        using var httpClient = new HttpClient(handler);

        var store = new InMemoryStorageProvider(new StorageOptions(), new RetentionOptions());
        using var dispatcher = new AlertNotificationDispatcher(
            new RuntimeLensOptions { ServiceName = "OrdersApi" },
            store,
            httpClient,
            customSmtpSender: (msg, cfg, _) =>
            {
                sentEmails.Add((cfg.Recipients, msg.Subject));
                return Task.CompletedTask;
            },
            telegramApiBaseUrl: "https://telegram.test.local",
            utcNowProvider: () => now);

        await dispatcher.UpdateGlobalCooldownAsync(15, ct);

        // Add 2 distinct Email channels (Orders-only 10m cooldown + Global inheriting 15m) + 1 Webhook with 0m cooldown
        await dispatcher.UpsertChannelAsync(new AlertNotificationChannel
        {
            Id = "email-orders",
            Name = "Orders Team Email",
            Type = NotificationChannelType.Email,
            Enabled = true,
            MinimumSeverity = AlertSeverity.Warning,
            CooldownMinutes = 10,
            ServiceFilter = new List<string> { "OrdersApi" },
            Email = new EmailNotificationSettings
            {
                Host = "smtp.local",
                Port = 587,
                FromAddress = "alerts@company.local",
                Recipients = "orders@company.local"
            }
        }, true, ct);

        await dispatcher.UpsertChannelAsync(new AlertNotificationChannel
        {
            Id = "email-global",
            Name = "SRE Global Email",
            Type = NotificationChannelType.Email,
            Enabled = true,
            MinimumSeverity = AlertSeverity.Warning,
            CooldownMinutes = null, // inherits 15m global default
            Email = new EmailNotificationSettings
            {
                Host = "smtp.local",
                Port = 587,
                FromAddress = "alerts@company.local",
                Recipients = "sre@company.local"
            }
        }, true, ct);

        await dispatcher.UpsertChannelAsync(new AlertNotificationChannel
        {
            Id = "wh-always",
            Name = "Instant Webhook",
            Type = NotificationChannelType.Webhook,
            Enabled = true,
            MinimumSeverity = AlertSeverity.Warning,
            CooldownMinutes = 0, // always send
            Webhook = new WebhookNotificationSettings
            {
                Url = "https://hooks.local/instant"
            }
        }, true, ct);

        var ordersAlert = new DiagnosticAlert
        {
            RuleId = "RL_HIGH_LATENCY",
            RuleName = "High Latency",
            Severity = AlertSeverity.Warning,
            State = AlertState.Firing,
            ServiceName = "OrdersApi",
            Message = "Latency spiked to 900ms"
        };

        // T+0m: All 3 channels deliver
        await dispatcher.NotifyAsync(ordersAlert, ct);
        sentEmails.Should().HaveCount(2);
        handler.Requests.Should().HaveCount(1);

        // T+5m: Same alert repeated -> both Email channels suppressed, 0m Webhook still sends!
        now = now.AddMinutes(5);
        await dispatcher.NotifyAsync(ordersAlert, ct);
        sentEmails.Should().HaveCount(2);
        handler.Requests.Should().HaveCount(2);

        // T+11m: 10m cooldown on Orders Email expired (sends!), 15m on Global still suppressed
        now = now.AddMinutes(6);
        await dispatcher.NotifyAsync(ordersAlert, ct);
        sentEmails.Should().HaveCount(3);
        sentEmails.Last().Recipients.Should().Be("orders@company.local");
        handler.Requests.Should().HaveCount(3);

        // T+16m: 15m cooldown on Global Email expired (sends!)
        now = now.AddMinutes(5);
        await dispatcher.NotifyAsync(ordersAlert, ct);
        sentEmails.Should().HaveCount(4);
        sentEmails.Last().Recipients.Should().Be("sre@company.local");

        // BillingApi alert: Orders-only email MUST NOT fire, Global email DOES fire
        var billingAlert = new DiagnosticAlert
        {
            RuleId = "RL_HIGH_LATENCY",
            RuleName = "High Latency",
            Severity = AlertSeverity.Warning,
            State = AlertState.Firing,
            ServiceName = "BillingApi",
            Message = "Billing latency spike"
        };
        await dispatcher.NotifyAsync(billingAlert, ct);
        sentEmails.Should().HaveCount(5);
        sentEmails.Last().Recipients.Should().Be("sre@company.local");

        // Resolved state transition is NOT suppressed by active Firing cooldown
        var resolvedAlert = new DiagnosticAlert
        {
            RuleId = "RL_HIGH_LATENCY",
            RuleName = "High Latency",
            Severity = AlertSeverity.Warning,
            State = AlertState.Resolved,
            ServiceName = "OrdersApi",
            Message = "Latency returned to normal"
        };
        await dispatcher.NotifyAsync(resolvedAlert, ct);
        sentEmails.Should().HaveCount(7);

        // Telegram 4096-char ceiling truncation safety
        var hugeAlert = new DiagnosticAlert
        {
            RuleName = "Huge Payload Alert",
            Severity = AlertSeverity.Critical,
            State = AlertState.Firing,
            ServiceName = "OrdersApi",
            Message = new string('X', 6000) + " <script>bad</script>"
        };
        var tgHtml = AlertNotificationDispatcher.BuildTelegramHtml(hugeAlert, new TelegramNotificationSettings
        {
            DashboardBaseUrl = "https://obs.company.local/runtimelens"
        });
        tgHtml.Length.Should().BeLessThanOrEqualTo(4096);
        tgHtml.Should().Contain("Open in RuntimeLens Dashboard");
    }

    [Fact]
    public async Task SqliteStorageProvider_ShouldPersistUserServiceScopeAndMigrateLegacyUsersSchema()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "rl_user_scope_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "rl.db");

        try
        {
            // Simulate a pre-existing database with legacy users schema (without all_services_access / allowed_services_json)
            using (var rawConn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                rawConn.Open();
                using var cmd = rawConn.CreateCommand();
                cmd.CommandText = @"
CREATE TABLE users (
    id TEXT PRIMARY KEY,
    username TEXT NOT NULL UNIQUE COLLATE NOCASE,
    display_name TEXT NOT NULL,
    password_hash TEXT NOT NULL,
    password_salt TEXT NOT NULL,
    role INTEGER NOT NULL,
    is_root INTEGER NOT NULL,
    is_active INTEGER NOT NULL,
    created_at_utc TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL,
    last_login_at_utc TEXT NULL
);
INSERT INTO users VALUES ('usr_legacy', 'legacyadmin', 'Legacy Admin', 'h', 's', 2, 1, 1, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', NULL);";
                cmd.ExecuteNonQuery();
            }

            using (var sqlite = new SqliteStorageProvider(new SqliteStorageOptions { FilePath = dbPath }))
            {
                var legacy = await sqlite.GetUserByUsernameAsync("legacyadmin", ct);
                legacy.Should().NotBeNull();
                legacy!.AllServicesAccess.Should().BeTrue();

                await sqlite.SaveUserAsync(new DashboardUser
                {
                    Id = "usr_scoped",
                    Username = "orders_dev",
                    DisplayName = "Orders Dev",
                    PasswordHash = "h",
                    PasswordSalt = "s",
                    Role = DashboardUserRole.Viewer,
                    IsRoot = false,
                    IsActive = true,
                    AllServicesAccess = false,
                    AllowedServices = new List<string> { "OrdersApi", "InventoryApi" }
                }, ct);
            }

            using (var reopened = new SqliteStorageProvider(new SqliteStorageOptions { FilePath = dbPath }))
            {
                var scoped = await reopened.GetUserByUsernameAsync("orders_dev", ct);
                scoped.Should().NotBeNull();
                scoped!.AllServicesAccess.Should().BeFalse();
                scoped.AllowedServices.Should().BeEquivalentTo(new[] { "InventoryApi", "OrdersApi" });
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
