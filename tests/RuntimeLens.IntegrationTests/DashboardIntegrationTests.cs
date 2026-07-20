using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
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
        var response = await _client.GetAsync("/runtimelens");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync();
        html.Should().Contain("RuntimeLens");
        html.Should().Contain("<html");
    }

    [Fact]
    public async Task GetOverviewApi_ShouldReturnValidJsonResponse()
    {
        // Act
        var response = await _client.GetAsync("/runtimelens/api/overview");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("totalTraces");
        content.Should().Contain("avgLatencyMs");
    }

    [Fact]
    public async Task ApiEndpoint_ShouldInjectCorrelationHeaders()
    {
        // Act
        var response = await _client.GetAsync("/api/diagnostics/fast");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Should().ContainKey("X-Correlation-ID");
        response.Headers.Should().ContainKey("X-RuntimeLens-TraceId");
    }
}
