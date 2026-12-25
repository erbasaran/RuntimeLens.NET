using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.Dashboard.Authentication;
using RuntimeLens.Dashboard.Extensions;
using RuntimeLens.Dashboard.Localization;
using RuntimeLens.Dashboard.Options;
using Xunit;

namespace RuntimeLens.IntegrationTests;

public class DashboardIntegrationTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient _client;

    public DashboardIntegrationTests(WebApplicationFactory<Program> factory)
    {
        _client = factory.CreateClient();
    }

    /// <summary>Telemetry is processed in the background, so a request becomes visible shortly after its response.</summary>
    private async Task<string> GetUntilAsync(string address, Func<string, bool> isReady, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var body = await _client.GetStringAsync(address, ct);
            if (isReady(body) || attempt == 60) return body;
            await Task.Delay(100, ct);
        }
    }

    [Fact]
    public async Task GetDashboard_ShouldReturnHtmlPageAndEmbeddedStaticAssets()
    {
        var ct = TestContext.Current.CancellationToken;
        var response = await _client.GetAsync("/runtimelens", ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.TryGetValues("X-Content-Type-Options", out var nosniff).Should().BeTrue();
        nosniff.Should().Contain("nosniff");
        response.Headers.TryGetValues("X-Frame-Options", out var frameOpts).Should().BeTrue();
        frameOpts.Should().Contain("SAMEORIGIN");

        var html = await response.Content.ReadAsStringAsync(ct);
        html.Should().Contain("RuntimeLens");
        html.Should().Contain("<html");
        html.Should().Contain("\"useUtcTimestamp\":true");
        html.Should().Contain("\"defaultTimeRange\":\"15m\"");
        html.Should().Contain("/assets/icon.png");
        html.Should().Contain("\"direction\":\"rtl\"");
        response.Headers.GetValues("Content-Security-Policy").First().Should().Contain("script-src 'self';");

        // Translations are a cacheable asset instead of being part of every page
        var bootAddress = System.Text.RegularExpressions.Regex.Match(html, "/runtimelens/assets/boot\\.js\\?v=[0-9a-f]+").Value;
        var bootResp = await _client.GetAsync(bootAddress, ct);
        bootResp.Headers.CacheControl!.ToString().Should().Contain("immutable");
        var boot = await bootResp.Content.ReadAsStringAsync(ct);
        foreach (var language in new[] { "en", "tr", "de", "fr", "ar" }) boot.Should().Contain($"\"{language}\":{{");

        // Unchanged assets are not transferred again, and large ones are compressed
        using var conditional = new HttpRequestMessage(HttpMethod.Get, bootAddress);
        conditional.Headers.TryAddWithoutValidation("If-None-Match", bootResp.Headers.ETag!.ToString());
        (await _client.SendAsync(conditional, ct)).StatusCode.Should().Be(HttpStatusCode.NotModified);
        using var compressed = new HttpRequestMessage(HttpMethod.Get, "/runtimelens/assets/app.js");
        compressed.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, br");
        (await _client.SendAsync(compressed, ct)).Content.Headers.ContentEncoding.Should().Equal("br");

        // Embedded zero-CDN CSS, JS & icon.png assets
        var cssResp = await _client.GetAsync("/runtimelens/assets/styles.css", ct);
        cssResp.StatusCode.Should().Be(HttpStatusCode.OK);
        cssResp.Content.Headers.ContentType!.MediaType.Should().Be("text/css");

        var jsResp = await _client.GetAsync("/runtimelens/assets/app.js", ct);
        jsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        jsResp.Content.Headers.ContentType!.MediaType.Should().Be("application/javascript");

        var iconResp = await _client.GetAsync("/runtimelens/assets/icon.png", ct);
        iconResp.StatusCode.Should().Be(HttpStatusCode.OK);
        iconResp.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        var iconBytes = await iconResp.Content.ReadAsByteArrayAsync(ct);
        iconBytes.Length.Should().BeGreaterThan(100);
        iconBytes[0].Should().Be(0x89);
        iconBytes[1].Should().Be(0x50); // 'P'
        iconBytes[2].Should().Be(0x4E); // 'N'
        iconBytes[3].Should().Be(0x47); // 'G'
    }

    [Fact]
    public void DashboardLocalization_ShouldSupportFiveLanguagesAndArabicRtl()
    {
        DashboardLocalization.SupportedLanguages.Select(l => l.Code)
            .Should().BeEquivalentTo(new[] { "en", "tr", "de", "fr", "ar" });

        DashboardLocalization.IsRtl("ar").Should().BeTrue();
        DashboardLocalization.IsRtl("ar-SA").Should().BeTrue();
        DashboardLocalization.IsRtl("en").Should().BeFalse();
        DashboardLocalization.IsRtl("tr").Should().BeFalse();
        DashboardLocalization.IsRtl("de").Should().BeFalse();
        DashboardLocalization.IsRtl("fr").Should().BeFalse();

        DashboardLocalization.NormalizeLanguage("de-DE").Should().Be("de");
        DashboardLocalization.NormalizeLanguage("fr-FR").Should().Be("fr");
        DashboardLocalization.NormalizeLanguage("unknown").Should().Be("en");

        foreach (var lang in new[] { "en", "tr", "de", "fr", "ar" })
        {
            DashboardLocalization.Get("AppTitle", lang).Should().NotBeNullOrWhiteSpace();
            DashboardLocalization.Get("NavOverview", lang).Should().NotBeNullOrWhiteSpace();
            DashboardLocalization.Get("CollapseSidebar", lang).Should().NotBeNullOrWhiteSpace();
        }
    }

    [Theory]
    [InlineData(null, null, "en", "en,tr,de,fr,ar")]
    [InlineData(null, "tr", "tr", "en,tr,de,fr,ar")]
    [InlineData("tr", null, "tr", "tr")]
    [InlineData("tr-TR,EN,tr", null, "tr", "tr,en")]
    [InlineData("tr,en", "en", "en", "tr,en")]
    [InlineData("ar,de", "fr", "ar", "ar,de")]
    public async Task Languages_ShouldBeLimitedToTheConfiguredOnes(string? languages, string? defaultLanguage, string expectedDefault, string expectedOffer)
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRuntimeLens();
                services.AddRuntimeLensDashboard(dashboard =>
                {
                    if (languages != null) dashboard.Languages = languages.Split(',');
                    dashboard.DefaultLanguage = defaultLanguage;
                    dashboard.Access.AllowAnonymousInProduction = true;
                });
            })
            .Configure(app => app.UseRuntimeLensDashboard())).StartAsync(ct);
        using var client = host.GetTestClient();

        var html = await client.GetStringAsync("/runtimelens", ct);
        var script = await client.GetStringAsync("/runtimelens/assets/boot.js", ct);

        html.Should().Contain($"<html lang=\"{expectedDefault}\" dir=\"{(expectedDefault == "ar" ? "rtl" : "ltr")}\"").And.Contain($"\"defaultLanguage\":\"{expectedDefault}\"");
        var config = html[html.IndexOf("\"supportedLanguages\"", StringComparison.Ordinal)..];
        System.Text.RegularExpressions.Regex.Matches(config, "\"code\":\"(\\w+)\"").Select(m => m.Groups[1].Value).Should().Equal(expectedOffer.Split(','));

        using var translations = JsonDocument.Parse(script[(script.IndexOf("I18N__=", StringComparison.Ordinal) + 7)..].Trim().TrimEnd(';'));
        translations.RootElement.EnumerateObject().Select(l => l.Name).Should().Equal(expectedOffer.Split(','));
    }

    [Fact]
    public void UnknownLanguage_ShouldBeReportedWithTheAvailableOnes()
    {
        var configure = () => new ServiceCollection().AddRuntimeLensDashboard(dashboard => dashboard.Languages = ["en", "es"]);

        configure.Should().Throw<ArgumentException>().WithMessage("*'es'*en, tr, de, fr, ar*");
    }

    [Theory]
    [InlineData("tr")]
    [InlineData("de")]
    [InlineData("fr")]
    [InlineData("ar")]
    public void Translations_ShouldBeCompleteAndKeepEveryPlaceholder(string language)
    {
        static IEnumerable<string> Placeholders(string text)
            => System.Text.RegularExpressions.Regex.Matches(text, @"\{\w+\}").Select(m => m.Value).Distinct().Order();

        var english = DashboardLocalization.GetAll("en");
        var translated = DashboardLocalization.GetAllLocales()[language];

        translated.Keys.Should().BeEquivalentTo(english.Keys);
        foreach (var (key, text) in english)
        {
            translated[key].Should().NotBeNullOrWhiteSpace("{0} needs a translation", key);
            Placeholders(translated[key]).Should().Equal(Placeholders(text), "{0} must use the same placeholders", key);
        }
    }

    [Fact]
    public async Task TimeRangeFiltering_ShouldSupportDefault15mDynamicRelativeCalendarAndTwoDateRanges()
    {
        var ct = TestContext.Current.CancellationToken;
        var seed = await _client.GetAsync("/api/diagnostics/fast", ct);
        seed.StatusCode.Should().Be(HttpStatusCode.OK);
        await GetUntilAsync("/runtimelens/api/overview?range=30d", body => !body.Contains("\"totalTraces\":0,"), ct);

        // 1. Default 15m preset, dynamic relative (45m), calendar (today) include just-captured trace
        foreach (var range in new[] { "15m", "30m", "45m", "today", "week", "30d" })
        {
            var resp = await _client.GetAsync($"/runtimelens/api/overview?range={range}", ct);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            doc.RootElement.GetProperty("totalTraces").GetInt32().Should().BeGreaterThan(0);
        }

        // 2. Explicit 2-date absolute range covering now includes recent traces
        var now = DateTime.UtcNow;
        var fromIso = Uri.EscapeDataString(now.AddMinutes(-15).ToString("O"));
        var toIso = Uri.EscapeDataString(now.AddMinutes(5).ToString("O"));
        var rangeResp = await _client.GetAsync($"/runtimelens/api/overview?from={fromIso}&to={toIso}", ct);
        rangeResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await rangeResp.Content.ReadAsStringAsync(ct)))
        {
            doc.RootElement.GetProperty("totalTraces").GetInt32().Should().BeGreaterThan(0);
        }

        // 3. Historical 2-date range in the distant past returns 0 traces cleanly
        var oldFrom = Uri.EscapeDataString(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToString("O"));
        var oldTo = Uri.EscapeDataString(new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc).ToString("O"));
        var oldResp = await _client.GetAsync($"/runtimelens/api/overview?from={oldFrom}&to={oldTo}", ct);
        oldResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var oldDoc = JsonDocument.Parse(await oldResp.Content.ReadAsStringAsync(ct)))
        {
            oldDoc.RootElement.GetProperty("totalTraces").GetInt32().Should().Be(0);
        }

        // 4. Filtered export respects range parameters
        var exportResp = await _client.GetAsync($"/runtimelens/api/export/json?from={oldFrom}&to={oldTo}", ct);
        exportResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await exportResp.Content.ReadAsStringAsync(ct)).Trim().Should().Be("[]");
    }

    [Fact]
    public async Task GetOverviewApi_ShouldReturnValidEnterpriseMetricsResponse()
    {
        var ct = TestContext.Current.CancellationToken;
        var response = await _client.GetAsync("/runtimelens/api/overview", ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync(ct);
        content.Should().Contain("totalTraces");
        content.Should().Contain("rps");
        content.Should().Contain("avgLatencyMs");
        content.Should().Contain("p95LatencyMs");
        content.Should().Contain("p99LatencyMs");
        content.Should().Contain("errorRatePercent");
        content.Should().Contain("runtime");
        content.Should().Contain("recentErrors");
        content.Should().Contain("pipelineStats");
    }

    [Fact]
    public async Task ApiEndpoint_ShouldInjectCorrelationHeadersAndGroupByRouteTemplate()
    {
        var ct = TestContext.Current.CancellationToken;
        var r1 = await _client.GetAsync("/api/diagnostics/orders/101", ct);
        var r2 = await _client.GetAsync("/api/diagnostics/orders/202", ct);

        r1.StatusCode.Should().Be(HttpStatusCode.OK);
        r2.StatusCode.Should().Be(HttpStatusCode.OK);
        r1.Headers.Should().ContainKey("X-Correlation-ID");
        r1.Headers.Should().ContainKey("X-RuntimeLens-TraceId");

        // Both /orders/101 and /orders/202 must group into the route template rather than exploding cardinality
        var apmJson = await GetUntilAsync("/runtimelens/api/apm/endpoints", body => body.Contains("api/Diagnostics/orders/{id:int}"), ct);
        apmJson.Should().Contain("api/Diagnostics/orders/{id:int}").And.NotContain("orders/101");
    }

    [Fact]
    public async Task TraceByIdAndCompareApi_ShouldReturnSpansCorrelatedLogsAndComparison()
    {
        var ct = TestContext.Current.CancellationToken;

        var firstResp = await _client.GetAsync("/api/diagnostics/fast", ct);
        var secondResp = await _client.GetAsync("/api/diagnostics/fast", ct);
        firstResp.StatusCode.Should().Be(HttpStatusCode.OK);
        secondResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var firstTraceId = firstResp.Headers.GetValues("X-RuntimeLens-TraceId").First();
        var secondTraceId = secondResp.Headers.GetValues("X-RuntimeLens-TraceId").First();

        await GetUntilAsync("/runtimelens/api/traces?pageSize=200", body => body.Contains(firstTraceId) && body.Contains(secondTraceId), ct);

        var singleResp = await _client.GetAsync($"/runtimelens/api/traces/{firstTraceId}", ct);
        singleResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var singleBody = await singleResp.Content.ReadAsStringAsync(ct);
        singleBody.Should().Contain(firstTraceId);
        singleBody.Should().Contain("spans");
        singleBody.Should().Contain("correlatedLogs");

        var missingResp = await _client.GetAsync("/runtimelens/api/traces/does-not-exist", ct);
        missingResp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var compareResp = await _client.GetAsync($"/runtimelens/api/compare?baseId={firstTraceId}&targetId={secondTraceId}", ct);
        compareResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await compareResp.Content.ReadAsStringAsync(ct));
        doc.RootElement.TryGetProperty("comparison", out var cmp).Should().BeTrue();
        cmp.GetProperty("baseTraceId").GetString().Should().Be(firstTraceId);
        cmp.GetProperty("targetTraceId").GetString().Should().Be(secondTraceId);
        cmp.TryGetProperty("durationDeltaMs", out _).Should().BeTrue();
        cmp.TryGetProperty("durationChangePercentage", out _).Should().BeTrue();
        cmp.TryGetProperty("memoryDeltaBytes", out _).Should().BeTrue();
        cmp.TryGetProperty("hasExceptionChange", out _).Should().BeTrue();
    }

    [Fact]
    public async Task LogsExplorerAndAllObservabilityApis_ShouldReturnRealTelemetry()
    {
        var ct = TestContext.Current.CancellationToken;

        var errResp = await _client.GetAsync("/api/diagnostics/error", ct);
        errResp.StatusCode.Should().Be(HttpStatusCode.InternalServerError);

        await GetUntilAsync("/runtimelens/api/logs?query=Simulated&onlyErrors=true", body => body.Contains("Simulated runtime failure"), ct);
        await GetUntilAsync("/runtimelens/api/exceptions", body => body.Contains("InvalidOperationException"), ct);

        // Traces filtered by error
        var errTraces = await _client.GetAsync("/runtimelens/api/traces?onlyErrors=true&category=HTTP", ct);
        errTraces.StatusCode.Should().Be(HttpStatusCode.OK);
        (await errTraces.Content.ReadAsStringAsync(ct)).Should().Contain("/api/diagnostics/error");

        // Log Explorer full-text search & TraceId correlation check (clicking TraceId must NOT 404, and /runtimelens self-logs must be excluded)
        var logsResp = await _client.GetAsync("/runtimelens/api/logs?query=Simulated&onlyErrors=true", ct);
        logsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var logsBody = await logsResp.Content.ReadAsStringAsync(ct);
        logsBody.Should().Contain("Simulated runtime failure");
        using (var logsDoc = JsonDocument.Parse(logsBody))
        {
            var correlatedTraceId = logsDoc.RootElement.GetProperty("items")[0].GetProperty("traceId").GetString();
            correlatedTraceId.Should().NotBeNullOrWhiteSpace();
            var traceFromLogResp = await _client.GetAsync($"/runtimelens/api/traces/{correlatedTraceId}", ct);
            traceFromLogResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Dashboard polling logs (/runtimelens/api/...) must not pollute Log Explorer with orphan TraceIds
        var allLogsResp = await _client.GetAsync("/runtimelens/api/logs?page=1&pageSize=100", ct);
        allLogsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await allLogsResp.Content.ReadAsStringAsync(ct)).Should().NotContain("/runtimelens/api/");

        // Log CSV & JSON exports
        var logsCsv = await _client.GetAsync("/runtimelens/api/logs/export/csv", ct);
        logsCsv.StatusCode.Should().Be(HttpStatusCode.OK);
        (await logsCsv.Content.ReadAsStringAsync(ct)).Should().Contain("TimestampUtc,Severity,Category");

        // Dependencies, Metrics, Runtime, Exceptions, Alerts, Settings
        (await _client.GetAsync("/runtimelens/api/dependencies", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.GetAsync("/runtimelens/api/metrics", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.GetAsync("/runtimelens/api/runtime", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        var excResp = await _client.GetAsync("/runtimelens/api/exceptions", ct);
        excResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await excResp.Content.ReadAsStringAsync(ct)).Should().Contain("InvalidOperationException");

        (await _client.GetAsync("/runtimelens/api/alerts?includeHistory=true", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.GetAsync("/runtimelens/api/settings", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task DashboardBuilderAndWidgetQueryApi_ShouldCreateQueryUpdateAndDeleteDashboardsWithCsrfGuard()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Default dashboards present
        var listResp = await _client.GetAsync("/runtimelens/api/dashboards", ct);
        listResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await listResp.Content.ReadAsStringAsync(ct)).Should().Contain("default-apm-overview");

        // 2. POST without CSRF header must return 403 Forbidden
        var noCsrfPayload = new StringContent("{\"name\":\"Blocked\"}", Encoding.UTF8, "application/json");
        var blockedResp = await _client.PostAsync("/runtimelens/api/dashboards", noCsrfPayload, ct);
        blockedResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 3. POST with CSRF header succeeds
        var createReq = new HttpRequestMessage(HttpMethod.Post, "/runtimelens/api/dashboards")
        {
            Content = new StringContent(
                "{\"id\":\"test-custom-dash\",\"name\":\"Custom SLA\",\"widgets\":[{\"id\":\"w1\",\"title\":\"Latency\",\"type\":\"AreaChart\",\"dataSource\":\"LatencySeries\",\"w\":6,\"h\":2}]}",
                Encoding.UTF8, "application/json")
        };
        createReq.Headers.Add("X-RuntimeLens-CSRF", "1");
        var createResp = await _client.SendAsync(createReq, ct);
        createResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // 4. Execute safe widget queries across built-in dashboard data sources
        foreach (var (ds, wt) in new[]
        {
            ("OverviewKpis", "StatPanel"),
            ("LatencySeries", "AreaChart"),
            ("StatusDistribution", "DonutChart"),
            ("SlowestEndpoints", "TopN"),
            ("LatencyHistogram", "Histogram"),
            ("RecentTraces", "TraceTimeline"),
            ("RuntimeCpuSeries", "Gauge"),
            ("RuntimeMemorySeries", "LineChart"),
            ("RuntimeGcSeries", "BarChart"),
            ("DependencyBreakdown", "PieChart"),
            ("LatencyHeatmap", "Heatmap"),
            ("RecentLogs", "LogStream")
        })
        {
            var qReq = new HttpRequestMessage(HttpMethod.Post, "/runtimelens/api/dashboards/query")
            {
                Content = new StringContent($"{{\"dataSource\":\"{ds}\",\"widgetType\":\"{wt}\",\"limit\":10}}", Encoding.UTF8, "application/json")
            };
            qReq.Headers.Add("X-RuntimeLens-CSRF", "1");
            var qResp = await _client.SendAsync(qReq, ct);
            qResp.StatusCode.Should().Be(HttpStatusCode.OK);

            if (ds == "LatencyHistogram")
            {
                using var histDoc = JsonDocument.Parse(await qResp.Content.ReadAsStringAsync(ct));
                histDoc.RootElement.GetProperty("points")[0].GetProperty("label").GetString().Should().Be("<10\u00a0ms");
                histDoc.RootElement.TryGetProperty("primaryValue", out _).Should().BeTrue();
            }
        }

        // 5. Delete custom dashboard
        var delReq = new HttpRequestMessage(HttpMethod.Delete, "/runtimelens/api/dashboards/test-custom-dash");
        delReq.Headers.Add("X-RuntimeLens-CSRF", "1");
        var delResp = await _client.SendAsync(delReq, ct);
        delResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // 6. Wrong HTTP method on GET-only endpoint returns 405
        var badMethodReq = new HttpRequestMessage(HttpMethod.Post, "/runtimelens/api/overview");
        badMethodReq.Headers.Add("X-RuntimeLens-CSRF", "1");
        var badMethodResp = await _client.SendAsync(badMethodReq, ct);
        badMethodResp.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task BasicAuthAndRbacAndProductionGuard_ShouldEnforceStrictSecurityBoundaries()
    {
        var dashboardOpts = new DashboardOptions { RoutePrefix = "/runtimelens" };
        dashboardOpts.Authentication.Enabled = true;
        dashboardOpts.Authentication.Username = "admin";
        dashboardOpts.Authentication.Password = "secret";

        bool nextCalled = false;
        var middleware = new DashboardBasicAuthMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            Microsoft.Extensions.Options.Options.Create(dashboardOpts));

        // 1. Sibling route "/runtimelens-public" must NOT be intercepted by Basic Auth
        var siblingCtx = new DefaultHttpContext();
        siblingCtx.Request.Path = "/runtimelens-public";
        await middleware.InvokeAsync(siblingCtx);
        nextCalled.Should().BeTrue();

        // 2. Malformed Base64 must cleanly return 401 with WWW-Authenticate Basic challenge
        nextCalled = false;
        var badCtx = new DefaultHttpContext();
        badCtx.Request.Path = "/runtimelens";
        badCtx.Request.Headers["Authorization"] = "Basic !!!not-valid-base64!!!";
        await middleware.InvokeAsync(badCtx);
        badCtx.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        badCtx.Response.Headers["WWW-Authenticate"].ToString().Should().Contain("Basic realm=\"RuntimeLens Dashboard\"");
        nextCalled.Should().BeFalse();

        // 3. Valid credentials pass through and populate ClaimsPrincipal identity
        var goodCtx = new DefaultHttpContext();
        goodCtx.Request.Path = "/runtimelens";
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:secret"));
        goodCtx.Request.Headers["Authorization"] = $"Basic {token}";
        await middleware.InvokeAsync(goodCtx);
        nextCalled.Should().BeTrue();
        goodCtx.User.Identity?.IsAuthenticated.Should().BeTrue();
        goodCtx.User.Identity?.Name.Should().Be("admin");

        // 4. Production lockout when no auth configured
        var prodOpts = new DashboardOptions { RoutePrefix = "/runtimelens" };
        bool prodNext = false;
        var prodMiddleware = new DashboardBasicAuthMiddleware(
            _ => { prodNext = true; return Task.CompletedTask; },
            Microsoft.Extensions.Options.Options.Create(prodOpts),
            environment: new FakeHostEnvironment("Production"));

        var prodCtx = new DefaultHttpContext();
        prodCtx.Request.Path = "/runtimelens";
        await prodMiddleware.InvokeAsync(prodCtx);
        prodCtx.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        prodNext.Should().BeFalse();

        // 5. RBAC: Viewer allowed GET, denied POST /api/clear; Admin allowed POST /api/clear
        var rbacOpts = new DashboardOptions { RoutePrefix = "/runtimelens" };
        rbacOpts.Access.ViewerRoles.Add("Viewer");
        rbacOpts.Access.AdminRoles.Add("Admin");
        bool rbacNext = false;
        var rbacMw = new DashboardBasicAuthMiddleware(
            _ => { rbacNext = true; return Task.CompletedTask; },
            Microsoft.Extensions.Options.Options.Create(rbacOpts),
            environment: new FakeHostEnvironment("Production"));

        var viewerGetCtx = new DefaultHttpContext();
        viewerGetCtx.Request.Method = "GET";
        viewerGetCtx.Request.Path = "/runtimelens/api/overview";
        viewerGetCtx.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "Viewer") }, "TestAuth"));
        await rbacMw.InvokeAsync(viewerGetCtx);
        rbacNext.Should().BeTrue();

        rbacNext = false;
        var viewerPostCtx = new DefaultHttpContext();
        viewerPostCtx.Request.Method = "POST";
        viewerPostCtx.Request.Path = "/runtimelens/api/clear";
        viewerPostCtx.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "Viewer") }, "TestAuth"));
        await rbacMw.InvokeAsync(viewerPostCtx);
        viewerPostCtx.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        rbacNext.Should().BeFalse();

        var adminPostCtx = new DefaultHttpContext();
        adminPostCtx.Request.Method = "POST";
        adminPostCtx.Request.Path = "/runtimelens/api/clear";
        adminPostCtx.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "Admin") }, "TestAuth"));
        await rbacMw.InvokeAsync(adminPostCtx);
        rbacNext.Should().BeTrue();

        // 6. Public GET route bypasses BasicAuth when PublicDashboards.Enabled=true, while Share mutation STILL requires auth
        nextCalled = false;
        var pubGetCtx = new DefaultHttpContext();
        pubGetCtx.Request.Method = "GET";
        pubGetCtx.Request.Path = "/runtimelens/public/pub_abcdefghijklmnop";
        await middleware.InvokeAsync(pubGetCtx);
        nextCalled.Should().BeTrue();

        nextCalled = false;
        var sharePostCtx = new DefaultHttpContext();
        sharePostCtx.Request.Method = "POST";
        sharePostCtx.Request.Path = "/runtimelens/api/dashboards/default-apm-overview/share";
        await middleware.InvokeAsync(sharePostCtx);
        sharePostCtx.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        nextCalled.Should().BeFalse();
    }

    [Fact]
    public async Task PublicDashboard_ShouldEnforceHardenedHeadersStripSensitiveWidgetsBoundRangesAndRevokeCleanly()
    {
        var ct = TestContext.Current.CancellationToken;

        // Seed a trace + log so widgets have real data
        (await _client.GetAsync("/api/diagnostics/fast", ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 1. Create a dashboard containing both a safe KPI/chart widget AND a sensitive LogStream widget
        var dashPayload = """
        {
          "id": "pub-security-test",
          "name": "Public Status Board",
          "description": "External uptime & latency metrics",
          "widgets": [
            { "id": "w-safe-lat", "title": "Latency Trend", "type": "AreaChart", "dataSource": "LatencySeries", "w": 6, "h": 2 },
            { "id": "w-secret-logs", "title": "Internal Logs", "type": "LogStream", "dataSource": "RecentLogs", "w": 6, "h": 2 }
          ]
        }
        """;
        var createReq = new HttpRequestMessage(HttpMethod.Post, "/runtimelens/api/dashboards")
        {
            Content = new StringContent(dashPayload, Encoding.UTF8, "application/json")
        };
        createReq.Headers.Add("X-RuntimeLens-CSRF", "1");
        (await _client.SendAsync(createReq, ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 2. Enabling public share without CSRF header must fail with 403 Forbidden
        var noCsrfShare = await _client.PostAsync(
            "/runtimelens/api/dashboards/pub-security-test/share",
            new StringContent("{\"enabled\":true}", Encoding.UTF8, "application/json"),
            ct);
        noCsrfShare.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 3. Enable public share with CSRF header -> receives cryptographic pub_ token & reports 1 hidden sensitive widget
        var shareReq = new HttpRequestMessage(HttpMethod.Post, "/runtimelens/api/dashboards/pub-security-test/share")
        {
            Content = new StringContent("{\"enabled\":true,\"maxTimeRange\":\"6h\",\"allowTimeRangeSelection\":true}", Encoding.UTF8, "application/json")
        };
        shareReq.Headers.Add("X-RuntimeLens-CSRF", "1");
        var shareResp = await _client.SendAsync(shareReq, ct);
        shareResp.StatusCode.Should().Be(HttpStatusCode.OK);

        string token;
        using (var shareDoc = JsonDocument.Parse(await shareResp.Content.ReadAsStringAsync(ct)))
        {
            shareDoc.RootElement.GetProperty("isPublic").GetBoolean().Should().BeTrue();
            token = shareDoc.RootElement.GetProperty("publicToken").GetString()!;
            token.Should().StartWith("pub_");
            token.Length.Should().BeGreaterThanOrEqualTo(32);
            shareDoc.RootElement.GetProperty("hiddenSensitiveWidgetCount").GetInt32().Should().Be(1);
            shareDoc.RootElement.GetProperty("publicMaxTimeRange").GetString().Should().Be("6h");
        }

        // 4. Public HTML entry point must send strict hardened security headers & boot in publicMode
        var pageResp = await _client.GetAsync($"/runtimelens/public/{token}", ct);
        pageResp.StatusCode.Should().Be(HttpStatusCode.OK);
        pageResp.Headers.GetValues("X-Frame-Options").Should().Contain("DENY");
        pageResp.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
        pageResp.Headers.GetValues("Referrer-Policy").Should().Contain("no-referrer");
        pageResp.Headers.GetValues("X-Robots-Tag").Should().Contain("noindex, nofollow, noarchive");
        pageResp.Headers.GetValues("Content-Security-Policy").First().Should().Contain("frame-ancestors 'none'");
        var html = await pageResp.Content.ReadAsStringAsync(ct);
        html.Should().Contain("\"publicMode\":true");
        html.Should().Contain($"\"publicToken\":\"{token}\"");

        // 5. Public metadata endpoint exposes ONLY the safe widget (sensitive RecentLogs widget stripped)
        var metaResp = await _client.GetAsync($"/runtimelens/api/public/dashboards/{token}", ct);
        metaResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var metaDoc = JsonDocument.Parse(await metaResp.Content.ReadAsStringAsync(ct)))
        {
            var widgets = metaDoc.RootElement.GetProperty("widgets");
            widgets.GetArrayLength().Should().Be(1);
            widgets[0].GetProperty("id").GetString().Should().Be("w-safe-lat");
        }

        // 6. Safe widget query succeeds & scrubs TraceId metadata; sensitive widget ID is strictly rejected (404)
        var safeWidgetResp = await _client.GetAsync($"/runtimelens/api/public/dashboards/{token}/widgets/w-safe-lat?range=15m", ct);
        safeWidgetResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var safeWidgetBody = await safeWidgetResp.Content.ReadAsStringAsync(ct);
        safeWidgetBody.Should().NotContain("traceId");

        var blockedWidgetResp = await _client.GetAsync($"/runtimelens/api/public/dashboards/{token}/widgets/w-secret-logs?range=15m", ct);
        blockedWidgetResp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // 7. Requesting a range beyond maxTimeRange ("6h") is rejected (400 Bad Request) & POST is rejected (405)
        var tooWideResp = await _client.GetAsync($"/runtimelens/api/public/dashboards/{token}/widgets/w-safe-lat?range=7d", ct);
        tooWideResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var postPublicResp = await _client.PostAsync($"/runtimelens/api/public/dashboards/{token}", new StringContent("{}"), ct);
        postPublicResp.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);

        // 8. Token rotation immediately invalidates the previous token
        var rotateReq = new HttpRequestMessage(HttpMethod.Post, "/runtimelens/api/dashboards/pub-security-test/share")
        {
            Content = new StringContent("{\"enabled\":true,\"rotateToken\":true}", Encoding.UTF8, "application/json")
        };
        rotateReq.Headers.Add("X-RuntimeLens-CSRF", "1");
        var rotateResp = await _client.SendAsync(rotateReq, ct);
        rotateResp.StatusCode.Should().Be(HttpStatusCode.OK);
        string rotatedToken;
        using (var rotDoc = JsonDocument.Parse(await rotateResp.Content.ReadAsStringAsync(ct)))
        {
            rotatedToken = rotDoc.RootElement.GetProperty("publicToken").GetString()!;
            rotatedToken.Should().NotBe(token);
        }

        (await _client.GetAsync($"/runtimelens/api/public/dashboards/{token}", ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.GetAsync($"/runtimelens/api/public/dashboards/{rotatedToken}", ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 9. Revoking public sharing immediately locks down the rotated token too
        var revokeReq = new HttpRequestMessage(HttpMethod.Post, "/runtimelens/api/dashboards/pub-security-test/share")
        {
            Content = new StringContent("{\"enabled\":false}", Encoding.UTF8, "application/json")
        };
        revokeReq.Headers.Add("X-RuntimeLens-CSRF", "1");
        (await _client.SendAsync(revokeReq, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.GetAsync($"/runtimelens/api/public/dashboards/{rotatedToken}", ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Cleanup test dashboard
        var cleanupReq = new HttpRequestMessage(HttpMethod.Delete, "/runtimelens/api/dashboards/pub-security-test");
        cleanupReq.Headers.Add("X-RuntimeLens-CSRF", "1");
        (await _client.SendAsync(cleanupReq, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private sealed class FakeHostEnvironment(string envName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = envName;
        public string ApplicationName { get; set; } = "TestApp";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
