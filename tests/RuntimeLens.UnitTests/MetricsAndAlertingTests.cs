using AwesomeAssertions;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.Analysis.Rules;
using RuntimeLens.Metrics;
using RuntimeLens.Options;
using Xunit;

namespace RuntimeLens.UnitTests;

public class MetricsAndAlertingTests
{
    [Fact]
    public void MetricsRegistry_ShouldRecordCounterGaugeHistogramAndBoundCardinality()
    {
        var opts = new RuntimeLensOptions();
        opts.Performance.MaxMetricCardinality = 10;

        var emitted = new List<MetricPoint>();
        var registry = new MetricsRegistry(opts, emitCallback: emitted.Add);

        registry.Counter("orders.created", "count").Increment(1);
        registry.Counter("orders.created", "count").Increment(2);
        registry.Gauge("queue.depth", "items").Set(25);
        registry.Histogram("payment.duration", "ms").Record(120.5);

        // Attempt cardinality explosion with 50 distinct tag values
        for (var i = 0; i < 50; i++)
        {
            registry.Counter("high.card").Increment(1, new KeyValuePair<string, string>("user_id", $"u-{i}"));
        }

        var latest = registry.GetLatestSnapshots();
        latest.Should().Contain(m => m.Name == "orders.created" && m.Value == 3.0);
        latest.Should().Contain(m => m.Name == "queue.depth" && m.Value == 25.0);
        latest.Should().Contain(m => m.Name == "payment.duration" && m.Value == 120.5);
        latest.Count.Should().BeLessThanOrEqualTo(12); // Bounded cardinality + overflow rollup
    }

    [Fact]
    public void RuntimeMetricsCollector_ShouldCollectRealProcessAndGcTelemetry()
    {
        using var collector = new RuntimeMetricsCollector(new RuntimeLensOptions { ServiceName = "TestSvc" });
        var snap = collector.Collect();

        snap.ServiceName.Should().Be("TestSvc");
        snap.WorkingSetBytes.Should().BeGreaterThan(0);
        snap.ManagedHeapBytes.Should().BeGreaterThan(0);
        snap.ProcessorCount.Should().BeGreaterThan(0);
        snap.FrameworkDescription.Should().NotBeNullOrEmpty();
        snap.CpuUsagePercent.Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task AnalysisEngine_ShouldEvaluateDiagnosticRulesConsecutiveFailuresCooldownRecoveryAckAndNotifications()
    {
        var ct = TestContext.Current.CancellationToken;
        var opts = new RuntimeLensOptions();
        opts.Alerting.DefaultCooldown = TimeSpan.FromMilliseconds(50);

        var engine = new RuntimeAnalysisEngine(opts);
        engine.RegisterRule(new CustomLatencyDiagnosticRule());

        var notifier = new RecordingNotificationProvider();
        engine.RegisterNotificationProvider(notifier);
        engine.RegisterNotificationProvider(new ThrowingNotificationProvider());

        // 1. Standalone IDiagnosticRule is now evaluated
        var alerts = engine.Analyze(new TraceSnapshot { TraceId = "t-diag", OperationName = "SpecialOp", DurationMs = 10 });
        alerts.Should().Contain(a => a.RuleId == "CUSTOM_DIAG_01");

        // 2. HighMemoryDiagnosticsRule formats fractional MB accurately (fixed integer division bug)
        var memRule = new HighMemoryDiagnosticsRule(10 * 1024 * 1024);
        memRule.Evaluate(new TraceSnapshot { TraceId = "t-mem", OperationName = "Alloc", MemoryAllocatedBytes = (long)(12.5 * 1024 * 1024) }, out string reason).Should().BeTrue();
        reason.Should().Contain("12.50 MB");

        // 3. Periodic rule with ConsecutiveFailures = 2, Cooldown, Recovery, and Acknowledge
        engine.RegisterRuleDefinition(new AlertRuleDefinition
        {
            Id = "CUSTOM_CPU_TEST",
            Name = "Test CPU Rule",
            ConditionType = AlertConditionType.CpuUsage,
            Threshold = 80.0,
            CriticalThreshold = 95.0,
            ConsecutiveFailures = 2,
            Cooldown = TimeSpan.FromMilliseconds(20)
        });

        var highCpu = new RuntimeMetricsSnapshot { CpuUsagePercent = 90.0 };
        var lowCpu = new RuntimeMetricsSnapshot { CpuUsagePercent = 20.0 };

        // 1st breach -> should not fire yet (ConsecutiveFailures = 2)
        engine.EvaluatePeriodicMetrics(highCpu, Array.Empty<TraceSnapshot>(), Array.Empty<MetricPoint>())
            .Should().NotContain(a => a.RuleId == "CUSTOM_CPU_TEST");

        // 2nd consecutive breach -> fires Warning
        var fired = engine.EvaluatePeriodicMetrics(highCpu, Array.Empty<TraceSnapshot>(), Array.Empty<MetricPoint>());
        var cpuAlert = fired.Should().ContainSingle(a => a.RuleId == "CUSTOM_CPU_TEST" && a.State == AlertState.Firing).Subject;

        // Acknowledge
        engine.AcknowledgeAlert(cpuAlert.Id, "sre-user").Should().BeTrue();
        cpuAlert.State.Should().Be(AlertState.Acknowledged);

        // Drop below threshold -> transitions to Resolved recovery alert
        var recovered = engine.EvaluatePeriodicMetrics(lowCpu, Array.Empty<TraceSnapshot>(), Array.Empty<MetricPoint>());
        recovered.Should().ContainSingle(a => a.RuleId == "CUSTOM_CPU_TEST" && a.State == AlertState.Resolved);

        // Allow async notification dispatch to complete without throwing from ThrowingNotificationProvider
        for (var i = 0; i < 200 && notifier.Received.Count == 0; i++) await Task.Delay(25, ct);
        notifier.Received.Should().NotBeEmpty();
    }

    private sealed class CustomLatencyDiagnosticRule : IDiagnosticRule
    {
        public string RuleId => "CUSTOM_DIAG_01";
        public string Name => "Special Op Rule";
        public bool Evaluate(TraceSnapshot snapshot, out string reason)
        {
            if (snapshot.OperationName == "SpecialOp") { reason = "Matched special op"; return true; }
            reason = string.Empty;
            return false;
        }
    }

    private sealed class RecordingNotificationProvider : INotificationProvider
    {
        public string Name => "Recorder";
        public List<DiagnosticAlert> Received { get; } = new();
        public ValueTask NotifyAsync(DiagnosticAlert alert, CancellationToken cancellationToken = default)
        {
            lock (Received) Received.Add(alert);
            return default;
        }
    }

    private sealed class ThrowingNotificationProvider : INotificationProvider
    {
        public string Name => "BrokenWebhook";
        public ValueTask NotifyAsync(DiagnosticAlert alert, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated webhook outage");
    }
}
