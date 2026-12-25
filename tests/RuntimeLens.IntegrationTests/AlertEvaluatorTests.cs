using System.Reflection;
using System.Runtime.ExceptionServices;
using AwesomeAssertions;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;
using RuntimeLens.AspNetCore.Background;
using RuntimeLens.Metrics;
using RuntimeLens.Options;
using RuntimeLens.Storage;
using Xunit;

namespace RuntimeLens.IntegrationTests;

/// <summary>Alert rules are most important when something is broken, which includes the telemetry database.</summary>
public sealed class AlertEvaluatorTests
{
    private const string ErrorRule = "test-errors";
    private const string MemoryRule = "test-memory";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public interface IFullStore : IRuntimeLensStore, ISpanRollupStore;

    /// <summary>Passes calls on to a store in memory unless they are supposed to fail.</summary>
    public class UnreliableStore : DispatchProxy
    {
        internal InMemoryStorageProvider Inner { get; set; } = null!;
        internal HashSet<string> Failing { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (Failing.Contains(targetMethod!.Name)) throw new TimeoutException("The server did not respond.");
            try
            {
                return targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex)
            {
                ExceptionDispatchInfo.Throw(ex.InnerException!);
                return null;
            }
        }
    }

    private sealed class Setup : IAsyncDisposable
    {
        private readonly RuntimeLensOptions _options = new() { ServiceName = "orders", Environment = "production", InstanceId = "node-1" };
        private readonly RuntimeLensEngine _engine;
        private readonly RuntimeMetricsCollector _collector;

        public Setup()
        {
            var store = DispatchProxy.Create<IFullStore, UnreliableStore>();
            Store = (UnreliableStore)(object)store;
            Store.Inner = new InMemoryStorageProvider(_options.Storage);
            _engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(_options), store);
            _collector = new RuntimeMetricsCollector(_options);
            Analysis = new RuntimeAnalysisEngine(_options);
            foreach (var rule in Analysis.GetRuleDefinitions()) rule.Enabled = false;
            Evaluator = new AlertEvaluator(_engine, store, Analysis, _collector, _options);
        }

        public UnreliableStore Store { get; }
        public RuntimeAnalysisEngine Analysis { get; }
        internal AlertEvaluator Evaluator { get; }

        public void SetRule(string id, AlertConditionType type, double threshold) => Analysis.RegisterRuleDefinition(new AlertRuleDefinition
        {
            Id = id, Name = id, ConditionType = type, Threshold = threshold, Severity = AlertSeverity.Warning, ConsecutiveFailures = 1, Cooldown = TimeSpan.Zero
        });

        public ValueTask StoreFailedRequestsAsync() => Store.Inner.StoreTracesBatchAsync(Enumerable.Range(0, 200).Select(i => new TraceSnapshot
        {
            TraceId = "t" + i, SpanId = "s" + i, OperationName = "GET /", Endpoint = "GET /", Category = TelemetryCategories.Http, Kind = TelemetrySpanKind.Server, IsEntry = true,
            ServiceName = "orders", Environment = "production", InstanceId = "node-1", StartTimestampUtc = DateTime.UtcNow.AddSeconds(-5), DurationMs = 5, HttpStatusCode = 500
        }).ToArray(), Ct);

        public async Task<IReadOnlyList<DiagnosticAlert>> GetAlertsAsync() => await Store.Inner.QueryAlertsAsync(new AlertQueryOptions(), Ct);

        public async ValueTask DisposeAsync()
        {
            _collector.Dispose();
            await _engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task AlertsThatCouldNotBeStored_ShouldBeStoredByALaterRun()
    {
        await using var setup = new Setup();
        setup.SetRule(ErrorRule, AlertConditionType.ErrorRate, 5);
        await setup.StoreFailedRequestsAsync();
        Func<Task> run = async () => await setup.Evaluator.RunAsync(Ct);

        setup.Store.Failing.Add(nameof(IRuntimeLensStore.StoreAlertAsync));
        await run.Should().ThrowAsync<TimeoutException>();
        await run.Should().ThrowAsync<TimeoutException>();
        (await setup.GetAlertsAsync()).Should().BeEmpty();

        setup.Store.Failing.Clear();
        await run();
        var alert = (await setup.GetAlertsAsync()).Should().ContainSingle("the outage must neither lose the incident nor repeat it").Subject;
        (alert.RuleId, alert.State, alert.ServiceName).Should().Be((ErrorRule, AlertState.Firing, "orders"));

        // The same applies to the end of the incident.
        setup.SetRule(ErrorRule, AlertConditionType.ErrorRate, 1000);
        setup.Store.Failing.Add(nameof(IRuntimeLensStore.UpdateAlertStateAsync));
        await run.Should().ThrowAsync<TimeoutException>();
        setup.Store.Failing.Clear();
        await run();

        var alerts = await setup.GetAlertsAsync();
        alerts.Should().HaveCount(2).And.OnlyContain(a => a.State == AlertState.Resolved);
        alerts.Should().ContainSingle(a => a.ResolvesAlertId == alert.Id);
    }

    [Fact]
    public async Task UnavailableDatabase_ShouldNotStopTheRulesOfTheProcess()
    {
        await using var setup = new Setup();
        setup.SetRule(ErrorRule, AlertConditionType.ErrorRate, 5);
        setup.SetRule(MemoryRule, AlertConditionType.ProcessMemoryMb, 1);
        await setup.StoreFailedRequestsAsync();
        setup.Analysis.NoDataTimeout = TimeSpan.FromMilliseconds(1);

        setup.Store.Failing.Add(nameof(ISpanRollupStore.QuerySpanRollupsAsync));
        Func<Task> run = async () => await setup.Evaluator.RunAsync(Ct);
        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*did not respond*");
        (await setup.GetAlertsAsync()).Select(a => a.RuleId).Should().Equal(MemoryRule);

        setup.Store.Failing.Clear();
        await run();
        (await setup.GetAlertsAsync()).Select(a => a.RuleId).Should().BeEquivalentTo(MemoryRule, ErrorRule);

        setup.Store.Failing.Add(nameof(ISpanRollupStore.QuerySpanRollupsAsync));
        await run.Should().ThrowAsync<InvalidOperationException>();
        (await setup.GetAlertsAsync()).Should().OnlyContain(a => a.State == AlertState.Firing, "missing data is no recovery");
    }

    [Fact]
    public async Task IncidentsResolvedInTheDashboard_ShouldBeReportedAgainWhenTheyContinue()
    {
        await using var setup = new Setup();
        setup.SetRule(ErrorRule, AlertConditionType.ErrorRate, 5);
        await setup.StoreFailedRequestsAsync();
        await setup.Evaluator.RunAsync(Ct);
        await setup.Evaluator.RunAsync(Ct);
        var first = (await setup.GetAlertsAsync()).Should().ContainSingle().Subject;

        await setup.Store.Inner.UpdateAlertStateAsync(first.Id, AlertState.Resolved, "ops", Ct);
        await setup.Evaluator.RunAsync(Ct);
        (await setup.GetAlertsAsync()).Where(a => a.State == AlertState.Firing).Should().ContainSingle().Which.Id.Should().NotBe(first.Id);
    }
}
