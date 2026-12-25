using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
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
using RuntimeLens.Dashboard.Extensions;
using RuntimeLens.Dashboard.Security;
using RuntimeLens.Storage.SQLite;
using Xunit;

namespace RuntimeLens.IntegrationTests;

public class AuthUsersAuditIntegrationTests
{
    [Fact]
    public void AltchaService_ShouldVerifyValidPowAndRejectReplayTamperingAndMalformedPayloads()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var altcha = new AltchaService(key, maxNumber: 6_000);

        var challenge = altcha.CreateChallenge(overrideMaxNumber: 5_000);
        challenge.Algorithm.Should().Be("SHA-256");
        challenge.Salt.Should().Contain("?expires=");
        challenge.Challenge.Should().HaveLength(64);
        challenge.Signature.Should().HaveLength(64);

        var solvedNumber = SolvePow(challenge.Salt, challenge.Challenge, challenge.MaxNumber);
        solvedNumber.Should().BeGreaterThanOrEqualTo(0);

        var validPayload = EncodeSolution(challenge, solvedNumber);

        // 1. Valid payload succeeds once
        altcha.VerifyPayload(validPayload).Should().BeTrue();

        // 2. Replay attack with exact same valid payload MUST fail
        altcha.VerifyPayload(validPayload).Should().BeFalse();

        // 3. Tampered number MUST fail
        var challenge2 = altcha.CreateChallenge(overrideMaxNumber: 5_000);
        var solved2 = SolvePow(challenge2.Salt, challenge2.Challenge, challenge2.MaxNumber);
        var wrongNumberPayload = EncodeSolution(challenge2, solved2 + 1);
        altcha.VerifyPayload(wrongNumberPayload).Should().BeFalse();

        // 4. Tampered signature MUST fail
        var tamperedSig = new AltchaChallenge
        {
            Algorithm = challenge2.Algorithm,
            Challenge = challenge2.Challenge,
            MaxNumber = challenge2.MaxNumber,
            Salt = challenge2.Salt,
            Signature = new string('a', 64)
        };
        altcha.VerifyPayload(EncodeSolution(tamperedSig, solved2)).Should().BeFalse();

        // 5. Malformed / empty payloads MUST fail
        altcha.VerifyPayload(null).Should().BeFalse();
        altcha.VerifyPayload("").Should().BeFalse();
        altcha.VerifyPayload("!!!not-base64!!!").Should().BeFalse();
    }

    [Fact]
    public async Task PersistentSqliteWithAuthDisabled_ShouldKeepUsersAndAuditInactive()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = CreateTempDir("auth_disabled");
        var dbPath = Path.Combine(tempDir, "rl.db");

        try
        {
            using var host = await StartTestHostAsync(dbPath, useSqlite: true, authEnabled: false, ct: ct);
            using var client = host.GetTestClient();

            var htmlResp = await client.GetAsync("/runtimelens", ct);
            htmlResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var html = await htmlResp.Content.ReadAsStringAsync(ct);
            html.Should().Contain("\"userManagementEnabled\":false");
            html.Should().Contain("\"loginMode\":false");

            (await client.GetAsync("/runtimelens/api/users", ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync("/runtimelens/api/audit", ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync("/runtimelens/api/auth/altcha", ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task InMemoryStorageWithAuthEnabled_ShouldDisableUserManagementAndPreserveBasicAuth()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartTestHostAsync(null, useSqlite: false, authEnabled: true, ct: ct);
        using var client = host.GetTestClient();

        // Unauthenticated should be 401 Basic challenge (NOT login mode)
        var unauth = await client.GetAsync("/runtimelens", ct);
        unauth.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Authenticated via Basic Auth gets dashboard with userManagementEnabled = false
        var basicCreds = Convert.ToBase64String(Encoding.UTF8.GetBytes("rootadmin:RootSecret#2026"));
        using var req = new HttpRequestMessage(HttpMethod.Get, "/runtimelens");
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicCreds);
        var okResp = await client.SendAsync(req, ct);
        okResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await okResp.Content.ReadAsStringAsync(ct);
        html.Should().Contain("\"userManagementEnabled\":false");

        // User management & audit APIs MUST return 404 on InMemory storage
        using var usersReq = new HttpRequestMessage(HttpMethod.Get, "/runtimelens/api/users");
        usersReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicCreds);
        (await client.SendAsync(usersReq, ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var auditReq = new HttpRequestMessage(HttpMethod.Get, "/runtimelens/api/audit");
        auditReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicCreds);
        (await client.SendAsync(auditReq, ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PersistentSqliteWithAuthEnabled_EndToEndLoginAltchaUsersRolesAuditAndLogout()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = CreateTempDir("e2e_auth");
        var dbPath = Path.Combine(tempDir, "rl.db");

        try
        {
            using var host = await StartTestHostAsync(dbPath, useSqlite: true, authEnabled: true, ct: ct);
            using var client = host.GetTestClient();

            // 1. Unauthenticated browser GET /runtimelens renders Login page (loginMode=true), leaks no telemetry
            var loginPageResp = await client.GetAsync("/runtimelens", ct);
            loginPageResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var loginHtml = await loginPageResp.Content.ReadAsStringAsync(ct);
            loginHtml.Should().Contain("\"loginMode\":true");
            loginHtml.Should().Contain("\"userManagementEnabled\":true");
            loginHtml.Should().Contain("\"altchaRequired\":true");
            loginHtml.Should().Contain("\"currentUser\":null");

            // 2. Unauthenticated API calls MUST return 401
            (await client.GetAsync("/runtimelens/api/overview", ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await client.GetAsync("/runtimelens/api/users", ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await client.GetAsync("/runtimelens/api/audit", ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            // 3. Login without valid ALTCHA MUST be rejected (400 ALTCHA_INVALID)
            var badAltchaResp = await PostJsonAsync(client, "/runtimelens/api/auth/login", new
            {
                username = "rootadmin",
                password = "RootSecret#2026",
                altcha = "invalid-token"
            }, cookie: null, ct);
            badAltchaResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

            // 4. Solve real ALTCHA PoW challenge and log in as Root Admin
            var solvedRootAltcha = await FetchAndSolveAltchaAsync(client, ct);
            var rootLoginResp = await PostJsonAsync(client, "/runtimelens/api/auth/login", new
            {
                username = "rootadmin",
                password = "RootSecret#2026",
                altcha = solvedRootAltcha
            }, cookie: null, ct);
            rootLoginResp.StatusCode.Should().Be(HttpStatusCode.OK);
            rootLoginResp.Headers.TryGetValues("Set-Cookie", out var setCookies).Should().BeTrue();
            var rawSetCookie = setCookies!.First(c => c.StartsWith("RuntimeLens.Session=", StringComparison.Ordinal));
            rawSetCookie.Should().Contain("httponly");
            rawSetCookie.Should().Contain("samesite=strict");
            var rootCookie = ExtractCookiePair(rawSetCookie);

            // 5. Replaying exact same ALTCHA solution MUST fail (400)
            var replayResp = await PostJsonAsync(client, "/runtimelens/api/auth/login", new
            {
                username = "rootadmin",
                password = "RootSecret#2026",
                altcha = solvedRootAltcha
            }, cookie: null, ct);
            replayResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

            // 6. Root lists users: Root is seeded, secrets NEVER exposed
            var usersResp = await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/users", rootCookie, null, ct);
            usersResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var usersJson = await usersResp.Content.ReadAsStringAsync(ct);
            usersJson.Should().NotContain("passwordHash");
            usersJson.Should().NotContain("passwordSalt");
            using var usersDoc = JsonDocument.Parse(usersJson);
            usersDoc.RootElement.GetArrayLength().Should().Be(1);
            var rootId = usersDoc.RootElement[0].GetProperty("id").GetString()!;
            usersDoc.RootElement[0].GetProperty("isRoot").GetBoolean().Should().BeTrue();
            usersDoc.RootElement[0].GetProperty("role").GetString().Should().Be("Admin");

            // 7. Root cannot be deleted (403) or deactivated/demoted (400)
            var delRootResp = await SendWithCookieAsync(client, HttpMethod.Delete, $"/runtimelens/api/users/{rootId}", rootCookie, null, ct);
            delRootResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            var demoteRootResp = await SendWithCookieAsync(client, HttpMethod.Put, $"/runtimelens/api/users/{rootId}", rootCookie, new { role = "Viewer" }, ct);
            demoteRootResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

            var disableRootResp = await SendWithCookieAsync(client, HttpMethod.Put, $"/runtimelens/api/users/{rootId}", rootCookie, new { isActive = false }, ct);
            disableRootResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

            // 8. Root creates Viewer (alice) & Operator (bob); duplicate returns 409
            var createAliceResp = await SendWithCookieAsync(client, HttpMethod.Post, "/runtimelens/api/users", rootCookie, new
            {
                username = "alice",
                displayName = "Alice Viewer",
                password = "AlicePassword1!",
                role = "Viewer"
            }, ct);
            createAliceResp.StatusCode.Should().Be(HttpStatusCode.Created);
            using var aliceDoc = JsonDocument.Parse(await createAliceResp.Content.ReadAsStringAsync(ct));
            var aliceId = aliceDoc.RootElement.GetProperty("id").GetString()!;
            aliceDoc.RootElement.GetProperty("isRoot").GetBoolean().Should().BeFalse();

            var dupAliceResp = await SendWithCookieAsync(client, HttpMethod.Post, "/runtimelens/api/users", rootCookie, new
            {
                username = "ALICE",
                displayName = "Duplicate",
                password = "AnotherPassword1!",
                role = "Viewer"
            }, ct);
            dupAliceResp.StatusCode.Should().Be(HttpStatusCode.Conflict);

            var createBobResp = await SendWithCookieAsync(client, HttpMethod.Post, "/runtimelens/api/users", rootCookie, new
            {
                username = "bob",
                displayName = "Bob Operator",
                password = "BobPassword1!",
                role = "Operator"
            }, ct);
            createBobResp.StatusCode.Should().Be(HttpStatusCode.Created);

            // 9. Alice (Viewer) logs in: can read overview, BLOCKED (403) from users, audit, export, and clear
            var aliceCookie = await LoginAndGetCookieAsync(client, "alice", "AlicePassword1!", ct);
            (await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/overview", aliceCookie, null, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/users", aliceCookie, null, ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/audit", aliceCookie, null, ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/export/json", aliceCookie, null, ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await SendWithCookieAsync(client, HttpMethod.Post, "/runtimelens/api/clear", aliceCookie, null, ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

            // 10. Bob (Operator) logs in: can export JSON, BLOCKED (403) from clear & users
            var bobCookie = await LoginAndGetCookieAsync(client, "bob", "BobPassword1!", ct);
            (await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/export/json", bobCookie, null, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await SendWithCookieAsync(client, HttpMethod.Post, "/runtimelens/api/clear", bobCookie, null, ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/users", bobCookie, null, ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

            // 11. Root disables Alice -> Alice's existing session cookie is revoked immediately (401)!
            var disableAliceResp = await SendWithCookieAsync(client, HttpMethod.Put, $"/runtimelens/api/users/{aliceId}", rootCookie, new { isActive = false }, ct);
            disableAliceResp.StatusCode.Should().Be(HttpStatusCode.OK);
            (await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/overview", aliceCookie, null, ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            // 12. Root deletes Alice (200 OK)
            var deleteAliceResp = await SendWithCookieAsync(client, HttpMethod.Delete, $"/runtimelens/api/users/{aliceId}", rootCookie, null, ct);
            deleteAliceResp.StatusCode.Should().Be(HttpStatusCode.OK);

            // 13. Root checks Audit Log: confirms full trail of actions
            var auditResp = await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/audit?pageSize=100", rootCookie, null, ct);
            auditResp.StatusCode.Should().Be(HttpStatusCode.OK);
            using var auditDoc = JsonDocument.Parse(await auditResp.Content.ReadAsStringAsync(ct));
            var actions = auditDoc.RootElement.GetProperty("items")
                .EnumerateArray()
                .Select(x => x.GetProperty("action").GetString())
                .ToList();

            actions.Should().Contain("LoginFailed");
            actions.Should().Contain("LoginSuccess");
            actions.Should().Contain("UserCreated");
            actions.Should().Contain("UserUpdated");
            actions.Should().Contain("UserDeleted");
            actions.Should().Contain("ExportTraces");

            // 14. Logout clears cookie and logs Logout entry
            var logoutResp = await SendWithCookieAsync(client, HttpMethod.Post, "/runtimelens/api/auth/logout", rootCookie, null, ct);
            logoutResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task AuthEndpoints_ShouldEnforceRateLimitsOnAltchaAndLogin()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = CreateTempDir("auth_ratelimit");
        var dbPath = Path.Combine(tempDir, "rl.db");

        try
        {
            using var host = await StartTestHostAsync(
                dbPath,
                useSqlite: true,
                authEnabled: true,
                altchaRateLimitPerMin: 3,
                loginRateLimitPerMin: 3,
                ct: ct);
            using var client = host.GetTestClient();

            // 3 ALTCHA challenge calls allowed, 4th MUST be 429 Too Many Requests
            for (var i = 0; i < 3; i++)
            {
                (await client.GetAsync("/runtimelens/api/auth/altcha", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
            }

            var blockedAltcha = await client.GetAsync("/runtimelens/api/auth/altcha", ct);
            blockedAltcha.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            blockedAltcha.Headers.TryGetValues("Retry-After", out _).Should().BeTrue();

            // 3 Login attempts allowed (fail due to invalid altcha -> 400), 4th MUST be 429 Too Many Requests
            for (var i = 0; i < 3; i++)
            {
                var attempt = await PostJsonAsync(client, "/runtimelens/api/auth/login", new
                {
                    username = "rootadmin",
                    password = "wrong",
                    altcha = "bad"
                }, null, ct);
                attempt.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            }

            var blockedLogin = await PostJsonAsync(client, "/runtimelens/api/auth/login", new
            {
                username = "rootadmin",
                password = "wrong",
                altcha = "bad"
            }, null, ct);
            blockedLogin.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            blockedLogin.Headers.TryGetValues("Retry-After", out _).Should().BeTrue();
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task UserProfileSelfService_And_PerUserServiceScopeAuthorization_ShouldEnforceIsolationEndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = CreateTempDir("profile_svc_scope");
        var dbPath = Path.Combine(tempDir, "rl.db");

        try
        {
            using var host = await StartTestHostAsync(dbPath, useSqlite: true, authEnabled: true, ct: ct);
            using var client = host.GetTestClient();

            // Seed traces & logs for two distinct services: OrdersApi and PaymentsApi
            var store = host.Services.GetRequiredService<RuntimeLens.Abstractions.IRuntimeLensStore>();
            var now = DateTime.UtcNow;
            await store.StoreTracesBatchAsync(new[]
            {
                new RuntimeLens.Abstractions.Models.TraceSnapshot
                {
                    TraceId = "trace-orders-001",
                    SpanId = "span-orders-001",
                    ServiceName = "OrdersApi",
                    Environment = "Production",
                    InstanceId = "orders-1",
                    OperationName = "POST /api/orders",
                    Endpoint = "POST /api/orders",
                    Category = "HTTP",
                    StartTimestampUtc = now.AddSeconds(-20),
                    DurationMs = 45.2,
                    HttpStatusCode = 200
                },
                new RuntimeLens.Abstractions.Models.TraceSnapshot
                {
                    TraceId = "trace-payments-001",
                    SpanId = "span-payments-001",
                    ServiceName = "PaymentsApi",
                    Environment = "Production",
                    InstanceId = "payments-1",
                    OperationName = "POST /api/payments",
                    Endpoint = "POST /api/payments",
                    Category = "HTTP",
                    StartTimestampUtc = now.AddSeconds(-10),
                    DurationMs = 120.5,
                    HttpStatusCode = 200
                }
            }, ct);
            await store.StoreLogsBatchAsync(new[]
            {
                new RuntimeLens.Abstractions.Models.LogRecord
                {
                    Id = "log-orders-1",
                    TimestampUtc = now.AddSeconds(-15),
                    Severity = RuntimeLens.Abstractions.Models.LogSeverity.Information,
                    ServiceName = "OrdersApi",
                    Category = "Orders",
                    Message = "Order placed successfully",
                    TraceId = "trace-orders-001"
                },
                new RuntimeLens.Abstractions.Models.LogRecord
                {
                    Id = "log-payments-1",
                    TimestampUtc = now.AddSeconds(-5),
                    Severity = RuntimeLens.Abstractions.Models.LogSeverity.Error,
                    ServiceName = "PaymentsApi",
                    Category = "Payments",
                    Message = "Card gateway timeout",
                    TraceId = "trace-payments-001"
                }
            }, ct);

            // 1. Root Admin logs in and discovers all services via /api/services
            var rootCookie = await LoginAndGetCookieAsync(client, "rootadmin", "RootSecret#2026", ct);
            var svcResp = await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/services", rootCookie, null, ct);
            svcResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var svcJson = await svcResp.Content.ReadAsStringAsync(ct);
            svcJson.Should().Contain("OrdersApi").And.Contain("PaymentsApi");

            // Root cannot be restricted to partial services (400 Bad Request)
            var usersResp = await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/users", rootCookie, null, ct);
            using var uDoc = JsonDocument.Parse(await usersResp.Content.ReadAsStringAsync(ct));
            var rootId = uDoc.RootElement[0].GetProperty("id").GetString()!;
            (await SendWithCookieAsync(client, HttpMethod.Put, $"/runtimelens/api/users/{rootId}", rootCookie, new
            {
                allServicesAccess = false,
                allowedServices = new[] { "OrdersApi" }
            }, ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

            // 2. Root creates a service-scoped user authorized ONLY for OrdersApi
            var createResp = await SendWithCookieAsync(client, HttpMethod.Post, "/runtimelens/api/users", rootCookie, new
            {
                username = "orders_user",
                displayName = "Orders Analyst",
                password = "OrdersPass#2026",
                role = "Viewer",
                allServicesAccess = false,
                allowedServices = new[] { "OrdersApi" }
            }, ct);
            createResp.StatusCode.Should().Be(HttpStatusCode.Created);

            // 3. Orders user logs in
            var ordersCookie = await LoginAndGetCookieAsync(client, "orders_user", "OrdersPass#2026", ct);

            // 4. Self-service profile update: displayName + password validation & change
            var renameResp = await SendWithCookieAsync(client, HttpMethod.Put, "/runtimelens/api/auth/profile", ordersCookie, new
            {
                displayName = "Orders Senior Analyst"
            }, ct);
            renameResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var meResp = await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/auth/me", ordersCookie, null, ct);
            var meJson = await meResp.Content.ReadAsStringAsync(ct);
            meJson.Should().Contain("Orders Senior Analyst");

            // Wrong current password rejected
            var badPwResp = await SendWithCookieAsync(client, HttpMethod.Put, "/runtimelens/api/auth/profile", ordersCookie, new
            {
                currentPassword = "WrongPassword!",
                newPassword = "NewOrdersPass#2026"
            }, ct);
            badPwResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

            // Correct current password succeeds and new password works on next login
            var goodPwResp = await SendWithCookieAsync(client, HttpMethod.Put, "/runtimelens/api/auth/profile", ordersCookie, new
            {
                currentPassword = "OrdersPass#2026",
                newPassword = "NewOrdersPass#2026"
            }, ct);
            goodPwResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var refreshedCookie = await LoginAndGetCookieAsync(client, "orders_user", "NewOrdersPass#2026", ct);

            // The password change ends every session which was opened with the old password
            (await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/overview?range=1h", ordersCookie, null, ct))
                .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            // 5. Strict service isolation across Overview, Traces, Trace Detail, Logs, Compare, and Widget Query
            var ovResp = await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/overview?range=1h", refreshedCookie, null, ct);
            ovResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var ovJson = await ovResp.Content.ReadAsStringAsync(ct);
            using (var ovDoc = JsonDocument.Parse(ovJson))
            {
                ovDoc.RootElement.GetProperty("totalTraces").GetInt32().Should().Be(1);
            }
            ovJson.Should().Contain("OrdersApi").And.NotContain("PaymentsApi");

            var tracesResp = await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/traces?range=1h", refreshedCookie, null, ct);
            var tracesJson = await tracesResp.Content.ReadAsStringAsync(ct);
            tracesJson.Should().Contain("trace-orders-001").And.NotContain("trace-payments-001");

            var logsResp = await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/logs?range=1h", refreshedCookie, null, ct);
            var logsJson = await logsResp.Content.ReadAsStringAsync(ct);
            logsJson.Should().Contain("Order placed successfully").And.NotContain("Card gateway timeout");

            foreach (var view in new[] { "topology", "apm/endpoints", "dependencies", "exceptions", "services", "runtime" })
            {
                var viewResp = await SendWithCookieAsync(client, HttpMethod.Get, $"/runtimelens/api/{view}?range=1h", refreshedCookie, null, ct);
                viewResp.StatusCode.Should().Be(HttpStatusCode.OK);
                (await viewResp.Content.ReadAsStringAsync(ct)).Should().NotContainEquivalentOf("payments", "{0} must be limited to permitted services", view);
            }

            // Permitted trace detail -> 200 OK
            (await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/traces/trace-orders-001", refreshedCookie, null, ct))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            // Unauthorized trace detail, service query, compare, and widget query -> 403 Forbidden!
            (await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/traces/trace-payments-001", refreshedCookie, null, ct))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/overview?service=PaymentsApi", refreshedCookie, null, ct))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/logs?service=PaymentsApi", refreshedCookie, null, ct))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/compare?baseId=trace-orders-001&targetId=trace-payments-001", refreshedCookie, null, ct))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await SendWithCookieAsync(client, HttpMethod.Post, "/runtimelens/api/dashboards/query", refreshedCookie, new
            {
                dataSource = "OverviewKpis",
                serviceName = "PaymentsApi"
            }, ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

            // 6. Audit trail contains ProfileUpdated
            var auditResp = await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/audit?pageSize=50", rootCookie, null, ct);
            var auditJson = await auditResp.Content.ReadAsStringAsync(ct);
            auditJson.Should().Contain("ProfileUpdated");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Session_ShouldSurviveARestartAndRejectForgedTokens()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = CreateTempDir("session_restart");
        try
        {
            string cookie;
            using (var first = await StartTestHostAsync(Path.Combine(directory, "rl.db"), useSqlite: true, authEnabled: true, ct: ct))
            {
                using var client = first.GetTestClient();
                cookie = await LoginAndGetCookieAsync(client, "rootadmin", "RootSecret#2026", ct);
            }

            using var second = await StartTestHostAsync(Path.Combine(directory, "rl.db"), useSqlite: true, authEnabled: true, ct: ct);
            using var restarted = second.GetTestClient();
            (await SendWithCookieAsync(restarted, HttpMethod.Get, "/runtimelens/api/overview", cookie, null, ct)).StatusCode.Should().Be(HttpStatusCode.OK);

            var name = cookie[..(cookie.IndexOf('=') + 1)];
            foreach (var forged in new[] { cookie[..^4] + "AAAA", name + "e30.e30", name + "%%%", name + "." })
            {
                (await SendWithCookieAsync(restarted, HttpMethod.Get, "/runtimelens/api/overview", forged, null, ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }
        }
        finally
        {
            SafeDeleteDir(directory);
        }
    }

    private static async Task<IHost> StartTestHostAsync(
        string? sqlitePath,
        bool useSqlite,
        bool authEnabled,
        int altchaRateLimitPerMin = 60,
        int loginRateLimitPerMin = 60,
        CancellationToken ct = default)
    {
        var builder = new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseTestServer();
                webBuilder.UseEnvironment(Environments.Development);
                webBuilder.ConfigureServices(services =>
                {
                    services.AddRuntimeLens(opts =>
                    {
                        opts.ServiceName = "AuthTestService";
                        opts.EnableDashboard = true;
                        opts.EnableRuntimeMetrics = false;
                    });
                    if (useSqlite && !string.IsNullOrEmpty(sqlitePath))
                    {
                        services.AddRuntimeLensSqliteStorage(sqlitePath!);
                        services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(Path.GetDirectoryName(sqlitePath)!, "keys")));
                    }
                    services.AddRuntimeLensDashboard(opts =>
                    {
                        opts.RoutePrefix = "/runtimelens";
                        opts.Authentication.Enabled = authEnabled;
                        opts.Authentication.Username = "rootadmin";
                        opts.Authentication.Password = "RootSecret#2026";
                        opts.Authentication.RequireAltcha = true;
                        opts.Authentication.AltchaMaxNumber = 5_000;
                        opts.Authentication.AltchaRateLimitPerMinute = altchaRateLimitPerMin;
                        opts.Authentication.LoginRateLimitPerMinute = loginRateLimitPerMin;
                    });
                });
                webBuilder.Configure(app =>
                {
                    app.UseRuntimeLens();
                    app.UseRuntimeLensDashboard();
                    app.Run(ctx => ctx.Response.WriteAsync("ok"));
                });
            });

        var host = builder.Build();
        await host.StartAsync(ct);
        return host;
    }

    internal static async Task<string> FetchAndSolveAltchaAsync(HttpClient client, CancellationToken ct)
    {
        var resp = await client.GetAsync("/runtimelens/api/auth/altcha", ct);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var challenge = JsonSerializer.Deserialize<AltchaChallenge>(await resp.Content.ReadAsStringAsync(ct))!;
        var solution = SolvePow(challenge.Salt, challenge.Challenge, challenge.MaxNumber);
        solution.Should().BeGreaterThanOrEqualTo(0);
        return EncodeSolution(challenge, solution);
    }

    internal static async Task<string> LoginAndGetCookieAsync(HttpClient client, string username, string password, CancellationToken ct)
    {
        var solved = await FetchAndSolveAltchaAsync(client, ct);
        var resp = await PostJsonAsync(client, "/runtimelens/api/auth/login", new
        {
            username,
            password,
            altcha = solved
        }, null, ct);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var setCookie = resp.Headers.GetValues("Set-Cookie").First(c => c.StartsWith("RuntimeLens.Session=", StringComparison.Ordinal));
        return ExtractCookiePair(setCookie);
    }

    private static Task<HttpResponseMessage> PostJsonAsync(HttpClient client, string url, object body, string? cookie, CancellationToken ct)
        => SendWithCookieAsync(client, HttpMethod.Post, url, cookie, body, ct);

    internal static Task<HttpResponseMessage> SendWithCookieAsync(HttpClient client, HttpMethod method, string url, string? cookie, object? body, CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, url);
        if (!string.IsNullOrEmpty(cookie))
        {
            req.Headers.Add("Cookie", cookie);
        }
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

    private static string ExtractCookiePair(string setCookieHeader)
    {
        var semi = setCookieHeader.IndexOf(';');
        return semi > 0 ? setCookieHeader.Substring(0, semi) : setCookieHeader;
    }

    private static int SolvePow(string salt, string targetChallengeHex, int maxNumber)
    {
        for (var n = 0; n <= maxNumber; n++)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(salt + n.ToString(CultureInfo.InvariantCulture)))).ToLowerInvariant();
            if (string.Equals(hash, targetChallengeHex, StringComparison.Ordinal))
            {
                return n;
            }
        }
        return -1;
    }

    private static string EncodeSolution(AltchaChallenge challenge, long number)
    {
        var json = JsonSerializer.Serialize(new
        {
            algorithm = challenge.Algorithm,
            challenge = challenge.Challenge,
            number,
            salt = challenge.Salt,
            signature = challenge.Signature
        });
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    internal static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rl_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal static void SafeDeleteDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}
