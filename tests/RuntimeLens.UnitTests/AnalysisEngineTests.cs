using AwesomeAssertions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.Analysis.Rules;
using RuntimeLens.Analytics;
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

    [Theory]
    [InlineData(1, null)]
    [InlineData(2, null)]
    [InlineData(3, AlertSeverity.Warning)]
    [InlineData(9, AlertSeverity.Critical)]
    public void HighGcRule_ShouldIgnoreOccasionalFullCollections(int gen2Collections, AlertSeverity? expected)
    {
        var request = new TraceSnapshot { TraceId = "trace-gc", OperationName = "GET /report", Kind = TelemetrySpanKind.Server, Gen2Collections = gen2Collections };

        new HighGcDiagnosticsRule().Evaluate(request, out DiagnosticAlert? alert).Should().Be(expected.HasValue);

        alert?.Severity.Should().Be(expected);
    }

    [Fact]
    public void SqlSpans_ShouldBeNamedAfterTheirStatement()
    {
        var query = new TraceSnapshot
        {
            TraceId = "trace-sql",
            OperationName = "SQL ShopDb",
            Category = TelemetryCategories.Sql,
            SqlDetails = new SqlDiagnosticInfo { CommandText = "SELECT o.Id FROM dbo.Orders o WHERE o.Id = @id", Database = "ShopDb" }
        };
        var transaction = new TraceSnapshot
        {
            TraceId = "trace-sql",
            OperationName = "SQL Transaction",
            Category = TelemetryCategories.Sql,
            SqlDetails = new SqlDiagnosticInfo { IsTransaction = true, Database = "ShopDb" }
        };

        TelemetryNormalizer.Normalize(query);
        TelemetryNormalizer.Normalize(transaction);

        query.OperationName.Should().Be("SELECT Orders");
        query.Kind.Should().Be(TelemetrySpanKind.Client);
        transaction.OperationName.Should().Be("SQL Transaction");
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
