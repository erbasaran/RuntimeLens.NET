using AwesomeAssertions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.Options;
using Xunit;

namespace RuntimeLens.UnitTests;

/// <summary>An incident starts once, can get worse, and ends once, no matter how often the rules are evaluated.</summary>
public sealed class AlertIncidentTests
{
    private const string Rule = "test-cpu";

    private static RuntimeAnalysisEngine CreateEngine()
    {
        var engine = new RuntimeAnalysisEngine(new RuntimeLensOptions());
        foreach (var definition in engine.GetRuleDefinitions()) definition.Enabled = false;
        engine.RegisterRuleDefinition(new AlertRuleDefinition
        {
            Id = Rule, Name = "CPU", ConditionType = AlertConditionType.CpuUsage, Threshold = 80, CriticalThreshold = 95, Severity = AlertSeverity.Warning, ConsecutiveFailures = 1, Cooldown = TimeSpan.Zero
        });
        return engine;
    }

    private static AlertEvaluation Evaluate(RuntimeAnalysisEngine engine, double? cpu, bool closeSilent = true)
        => engine.EvaluatePeriodicMetrics(
            cpu is { } value ? [new RuntimeMetricsSnapshot { ServiceName = "orders", Environment = "production", InstanceId = "node-1", CpuUsagePercent = value }] : [],
            Array.Empty<SpanRollup>(), Array.Empty<MetricPoint>(), closeSilent);

    [Fact]
    public void Escalation_ShouldReopenAnAcknowledgedIncident()
    {
        var engine = CreateEngine();
        var alert = Evaluate(engine, 85).Created.Should().ContainSingle().Subject;
        alert.Severity.Should().Be(AlertSeverity.Warning);
        engine.AcknowledgeAlert(alert.Id, "ops").Should().BeTrue();

        Evaluate(engine, 86).Created.Should().BeEmpty("the incident is known");
        alert.State.Should().Be(AlertState.Acknowledged);

        var escalation = Evaluate(engine, 99);
        escalation.Created.Should().BeEmpty();
        var updated = escalation.Updated.Should().ContainSingle().Subject;
        (updated.Id, updated.Severity, updated.State).Should().Be((alert.Id, AlertSeverity.Critical, AlertState.Firing));

        Evaluate(engine, 85).Updated.Should().BeEmpty("an incident does not become less severe before it ends");
        var recovery = Evaluate(engine, 20).Created.Should().ContainSingle().Subject;
        (recovery.State, recovery.ResolvesAlertId).Should().Be((AlertState.Resolved, alert.Id));
        Evaluate(engine, 20).Created.Should().BeEmpty();
        engine.GetActiveAlerts().Should().BeEmpty();
    }

    [Fact]
    public void SilentInstance_ShouldCloseItsIncidentUnlessTheDataCouldNotBeRead()
    {
        var engine = CreateEngine();
        engine.NoDataTimeout = TimeSpan.FromMilliseconds(1);
        var alert = Evaluate(engine, 90).Created.Single();
        Thread.Sleep(20);

        Evaluate(engine, null, closeSilent: false).Created.Should().BeEmpty("an unavailable database is no evidence that the instance is gone");
        var recovery = Evaluate(engine, null).Created.Should().ContainSingle().Subject;
        recovery.ResolvesAlertId.Should().Be(alert.Id);
        recovery.Message.Should().Contain("no data");
    }

    [Fact]
    public void Synchronization_ShouldFollowTheStoreAndTakeOverOpenIncidents()
    {
        var engine = CreateEngine();
        var alert = Evaluate(engine, 90).Created.Single();

        // Not stored yet: the store does not know better.
        engine.SynchronizeOpenAlerts([], isComplete: true, isUnsaved: _ => true, isResponsible: _ => true);
        alert.State.Should().Be(AlertState.Firing);

        var acknowledged = alert.Copy();
        acknowledged.State = AlertState.Acknowledged;
        acknowledged.AcknowledgedBy = "ops";
        engine.SynchronizeOpenAlerts([acknowledged], isComplete: true, _ => false, _ => true);
        (alert.State, alert.AcknowledgedBy).Should().Be((AlertState.Acknowledged, "ops"));

        // Another process continues the incident of a process that has stopped instead of reporting it again.
        var successor = CreateEngine();
        successor.SynchronizeOpenAlerts([acknowledged], isComplete: true, _ => false, _ => true);
        Evaluate(successor, 90).Created.Should().BeEmpty();
        Evaluate(successor, 10).Created.Should().ContainSingle().Which.ResolvesAlertId.Should().Be(alert.Id);

        // Resolved by a user of another dashboard.
        engine.SynchronizeOpenAlerts([], isComplete: true, _ => false, _ => true);
        alert.State.Should().Be(AlertState.Resolved);
    }
}
