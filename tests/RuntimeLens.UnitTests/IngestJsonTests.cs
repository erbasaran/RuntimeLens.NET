using System.Text.Json;
using AwesomeAssertions;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Exporters;
using RuntimeLens.Options;
using RuntimeLens.Storage;
using Xunit;

namespace RuntimeLens.UnitTests;

/// <summary>Batches come from other processes and other languages. One odd value must never cost the telemetry around it.</summary>
public sealed class IngestJsonTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MissingValues_ShouldKeepTheirDefaults()
    {
        const string json = """
        {
          "serviceName": "python-service", "environment": null, "instanceId": null, "metrics": null, "runtimeSnapshots": null,
          "traces": [
            null,
            {
              "traceId": "t1", "spanId": "s1", "parentSpanId": null, "operationName": "GET /", "category": null, "endpoint": null, "tags": null, "logs": [null], "metrics": null,
              "callTree": null, "exception": null, "httpStatusCode": null, "durationMs": 5,
              "sqlDetails": { "commandText": null, "provider": null, "database": null, "dataSource": null }
            },
            { "traceId": null, "spanId": "without-trace" }
          ],
          "logs": [ null, { "id": "l1", "message": null, "category": null, "properties": null, "exception": null } ]
        }
        """;

        var batch = JsonSerializer.Deserialize(json, IngestJson.Batch)!;
        IngestJson.RemoveMissingItems(batch);

        batch.Environment.Should().NotBeNull();
        batch.Metrics.Should().BeEmpty();
        batch.Traces.Should().HaveCount(2);
        var span = batch.Traces[0];
        (span.ParentSpanId, span.Tags.Count, span.Logs.Count, span.Metrics.Count).Should().Be((string.Empty, 0, 0, 0));
        span.CallTree.Should().NotBeNull();
        span.Category.Should().NotBeNull();
        span.SqlDetails!.CommandText.Should().BeEmpty();
        span.HttpStatusCode.Should().BeNull("values that may be missing stay missing");
        batch.Logs.Should().ContainSingle().Which.Message.Should().BeEmpty();

        // The complete way through the engine: masking, normalization, and storage.
        var options = new RuntimeLensOptions();
        var store = new InMemoryStorageProvider(options.Storage);
        await using var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(options), store);
        (await engine.TryIngestBatchAsync(batch, TimeSpan.FromSeconds(1), Ct)).Should().BeTrue();
        await engine.FlushAsync(TimeSpan.FromSeconds(5), Ct);

        (await store.QueryTracesAsync(new TraceQueryOptions { IncludeChildSpans = true }, Ct)).Items.Should().ContainSingle().Which.SpanId.Should().Be("s1");
        (await store.QueryLogsAsync(new LogQueryOptions(), Ct)).Items.Should().ContainSingle().Which.ServiceName.Should().Be("python-service");
    }

    [Fact]
    public void Enumerations_ShouldBeAcceptedAsNumbersAndByName()
    {
        const string json = """
        {
          "traces": [ { "traceId": "a", "kind": "Server" }, { "traceId": "b", "kind": "client" }, { "traceId": "c", "kind": 1 } ],
          "logs": [ { "message": "x", "severity": "Error" }, { "message": "y", "severity": 3 } ],
          "metrics": [ { "name": "m", "type": "Counter", "value": 1 } ]
        }
        """;
        var batch = JsonSerializer.Deserialize(json, IngestJson.Batch)!;
        batch.Traces.Select(t => t.Kind).Should().Equal(TelemetrySpanKind.Server, TelemetrySpanKind.Client, (TelemetrySpanKind)1);
        batch.Logs.Select(l => l.Severity).Should().Equal(LogSeverity.Error, (LogSeverity)3);
        batch.Metrics.Single().Type.Should().Be(MetricType.Counter);
    }

    [Fact]
    public void NumbersThatJsonCannotRepresent_ShouldNotFailTheBatch()
    {
        var batch = new TelemetryIngestBatch();
        batch.Metrics.Add(new MetricPoint { Name = "ratio", Value = double.NaN });
        batch.Metrics.Add(new MetricPoint { Name = "ok", Value = 1.5 });
        batch.RuntimeSnapshots.Add(new RuntimeMetricsSnapshot { CpuUsagePercent = double.PositiveInfinity });

        var json = JsonSerializer.Serialize(batch, RuntimeLensJsonContext.Default.TelemetryIngestBatch);
        var copy = JsonSerializer.Deserialize(json, IngestJson.Batch)!;

        copy.Metrics.Select(m => m.Value).Should().Equal(0, 1.5);
        copy.RuntimeSnapshots.Should().ContainSingle().Which.CpuUsagePercent.Should().Be(0);
    }

    [Fact]
    public async Task DeeplyNestedScopes_ShouldStayStorable()
    {
        var options = new RuntimeLensOptions();
        var store = new InMemoryStorageProvider(new StorageOptions { MaxSnapshotsInMemory = 2_000 });
        await using var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(options), store);

        void Nest(int depth)
        {
            using var scope = engine.StartScope("Level " + depth, "Recursion");
            if (depth < 400) Nest(depth + 1);
        }
        Nest(1);
        await engine.FlushAsync(TimeSpan.FromSeconds(10), Ct);

        var spans = await store.QueryTracesAsync(new TraceQueryOptions { IncludeChildSpans = true, PageSize = 500 }, Ct);
        spans.TotalCount.Should().Be(400, "every span is recorded, only the tree of the parents is limited");
        var root = await store.GetTraceByIdAsync(spans.Items[0].TraceId, Ct);
        var act = () => JsonSerializer.Deserialize(JsonSerializer.Serialize(root!, RuntimeLensJsonContext.Default.TraceSnapshot), RuntimeLensJsonContext.Default.TraceSnapshot);
        act.Should().NotThrow();
    }

    [Fact]
    public async Task WideScopes_ShouldLimitTheTreeButNotTheSpans()
    {
        var options = new RuntimeLensOptions();
        var store = new InMemoryStorageProvider(new StorageOptions { MaxSnapshotsInMemory = 5_000 });
        await using var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(options), store);

        using (engine.StartScope("Import", "Job"))
        {
            for (var i = 0; i < 1_500; i++) engine.StartScope("Row", "Job").Dispose();
        }
        await engine.FlushAsync(TimeSpan.FromSeconds(10), Ct);

        var spans = await store.QueryTracesAsync(new TraceQueryOptions { IncludeChildSpans = true, PageSize = 10, Query = "Import" }, Ct);
        spans.Items.Should().ContainSingle().Which.CallTree.Children.Count.Should().BeInRange(1, 200);
        (await store.QueryTracesAsync(new TraceQueryOptions { IncludeChildSpans = true, PageSize = 10 }, Ct)).TotalCount.Should().Be(1_501);
    }
}
