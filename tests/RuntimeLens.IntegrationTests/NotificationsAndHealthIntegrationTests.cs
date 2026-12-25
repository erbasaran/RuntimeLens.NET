using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.AspNetCore.Ingestion;
using RuntimeLens.Dashboard.Extensions;
using RuntimeLens.Dashboard.Security;
using RuntimeLens.Storage.SQLite;
using Xunit;

namespace RuntimeLens.IntegrationTests;

public class NotificationsAndHealthIntegrationTests
{
    [Fact]
    public async Task HealthAndNotificationApis_ShouldEnforceRbacMaskSecretsPreviewEmailAndRecordAudit()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"rl_notif_int_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "rl.db");

        try
        {
            using var host = new HostBuilder()
                .ConfigureWebHost(webBuilder =>
                {
                    webBuilder.UseTestServer();
                    webBuilder.UseEnvironment(Environments.Development);
                    webBuilder.ConfigureServices(services =>
                    {
                        services.AddRouting();
                        services.AddRuntimeLens(opts =>
                        {
                            opts.ServiceName = "NotifTestHub";
                            opts.EnableDashboard = true;
                            opts.EnableRuntimeMetrics = false;
                        });
                        services.AddRuntimeLensSqliteStorage(dbPath);
                        services.AddDataProtection().UseEphemeralDataProtectionProvider();
                        services.AddRuntimeLensDashboard(opts =>
                        {
                            opts.RoutePrefix = "/runtimelens";
                            opts.Authentication.Enabled = true;
                            opts.Authentication.Username = "rootadmin";
                            opts.Authentication.Password = "RootSecret#2026";
                            opts.Authentication.RequireAltcha = true;
                            opts.Authentication.AltchaMaxNumber = 5_000;
                        });
                    });
                    webBuilder.Configure(app =>
                    {
                        app.UseRouting();
                        app.UseRuntimeLens();
                        app.UseRuntimeLensDashboard();
                        app.UseEndpoints(endpoints =>
                        {
                            endpoints.MapRuntimeLensIngestion(ingest =>
                            {
                                ingest.RoutePath = "/runtimelens/ingest";
                                ingest.ApiKey = "IngestTestKey#2026";
                            });
                            endpoints.MapGet("/", ctx => ctx.Response.WriteAsync("ok"));
                        });
                    });
                })
                .Build();

            await host.StartAsync(ct);
            using var client = host.GetTestClient();

            // 1. Log in as Root Admin
            var rootCookie = await LoginAsync(client, "rootadmin", "RootSecret#2026", ct);

            // 2. /api/health returns 200 OK with storage provider and no-store cache header
            var healthResp = await SendAsync(client, HttpMethod.Get, "/runtimelens/api/health", rootCookie, null, ct);
            healthResp.StatusCode.Should().Be(HttpStatusCode.OK);
            healthResp.Headers.CacheControl!.NoStore.Should().BeTrue();
            using (var healthDoc = JsonDocument.Parse(await healthResp.Content.ReadAsStringAsync(ct)))
            {
                healthDoc.RootElement.GetProperty("status").GetString().Should().Be("ok");
                healthDoc.RootElement.GetProperty("storage").GetString().Should().Be("SQLite");
            }

            // 3. Create Viewer user and verify Viewer gets 403 on notification channels API
            var createViewer = await SendAsync(client, HttpMethod.Post, "/runtimelens/api/users", rootCookie, new
            {
                username = "viewer1",
                displayName = "Viewer One",
                password = "ViewerPassword1!",
                role = "Viewer"
            }, ct);
            createViewer.StatusCode.Should().Be(HttpStatusCode.Created);
            var viewerCookie = await LoginAsync(client, "viewer1", "ViewerPassword1!", ct);

            (await SendAsync(client, HttpMethod.Get, "/runtimelens/api/alerts/notifications", viewerCookie, null, ct))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);

            // 4. Admin saves SMTP, Webhook, and Telegram settings -> secrets NEVER returned in plaintext
            var saveResp = await SendAsync(client, HttpMethod.Put, "/runtimelens/api/alerts/notifications", rootCookie, new
            {
                email = new
                {
                    enabled = true,
                    host = "smtp.internal.local",
                    port = 587,
                    useSsl = true,
                    username = "alerts@internal.local",
                    password = "TOP_SECRET_SMTP_PASS",
                    fromAddress = "alerts@internal.local",
                    fromName = "RuntimeLens",
                    recipients = "ops@internal.local",
                    subjectPrefix = "[OBS]",
                    dashboardBaseUrl = "https://obs.internal.local/runtimelens",
                    minimumSeverity = "Warning"
                },
                webhook = new
                {
                    enabled = true,
                    url = "https://hooks.internal.local/alerts",
                    httpMethod = "POST",
                    authType = "Bearer",
                    authHeaderName = "X-API-Key",
                    authToken = "TOP_SECRET_WEBHOOK_TOKEN",
                    customHeaders = new Dictionary<string, string> { ["X-Tenant"] = "core" },
                    customPayloadTemplate = "",
                    timeoutSeconds = 10,
                    minimumSeverity = "Critical"
                },
                telegram = new
                {
                    enabled = true,
                    botToken = "123456:TOP_SECRET_BOT_TOKEN",
                    chatId = "-100555666777",
                    disableNotification = false,
                    dashboardBaseUrl = "https://obs.internal.local/runtimelens",
                    minimumSeverity = "Warning"
                }
            }, ct);
            saveResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var savedJson = await saveResp.Content.ReadAsStringAsync(ct);
            savedJson.Should().NotContain("TOP_SECRET_SMTP_PASS");
            savedJson.Should().NotContain("TOP_SECRET_WEBHOOK_TOKEN");
            savedJson.Should().NotContain("TOP_SECRET_BOT_TOKEN");

            using (var savedDoc = JsonDocument.Parse(savedJson))
            {
                var s = savedDoc.RootElement.GetProperty("settings");
                s.GetProperty("email").GetProperty("hasPassword").GetBoolean().Should().BeTrue();
                s.GetProperty("webhook").GetProperty("hasAuthToken").GetBoolean().Should().BeTrue();
                s.GetProperty("telegram").GetProperty("hasBotToken").GetBoolean().Should().BeTrue();
            }

            // 5. Email HTML template preview renders clean responsive enterprise HTML
            var previewResp = await SendAsync(client, HttpMethod.Post, "/runtimelens/api/alerts/notifications/preview-email", rootCookie, new
            {
                subjectPrefix = "[OBS]",
                dashboardBaseUrl = "https://obs.internal.local/runtimelens"
            }, ct);
            previewResp.StatusCode.Should().Be(HttpStatusCode.OK);
            using (var prevDoc = JsonDocument.Parse(await previewResp.Content.ReadAsStringAsync(ct)))
            {
                prevDoc.RootElement.GetProperty("subject").GetString().Should().Contain("[OBS]");
                var html = prevDoc.RootElement.GetProperty("html").GetString()!;
                html.Should().Contain("RuntimeLens Observability");
                html.Should().Contain("https://obs.internal.local/runtimelens");
            }

            // 6. Invalid channel test returns 400 Bad Request
            var badTestResp = await SendAsync(client, HttpMethod.Post, "/runtimelens/api/alerts/notifications/test", rootCookie, new
            {
                channel = "carrier-pigeon"
            }, ct);
            badTestResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

            // 7. Multi-channel CRUD: add 2nd Telegram channel + update global cooldown + delete channel
            var addCh1 = await SendAsync(client, HttpMethod.Post, "/runtimelens/api/alerts/notifications/channels", rootCookie, new
            {
                name = "Critical Ops Telegram",
                type = "Telegram",
                enabled = true,
                minimumSeverity = "Critical",
                cooldownMinutes = 5,
                serviceFilter = new[] { "OrdersApi" },
                telegram = new
                {
                    botToken = "55555:SECOND_SECRET_TOKEN",
                    chatId = "-100999000111",
                    disableNotification = false
                }
            }, ct);
            addCh1.StatusCode.Should().Be(HttpStatusCode.Created);
            var ch1Json = await addCh1.Content.ReadAsStringAsync(ct);
            ch1Json.Should().NotContain("SECOND_SECRET_TOKEN");
            string addedChannelId;
            using (var ch1Doc = JsonDocument.Parse(ch1Json))
            {
                addedChannelId = ch1Doc.RootElement.GetProperty("channel").GetProperty("id").GetString()!;
                ch1Doc.RootElement.GetProperty("channel").GetProperty("telegram").GetProperty("hasBotToken").GetBoolean().Should().BeTrue();
                ch1Doc.RootElement.GetProperty("channels").GetArrayLength().Should().BeGreaterThanOrEqualTo(4);
            }

            // Update global repeat cooldown
            var cdResp = await SendAsync(client, HttpMethod.Put, "/runtimelens/api/alerts/notifications/settings", rootCookie, new
            {
                defaultCooldownMinutes = 20
            }, ct);
            cdResp.StatusCode.Should().Be(HttpStatusCode.OK);
            using (var cdDoc = JsonDocument.Parse(await cdResp.Content.ReadAsStringAsync(ct)))
            {
                cdDoc.RootElement.GetProperty("defaultCooldownMinutes").GetInt32().Should().Be(20);
            }

            // Delete added channel
            var delChResp = await SendAsync(client, HttpMethod.Delete, $"/runtimelens/api/alerts/notifications/channels/{addedChannelId}", rootCookie, null, ct);
            delChResp.StatusCode.Should().Be(HttpStatusCode.OK);

            // 8. Audit log recorded NotificationConfigUpdated & multi-channel CRUD
            var auditResp = await SendAsync(client, HttpMethod.Get, "/runtimelens/api/audit?pageSize=50", rootCookie, null, ct);
            auditResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var auditJson = await auditResp.Content.ReadAsStringAsync(ct);
            auditJson.Should().Contain("NotificationConfigUpdated");
            auditJson.Should().Contain("NotificationChannelCreated");
            auditJson.Should().Contain("NotificationChannelDeleted");

            // 8. Remote telemetry ingestion on /runtimelens/ingest MUST work via X-RuntimeLens-ApiKey even when Dashboard auth is enabled
            using var badIngestReq = new HttpRequestMessage(HttpMethod.Post, "/runtimelens/ingest")
            {
                Content = new StringContent("{\"serviceName\":\"SvcA\",\"traces\":[],\"logs\":[]}", Encoding.UTF8, "application/json")
            };
            badIngestReq.Headers.Add("X-RuntimeLens-ApiKey", "WrongKey");
            (await client.SendAsync(badIngestReq, ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            using var okIngestReq = new HttpRequestMessage(HttpMethod.Post, "/runtimelens/ingest")
            {
                Content = new StringContent("{\"serviceName\":\"SvcA\",\"traces\":[],\"logs\":[]}", Encoding.UTF8, "application/json")
            };
            okIngestReq.Headers.Add("X-RuntimeLens-ApiKey", "IngestTestKey#2026");
            (await client.SendAsync(okIngestReq, ct)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task<string> LoginAsync(HttpClient client, string username, string password, CancellationToken ct)
    {
        var altchaResp = await client.GetAsync("/runtimelens/api/auth/altcha", ct);
        altchaResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var challenge = JsonSerializer.Deserialize<AltchaChallenge>(await altchaResp.Content.ReadAsStringAsync(ct))!;
        var solution = SolvePow(challenge.Salt, challenge.Challenge, challenge.MaxNumber);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            algorithm = challenge.Algorithm,
            challenge = challenge.Challenge,
            number = solution,
            salt = challenge.Salt,
            signature = challenge.Signature
        })));

        var resp = await SendAsync(client, HttpMethod.Post, "/runtimelens/api/auth/login", null, new
        {
            username,
            password,
            altcha = encoded
        }, ct);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var setCookie = resp.Headers.GetValues("Set-Cookie").First(c => c.StartsWith("RuntimeLens.Session=", StringComparison.Ordinal));
        var semi = setCookie.IndexOf(';');
        return semi > 0 ? setCookie.Substring(0, semi) : setCookie;
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, string? cookie, object? body, CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, url);
        if (!string.IsNullOrEmpty(cookie)) req.Headers.Add("Cookie", cookie);
        if (method == HttpMethod.Post || method == HttpMethod.Put || method == HttpMethod.Delete)
        {
            req.Headers.Add("X-RuntimeLens-CSRF", "1");
        }
        if (body != null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }
        return client.SendAsync(req, ct);
    }

    private static int SolvePow(string salt, string targetChallengeHex, int maxNumber)
    {
        for (var n = 0; n <= maxNumber; n++)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(salt + n.ToString(CultureInfo.InvariantCulture)))).ToLowerInvariant();
            if (string.Equals(hash, targetChallengeHex, StringComparison.Ordinal)) return n;
        }
        return -1;
    }
}
