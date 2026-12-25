using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.AspNetCore.Ingestion;
using RuntimeLens.Dashboard.Extensions;
using RuntimeLens.Dashboard.Options;
using RuntimeLens.Storage.SQLite;
using Xunit;
using static RuntimeLens.IntegrationTests.AuthUsersAuditIntegrationTests;

namespace RuntimeLens.IntegrationTests;

/// <summary>What an attacker or an account with few permissions must not be able to do.</summary>
public sealed class DashboardSecurityTests : IDisposable
{
    private const string RootPassword = "RootSecret#2026";
    private readonly string _directory = CreateTempDir("security");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => SafeDeleteDir(_directory);

    private async Task<IHost> StartAsync(string environment, Action<DashboardOptions> configure, bool useSqlite = true, string? ingestRoute = null)
    {
        var host = new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .UseEnvironment(environment)
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddRuntimeLens(options =>
                {
                    options.ServiceName = "collector";
                    options.EnableRuntimeMetrics = false;
                    options.Pipeline.FlushIntervalMs = 50;
                });
                if (useSqlite) services.AddRuntimeLensSqliteStorage(Path.Combine(_directory, "rl.db"));
                services.AddRuntimeLensDashboard(options =>
                {
                    options.Authentication.Enabled = true;
                    options.Authentication.Username = "root";
                    options.Authentication.Password = RootPassword;
                    options.Authentication.AltchaMaxNumber = 2_000;
                    configure(options);
                });
            })
            .Configure(app =>
            {
                app.UseRuntimeLens();
                app.UseRouting();
                app.UseRuntimeLensDashboard();
                app.UseEndpoints(endpoints =>
                {
                    if (ingestRoute != null) endpoints.MapRuntimeLensIngestion(o => { o.RoutePath = ingestRoute; o.ApiKey = "key"; });
                    endpoints.MapFallback(context => context.Response.WriteAsync("ok"));
                });
            })).Build();
        await host.StartAsync(Ct);
        return host;
    }

    private static Task<HttpResponseMessage> GetWithBasicAsync(HttpClient client, string path, string username, string password)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(username + ":" + password)));
        return client.SendAsync(request, Ct);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(expected, body);
        return JsonDocument.Parse(body).RootElement;
    }

    private static TraceSnapshot Request(string id, string service) => new()
    {
        TraceId = "trace-" + id, SpanId = id, OperationName = "GET /" + service, Endpoint = "GET /" + service, Category = TelemetryCategories.Http, Kind = TelemetrySpanKind.Server, IsEntry = true,
        ServiceName = service, Environment = "production", InstanceId = service + "-1", StartTimestampUtc = DateTime.UtcNow.AddSeconds(-20), DurationMs = 20, HttpStatusCode = 200
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GuessingPasswords_ShouldBeStoppedAndRecorded(bool useSqlite)
    {
        using var host = await StartAsync(Environments.Production, o => o.Authentication.LoginRateLimitPerMinute = 5, useSqlite);
        using var client = host.GetTestClient();

        for (var i = 0; i < 3; i++) (await GetWithBasicAsync(client, "/runtimelens/api/overview", "root", RootPassword)).StatusCode.Should().Be(HttpStatusCode.OK);
        for (var i = 0; i < 5; i++) (await GetWithBasicAsync(client, "/runtimelens/api/overview", "root", "guess-" + i)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var refused = await GetWithBasicAsync(client, "/runtimelens/api/overview", "root", RootPassword);
        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "even the right password must not reveal that it is right");
        refused.Headers.RetryAfter.Should().NotBeNull();

        if (!useSqlite) return;
        var audit = await ((IRuntimeLensUserStore)host.Services.GetRequiredService<IRuntimeLensStore>()).QueryAuditEntriesAsync(new AuditQueryOptions { Action = "LoginFailed" }, Ct);
        audit.Items.Should().HaveCount(5).And.OnlyContain(e => !e.Success && e.Username == "root");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DefaultPassword_ShouldOnlyWorkDuringDevelopment(bool useSqlite)
    {
        var defaults = new DashboardOptions().Authentication;
        void UseDefaults(DashboardOptions options)
        {
            options.Authentication.Username = defaults.Username;
            options.Authentication.Password = defaults.Password;
            options.Authentication.RequireAltcha = false;
        }

        using (var production = await StartAsync(Environments.Production, UseDefaults, useSqlite))
        {
            using var client = production.GetTestClient();
            (await GetWithBasicAsync(client, "/runtimelens/api/overview", defaults.Username, defaults.Password)).IsSuccessStatusCode.Should().BeFalse();
            if (useSqlite)
            {
                var login = await SendWithCookieAsync(client, HttpMethod.Post, "/runtimelens/api/auth/login", null, new { username = defaults.Username, password = defaults.Password }, Ct);
                (await ReadAsync(login, HttpStatusCode.Forbidden)).GetProperty("code").GetString().Should().Be("PASSWORD_NOT_CONFIGURED");
                (await ((IRuntimeLensUserStore)production.Services.GetRequiredService<IRuntimeLensStore>()).GetUsersAsync(Ct)).Should().BeEmpty("a root account with a known password must not be created");
            }
        }

        using var development = await StartAsync(Environments.Development, UseDefaults, useSqlite);
        using var developer = development.GetTestClient();
        (await GetWithBasicAsync(developer, "/runtimelens/api/overview", defaults.Username, defaults.Password)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task RestrictedAdministrators_ShouldStayWithinTheirServices()
    {
        using var host = await StartAsync(Environments.Production, o => o.PublicDashboards.Enabled = true);
        using var client = host.GetTestClient();
        var store = host.Services.GetRequiredService<IRuntimeLensStore>();
        await store.StoreTracesBatchAsync([Request("o1", "orders"), Request("o2", "orders"), Request("p1", "payments")], Ct);
        await store.StoreMetricsBatchAsync(
        [
            new MetricPoint { Name = "orders.open", Value = 7, ServiceName = "orders", TimestampUtc = DateTime.UtcNow.AddSeconds(-5) },
            new MetricPoint { Name = "payments.volume", Value = 1_000_000, ServiceName = "payments", TimestampUtc = DateTime.UtcNow.AddSeconds(-5) }
        ], Ct);

        var root = await LoginAndGetCookieAsync(client, "root", RootPassword, Ct);
        Task<HttpResponseMessage> CreateUser(string cookie, string name, string role, params string[] services) => SendWithCookieAsync(client, HttpMethod.Post, "/runtimelens/api/users", cookie, new
        {
            username = name, displayName = name, password = "Some-Password#1", role, allServicesAccess = services.Length == 0, allowedServices = services
        }, Ct);
        (await CreateUser(root, "orders-admin", "Admin", "orders")).StatusCode.Should().Be(HttpStatusCode.Created);
        var admin = await LoginAndGetCookieAsync(client, "orders-admin", "Some-Password#1", Ct);

        // What affects all services
        foreach (var (method, path) in new[] { (HttpMethod.Post, "clear"), (HttpMethod.Get, "audit"), (HttpMethod.Get, "alerts/notifications") })
        {
            var response = await SendWithCookieAsync(client, method, "/runtimelens/api/" + path, admin, null, Ct);
            (await ReadAsync(response, HttpStatusCode.Forbidden)).GetProperty("code").GetString().Should().Be("ALL_SERVICES_REQUIRED", path);
        }
        (await store.QueryTracesAsync(new TraceQueryOptions(), Ct)).TotalCount.Should().Be(3);

        // Accounts with more access than the own one
        foreach (var services in new[] { Array.Empty<string>(), ["payments"], ["orders", "payments"] })
        {
            var response = await CreateUser(admin, "someone", "Viewer", services);
            (await ReadAsync(response, HttpStatusCode.Forbidden)).GetProperty("code").GetString().Should().Be("SERVICE_NOT_PERMITTED");
        }
        (await CreateUser(admin, "orders-viewer", "Viewer", "orders")).StatusCode.Should().Be(HttpStatusCode.Created);

        // Names and values of metrics
        var metrics = await ReadAsync(await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/metrics?range=1h", admin, null, Ct));
        metrics.GetProperty("names").EnumerateArray().Select(n => n.GetString()).Should().Equal("orders.open");
        metrics.GetProperty("selected").GetString().Should().Be("orders.open");
        var foreign = await ReadAsync(await SendWithCookieAsync(client, HttpMethod.Get, "/runtimelens/api/metrics?range=1h&name=payments.volume", admin, null, Ct));
        foreign.GetProperty("series").GetArrayLength().Should().Be(0);

        // A shared dashboard shows what the person who shared it can see
        const string board = "/runtimelens/api/dashboards";
        (await SendWithCookieAsync(client, HttpMethod.Post, board, admin, new
        {
            id = "board", name = "Orders", widgets = new object[]
            {
                new { id = "kpi", title = "Requests", type = "KpiCard", dataSource = "OverviewKpis", w = 3, h = 1 },
                new { id = "slow", title = "Slow", type = "DataTable", dataSource = "EndpointTable", w = 6, h = 2 },
                new { id = "logs", title = "Logs", type = "LogStream", dataSource = "RecentLogs", w = 6, h = 2 }
            }
        }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        var share = await ReadAsync(await SendWithCookieAsync(client, HttpMethod.Post, board + "/board/share", admin, new { enabled = true, maxTimeRange = "1h" }, Ct));
        var token = share.GetProperty("publicToken").GetString()!;

        var publicBody = await (await client.GetAsync($"/runtimelens/api/public/dashboards/{token}/widgets?range=15m", Ct)).Content.ReadAsStringAsync(Ct);
        publicBody.Should().Contain("orders").And.NotContain("payments");
        var results = JsonDocument.Parse(publicBody).RootElement.GetProperty("results");
        results.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("kpi", "slow");
        results.GetProperty("kpi").GetProperty("summary").GetString().Should().StartWith("2 requests");

        // The link opens the dashboard without signing in, so accounts that may not share must not see it
        var viewer = await LoginAndGetCookieAsync(client, "orders-viewer", "Some-Password#1", Ct);
        foreach (var path in new[] { board, board + "/board" })
        {
            (await (await SendWithCookieAsync(client, HttpMethod.Get, path, viewer, null, Ct)).Content.ReadAsStringAsync(Ct)).Should().Contain("Orders").And.NotContain(token);
            (await (await SendWithCookieAsync(client, HttpMethod.Get, path, admin, null, Ct)).Content.ReadAsStringAsync(Ct)).Should().Contain(token);
        }
    }

    [Fact]
    public async Task CustomIngestionRoute_ShouldNeitherNeedASessionNorRecordItself()
    {
        using var host = await StartAsync(Environments.Production, _ => { }, ingestRoute: "/runtimelens/telemetry/v1");
        using var client = host.GetTestClient();

        var batch = new StringContent("""{"serviceName":"shop","traces":[{"traceId":"remote","spanId":"remote","operationName":"GET /","kind":"Server","isEntry":true,"category":null}],"logs":null}""", Encoding.UTF8, "application/json");
        (await client.PostAsync("/runtimelens/telemetry/v1", batch, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the key is missing");

        var request = new HttpRequestMessage(HttpMethod.Post, "/runtimelens/telemetry/v1") { Content = batch };
        request.Headers.Add("X-RuntimeLens-ApiKey", "key");
        (await client.SendAsync(request, Ct)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await client.GetAsync("/business", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        var engine = (RuntimeLensEngine)host.Services.GetRequiredService<IRuntimeLens>();
        await engine.FlushAsync(TimeSpan.FromSeconds(10), Ct);
        var stored = await host.Services.GetRequiredService<IRuntimeLensStore>().QueryTracesAsync(new TraceQueryOptions(), Ct);
        stored.Items.Select(s => s.OperationName).Should().BeEquivalentTo("GET /", "GET /business");
    }

    [Fact]
    public async Task Assets_ShouldBeCachedForeverOnlyWithTheirVersion()
    {
        using var host = await StartAsync(Environments.Production, _ => { });
        using var client = host.GetTestClient();
        var page = await client.GetStringAsync("/runtimelens", Ct);
        var address = page[page.IndexOf("/runtimelens/assets/app.js?v=", StringComparison.Ordinal)..].Split('"')[0];

        var versioned = await client.GetAsync(address, Ct);
        versioned.Headers.CacheControl!.ToString().Should().Contain("immutable");
        foreach (var other in new[] { "/runtimelens/assets/app.js", "/runtimelens/assets/app.js?v=older" })
        {
            var response = await client.GetAsync(other, Ct);
            response.Headers.CacheControl!.NoCache.Should().BeTrue("a proxy must not keep the file of another version under this address");
            var again = new HttpRequestMessage(HttpMethod.Get, other);
            again.Headers.TryAddWithoutValidation("If-None-Match", response.Headers.ETag!.ToString());
            (await client.SendAsync(again, Ct)).StatusCode.Should().Be(HttpStatusCode.NotModified);
        }
    }
}
