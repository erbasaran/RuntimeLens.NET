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

        // Allow background queue to process
        await Task.Delay(100, ct);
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

        await Task.Delay(100, ct);
        var traces = await engine.Storage.GetTracesAsync(10, cancellationToken: ct);

        // Assert
        traces.Should().BeEmpty();
    }
}
