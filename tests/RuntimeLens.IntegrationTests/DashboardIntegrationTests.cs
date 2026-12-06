using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using RuntimeLens.Dashboard.Authentication;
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

    [Fact]
    public async Task GetDashboard_ShouldReturnHtmlPage()
    {
        // Act
        var ct = TestContext.Current.CancellationToken;
        var response = await _client.GetAsync("/runtimelens", ct);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.TryGetValues("X-Content-Type-Options", out var nosniff).Should().BeTrue();
        nosniff.Should().Contain("nosniff");
        var html = await response.Content.ReadAsStringAsync(ct);
        html.Should().Contain("RuntimeLens");
        html.Should().Contain("<html");
        html.Should().Contain("const useUtcTimestamp = 'true' === 'true'");
    }

    [Fact]
    public async Task GetOverviewApi_ShouldReturnValidJsonResponse()
    {
        // Act
        var ct = TestContext.Current.CancellationToken;
        var response = await _client.GetAsync("/runtimelens/api/overview", ct);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync(ct);
        content.Should().Contain("totalTraces");
        content.Should().Contain("avgLatencyMs");
        content.Should().Contain("p95LatencyMs");
        content.Should().Contain("p99LatencyMs");
        content.Should().Contain("errorRatePercent");
        content.Should().Contain("runtime");
        content.Should().Contain("recentTimeline");
    }

    [Fact]
    public async Task ApiEndpoint_ShouldInjectCorrelationHeaders()
    {
        // Act
        var response = await _client.GetAsync("/api/diagnostics/fast", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Should().ContainKey("X-Correlation-ID");
        response.Headers.Should().ContainKey("X-RuntimeLens-TraceId");
    }

    [Fact]
    public async Task TraceByIdAndCompareApi_ShouldInspectAndCompareCapturedTraces()
    {
        var ct = TestContext.Current.CancellationToken;

        var firstResp = await _client.GetAsync("/api/diagnostics/fast", ct);
        var secondResp = await _client.GetAsync("/api/diagnostics/fast", ct);
        firstResp.StatusCode.Should().Be(HttpStatusCode.OK);
        secondResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var firstTraceId = firstResp.Headers.GetValues("X-RuntimeLens-TraceId").First();
        var secondTraceId = secondResp.Headers.GetValues("X-RuntimeLens-TraceId").First();

        // Allow async background channel to store both snapshots
        await Task.Delay(150, ct);

        var singleResp = await _client.GetAsync($"/runtimelens/api/traces/{firstTraceId}", ct);
        singleResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var singleBody = await singleResp.Content.ReadAsStringAsync(ct);
        singleBody.Should().Contain(firstTraceId);

        var missingResp = await _client.GetAsync("/runtimelens/api/traces/does-not-exist", ct);
        missingResp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var compareResp = await _client.GetAsync($"/runtimelens/api/compare?baseId={firstTraceId}&targetId={secondTraceId}", ct);
        compareResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await compareResp.Content.ReadAsStringAsync(ct));
        doc.RootElement.TryGetProperty("comparison", out var cmp).Should().BeTrue();
        cmp.GetProperty("baseTraceId").GetString().Should().Be(firstTraceId);
        cmp.GetProperty("targetTraceId").GetString().Should().Be(secondTraceId);
    }

    [Fact]
    public async Task TracesApi_ShouldFilterOnlyErrorsCorrectly()
    {
        var ct = TestContext.Current.CancellationToken;

        var errResp = await _client.GetAsync("/api/diagnostics/error", ct);
        errResp.StatusCode.Should().Be(HttpStatusCode.InternalServerError);

        await Task.Delay(150, ct);

        var res = await _client.GetAsync("/runtimelens/api/traces?onlyErrors=true&category=HTTP", ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await res.Content.ReadAsStringAsync(ct);
        json.Should().Contain("/api/diagnostics/error");
    }

    [Fact]
    public async Task BasicAuthMiddleware_ShouldReturn401ForMalformedBase64AndAllowValidCredentials()
    {
        var dashboardOpts = new DashboardOptions { RoutePrefix = "/runtimelens" };
        dashboardOpts.Authentication.Enabled = true;
        dashboardOpts.Authentication.Username = "admin";
        dashboardOpts.Authentication.Password = "secret";

        bool nextCalled = false;
        var middleware = new DashboardBasicAuthMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            Microsoft.Extensions.Options.Options.Create(dashboardOpts));

        // 1. Malformed Base64 must cleanly return 401 (never throw 500)
        var badCtx = new DefaultHttpContext();
        badCtx.Request.Path = "/runtimelens";
        badCtx.Request.Headers["Authorization"] = "Basic !!!not-valid-base64!!!";
        await middleware.InvokeAsync(badCtx);

        badCtx.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        nextCalled.Should().BeFalse();

        // 2. Valid credentials pass through
        var goodCtx = new DefaultHttpContext();
        goodCtx.Request.Path = "/runtimelens";
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:secret"));
        goodCtx.Request.Headers["Authorization"] = $"Basic {token}";
        await middleware.InvokeAsync(goodCtx);

        nextCalled.Should().BeTrue();
    }
}
