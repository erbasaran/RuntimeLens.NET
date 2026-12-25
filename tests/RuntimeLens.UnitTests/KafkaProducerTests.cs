using System.Reflection;
using AwesomeAssertions;
using Confluent.Kafka;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Integrations.Kafka;
using RuntimeLens.Options;
using RuntimeLens.Storage;
using Xunit;

namespace RuntimeLens.UnitTests;

public sealed class KafkaProducerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Behaves like librdkafka for the calls the instrumentation makes.</summary>
    public class ProducerStub : DispatchProxy
    {
        public bool ReportsDisabled { get; set; }
        public bool QueueFull { get; set; }
        public List<Message<string, string>> Accepted { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name != nameof(IProducer<string, string>.Produce)) return targetMethod.ReturnType == typeof(string) ? "stub" : null;

            var handler = (Action<DeliveryReport<string, string>>?)args![2];
            if (ReportsDisabled && handler != null) throw new InvalidOperationException("A delivery handler was specified, but delivery reports are disabled.");
            if (QueueFull) throw new ProduceException<string, string>(new Error(ErrorCode.Local_QueueFull), new DeliveryResult<string, string>());
            Accepted.Add((Message<string, string>)args[1]!);
            handler?.Invoke(new DeliveryReport<string, string> { Partition = 2, Offset = 41, Error = new Error(ErrorCode.NoError) });
            return null;
        }
    }

    private static async Task<IReadOnlyList<TraceSnapshot>> RunAsync(ProducerStub stub, IProducer<string, string> inner, Action<IProducer<string, string>> act)
    {
        var store = new InMemoryStorageProvider(new StorageOptions());
        await using var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(new RuntimeLensOptions()), store);
        using var producer = inner.WithRuntimeLens(engine, new KafkaInstrumentationOptions { BootstrapServers = "kafka:9092" });
        using (engine.StartScope("POST /orders", "Test")) act(producer);
        await engine.FlushAsync(TimeSpan.FromSeconds(5), Ct);
        return (await store.QueryTracesAsync(new TraceQueryOptions { Category = TelemetryCategories.Messaging }, Ct)).Items;
    }

    private static (ProducerStub Stub, IProducer<string, string> Producer) Create(Action<ProducerStub>? configure = null)
    {
        var producer = DispatchProxy.Create<IProducer<string, string>, ProducerStub>();
        var stub = (ProducerStub)(object)producer;
        configure?.Invoke(stub);
        return (stub, producer);
    }

    [Fact]
    public async Task DisabledDeliveryReports_ShouldNotBreakTheApplication()
    {
        var (stub, inner) = Create(s => s.ReportsDisabled = true);
        var spans = await RunAsync(stub, inner, producer =>
        {
            producer.Produce("orders", new Message<string, string> { Key = "1", Value = "a" });
            producer.Produce("orders", new Message<string, string> { Key = "2", Value = "b" });
        });

        stub.Accepted.Select(m => m.Key).Should().Equal("1", "2");
        spans.Should().HaveCount(2).And.OnlyContain(s => s.Exception == null && s.MessagingDetails!.Destination == "orders");
    }

    [Fact]
    public async Task DeliveryReport_ShouldReachTheApplicationAndTheSpan()
    {
        var (stub, inner) = Create();
        var reports = new List<Offset>();
        var spans = await RunAsync(stub, inner, producer => producer.Produce("orders", new Message<string, string> { Key = "1", Value = "a" }, report => reports.Add(report.Offset)));

        reports.Should().Equal(new Offset(41));
        spans.Should().ContainSingle().Which.MessagingDetails!.Server.Should().Be("kafka:9092");
        stub.Accepted.Single().Headers.Select(h => h.Key).Should().Contain("traceparent");
    }

    [Fact]
    public async Task ErrorsOfTheClient_ShouldBeRecordedAndPassedOn()
    {
        var (stub, inner) = Create(s => s.QueueFull = true);
        var spans = await RunAsync(stub, inner, producer =>
        {
            var act = () => producer.Produce("orders", new Message<string, string> { Key = "1", Value = "a" });
            act.Should().Throw<ProduceException<string, string>>();
        });
        spans.Should().ContainSingle().Which.Exception.Should().NotBeNull();
    }
}
