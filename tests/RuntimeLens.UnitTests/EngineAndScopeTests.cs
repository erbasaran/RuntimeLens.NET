using AwesomeAssertions;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Options;
using Xunit;

namespace RuntimeLens.UnitTests;

public class EngineAndScopeTests
{
    [Fact]
    public void StartScope_ShouldCreateValidSpanScopeWithTraceId()
    {
        // Arrange
        var options = Microsoft.Extensions.Options.Options.Create(new RuntimeLensOptions());
        var engine = new RuntimeLensEngine(options);

        // Act
        using var scope = engine.StartScope("TestOperation", "UnitTest");

        // Assert
        scope.Should().NotBeNull();
        scope.TraceId.Should().NotBeNullOrEmpty();
        scope.SpanId.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Scope_Dispose_ShouldRecordDurationAndMemory()
    {
        // Arrange
        var options = Microsoft.Extensions.Options.Options.Create(new RuntimeLensOptions());
        var engine = new RuntimeLensEngine(options);

        // Act
        var ct = TestContext.Current.CancellationToken;
        using (var scope = engine.StartScope("MemoryOp"))
        {
            scope.AddTag("environment", "test");
            scope.RecordMetric("execution_step", 1.0, "step");
            await Task.Delay(50, ct);
        }

        await engine.FlushAsync(TimeSpan.FromSeconds(10), ct);
        var traces = await engine.Storage.GetTracesAsync(10, cancellationToken: ct);

        // Assert
        traces.Should().NotBeEmpty();
        var trace = traces.First(t => t.OperationName == "MemoryOp");
        trace.DurationMs.Should().BeGreaterThanOrEqualTo(40);
        trace.Tags.Should().Contain(t => t.Key == "environment" && t.Value == "test");
    }

    [Fact]
    public async Task Sampling_WithZeroRate_ShouldDropAllTraces()
    {
        // Arrange
        var opts = new RuntimeLensOptions();
        opts.Sampling.Rate = 0.0; // Drop 100%
        var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(opts));

        // Act
        var ct = TestContext.Current.CancellationToken;
        using (var scope = engine.StartScope("DroppedOp"))
        {
        }

        await engine.FlushAsync(TimeSpan.FromSeconds(10), ct);
        var traces = await engine.Storage.GetTracesAsync(10, cancellationToken: ct);

        // Assert
        traces.Should().BeEmpty();
    }

    [Fact]
    public async Task IgnoredNamespace_ShouldSkipCapturingMatchingSnapshots()
    {
        var ct = TestContext.Current.CancellationToken;
        var opts = new RuntimeLensOptions();
        opts.Filters.IgnoreNamespace("Microsoft.");
        await using var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(opts));

        using (engine.StartScope("Microsoft.AspNetCore.InternalOp", "Internal"))
        {
        }

        using (engine.StartScope("Orders.CreateOrder", "Business"))
        {
        }

        await engine.FlushAsync(TimeSpan.FromSeconds(10), ct);
        var traces = await engine.Storage.GetTracesAsync(10, cancellationToken: ct);

        traces.Should().ContainSingle(t => t.OperationName == "Orders.CreateOrder");
    }

    [Fact]
    public async Task CustomSlowThreshold_ShouldTriggerSlowAlertAtConfiguredThreshold()
    {
        var ct = TestContext.Current.CancellationToken;
        var opts = new RuntimeLensOptions();
        opts.Filters.SlowRequestThresholdMs = 30.0;
        await using var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(opts));

        using (engine.StartScope("SlowCustomOp", "Test"))
        {
            await Task.Delay(55, ct);
        }

        await engine.FlushAsync(TimeSpan.FromSeconds(10), ct);
        var alerts = engine.Analysis.GetActiveAlerts();

        alerts.Should().Contain(a => a.RuleName == "Slow Request Detection");
    }
}
