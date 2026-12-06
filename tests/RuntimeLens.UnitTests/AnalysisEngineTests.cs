using AwesomeAssertions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.Analysis.Rules;
using Xunit;

namespace RuntimeLens.UnitTests;

public class AnalysisEngineTests
{
    [Fact]
    public void SlowRequestDiagnosticsRule_ShouldTriggerAlertWhenThresholdExceeded()
    {
        // Arrange
        var rule = new SlowRequestDiagnosticsRule(thresholdMs: 100.0);
        var snapshot = new TraceSnapshot
        {
            TraceId = "trace-slow",
            OperationName = "HeavyQuery",
            DurationMs = 250.0
        };

        // Act
        bool triggered = rule.Evaluate(snapshot, out DiagnosticAlert? alert);

        // Assert
        triggered.Should().BeTrue();
        alert.Should().NotBeNull();
        alert!.Severity.Should().Be(AlertSeverity.Warning);
        alert.Message.Should().Contain("exceeding threshold");
    }

    [Fact]
    public void SnapshotComparer_ShouldCalculateCorrectDeltas()
    {
        // Arrange
        var baseSnap = new TraceSnapshot { TraceId = "b1", DurationMs = 100.0, MemoryAllocatedBytes = 1000 };
        var targetSnap = new TraceSnapshot { TraceId = "t1", DurationMs = 150.0, MemoryAllocatedBytes = 2000 };

        // Act
        var result = SnapshotComparer.Compare(baseSnap, targetSnap);

        // Assert
        result.DurationDeltaMs.Should().Be(50.0);
        result.DurationChangePercentage.Should().Be(50.0);
        result.MemoryDeltaBytes.Should().Be(1000);
        result.MemoryChangePercentage.Should().Be(100.0);
    }
}
