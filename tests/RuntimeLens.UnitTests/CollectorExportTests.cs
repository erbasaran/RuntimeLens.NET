using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Exporters;
using RuntimeLens.Options;
using RuntimeLens.Pipeline;
using Xunit;

namespace RuntimeLens.UnitTests;

public sealed class CollectorExportTests
{
    private static readonly RuntimeLensOptions Options = new() { ServiceName = "Shop" };

    private sealed class Collector(Func<int, HttpStatusCode> respond) : HttpMessageHandler
    {
        private int _requests;
        public ConcurrentQueue<TelemetryIngestBatch> Received { get; } = new();
        public int Requests => Volatile.Read(ref _requests);
        public IEnumerable<string> ReceivedIds => Received.SelectMany(b => b.Traces).Select(t => t.SpanId);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var status = respond(Interlocked.Increment(ref _requests));
            if (status == 0) throw new HttpRequestException("Connection refused");
            if ((int)status < 300)
            {
                await using var gzip = new GZipStream(await request.Content!.ReadAsStreamAsync(cancellationToken), CompressionMode.Decompress);
                Received.Enqueue((await JsonSerializer.DeserializeAsync(gzip, RuntimeLensJsonContext.Default.TelemetryIngestBatch, cancellationToken))!);
            }
            return new HttpResponseMessage(status);
        }
    }

    private static CollectorExporter CreateExporter(Collector collector, int maxQueuedBatches = 200, int maxItems = 10)
        => new(new CollectorExportOptions { Endpoint = new Uri("http://collector/ingest"), MaxQueuedBatches = maxQueuedBatches }, collector, maxItems);

    private static TelemetryBatch Batch(int id)
    {
        var batch = new TelemetryBatch();
        batch.Traces.Add(new TraceSnapshot { TraceId = "t", SpanId = id.ToString(), OperationName = "GET /" });
        return batch;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 400 && !condition(); i++) await Task.Delay(25, TestContext.Current.CancellationToken);
        condition().Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(503)]
    public async Task Outage_ShouldDelayTelemetryWithoutLosingIt(int failure)
    {
        var collector = new Collector(request => request <= 2 ? (HttpStatusCode)failure : HttpStatusCode.Accepted);
        await using var exporter = CreateExporter(collector);

        for (var i = 0; i < 30; i++) exporter.Enqueue(Batch(i), Options);
        await WaitForAsync(() => collector.ReceivedIds.Count() == 30);

        collector.ReceivedIds.Should().Equal(Enumerable.Range(0, 30).Select(i => i.ToString()), "the order is kept");
        collector.Received.Count.Should().BeLessThan(10, "waiting batches are merged");
        collector.Received.Should().OnlyContain(b => b.ServiceName == "Shop" && b.Traces.Count <= 10);
        exporter.GetStatus().DroppedBatches.Should().Be(0);
    }

    [Fact]
    public async Task FullQueue_ShouldDropTheOldestTelemetry()
    {
        var isAvailable = false;
        var collector = new Collector(_ => Volatile.Read(ref isAvailable) ? HttpStatusCode.Accepted : HttpStatusCode.ServiceUnavailable);
        await using var exporter = CreateExporter(collector, maxQueuedBatches: 2, maxItems: 1);

        exporter.Enqueue(Batch(0), Options);
        await WaitForAsync(() => collector.Requests > 0);
        for (var i = 1; i <= 5; i++) exporter.Enqueue(Batch(i), Options);
        Volatile.Write(ref isAvailable, true);

        await WaitForAsync(() => collector.Received.Count == 3);
        collector.ReceivedIds.Should().Equal("0", "4", "5");
        exporter.GetStatus().DroppedBatches.Should().Be(3);
    }

    [Fact]
    public async Task RejectedBatch_ShouldNotBlockTheFollowingOnes()
    {
        var collector = new Collector(request => request == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.Accepted);
        await using var exporter = CreateExporter(collector, maxItems: 1);

        exporter.Enqueue(Batch(0), Options);
        exporter.Enqueue(Batch(1), Options);

        await WaitForAsync(() => collector.Received.Count == 1);
        collector.ReceivedIds.Should().Equal("1");
        exporter.GetStatus().DroppedBatches.Should().Be(1);
    }

    [Fact]
    public async Task Ingestion_ShouldWaitForAFullQueueInsteadOfDroppingTelemetry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var gate = new SemaphoreSlim(0);
        var stored = 0;
        await using var pipeline = new TelemetryPipeline(new PipelineOptions { QueueCapacity = 100, BatchSize = 10, FlushIntervalMs = 50 }, _ => { }, async (batch, token) =>
        {
            await gate.WaitAsync(token);
            Interlocked.Add(ref stored, batch.TotalCount);
        });

        async Task<bool> SendAsync(int count, int waitMs)
        {
            if (!await pipeline.TryReserveAsync(count, TimeSpan.FromMilliseconds(waitMs), ct)) return false;
            for (var i = 0; i < count; i++) pipeline.TryEnqueue(TelemetryEnvelope.FromTrace(new TraceSnapshot { TraceId = "t", SpanId = i.ToString() }));
            pipeline.ReleaseReservation(count);
            return true;
        }

        (await SendAsync(10, 0)).Should().BeTrue();
        await WaitForAsync(() => pipeline.GetStats().CurrentQueueDepth == 0);
        (await SendAsync(80, 0)).Should().BeTrue();
        (await SendAsync(50, 100)).Should().BeFalse("storage is blocked and the queue has no room");

        var waiting = SendAsync(50, 10_000);
        gate.Release(1000);
        (await waiting).Should().BeTrue();
        await pipeline.FlushAsync(TimeSpan.FromSeconds(5), ct);

        stored.Should().Be(140);
        pipeline.GetStats().DroppedCount.Should().Be(0);
    }

    [Fact]
    public async Task Pipeline_ShouldCollectATrickleOfItemsIntoFewBatches()
    {
        var batches = new ConcurrentQueue<int>();
        await using var pipeline = new TelemetryPipeline(new PipelineOptions { FlushIntervalMs = 1000 }, _ => { }, (batch, _) =>
        {
            batches.Enqueue(batch.TotalCount);
            return default;
        });

        for (var i = 0; i < 20; i++)
        {
            pipeline.TryEnqueue(TelemetryEnvelope.FromTrace(new TraceSnapshot { TraceId = "t", SpanId = i.ToString() }));
            await Task.Delay(40, TestContext.Current.CancellationToken);
        }
        await pipeline.FlushAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        batches.Sum().Should().Be(20);
        batches.Count.Should().BeLessThanOrEqualTo(5);
        pipeline.GetStats().LastFlushUtc.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Pipeline_ShouldWriteABacklogInFewLargeBatches()
    {
        var batches = new ConcurrentQueue<int>();
        using var gate = new SemaphoreSlim(0);
        await using var pipeline = new TelemetryPipeline(new PipelineOptions { BatchSize = 10, FlushIntervalMs = 50 }, _ => { }, async (batch, token) =>
        {
            batches.Enqueue(batch.TotalCount);
            await gate.WaitAsync(token);
        });

        void Enqueue(int count)
        {
            for (var i = 0; i < count; i++) pipeline.TryEnqueue(TelemetryEnvelope.FromTrace(new TraceSnapshot { TraceId = "t", SpanId = i.ToString() }));
        }

        Enqueue(10);
        await WaitForAsync(() => batches.Count == 1);
        Enqueue(900);
        gate.Release(1000);
        await pipeline.FlushAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        batches.Should().Equal(10, 320, 320, 260);
    }

    [Fact]
    public async Task LargeBatches_ShouldBeSentInParts()
    {
        var collector = new Collector(_ => HttpStatusCode.Accepted);
        await using var exporter = CreateExporter(collector);
        var large = new TelemetryBatch();
        for (var i = 0; i < 95; i++) large.Traces.Add(new TraceSnapshot { TraceId = "t", SpanId = i.ToString(), OperationName = "GET /" });

        exporter.Enqueue(large, Options);
        await WaitForAsync(() => collector.ReceivedIds.Count() == 95);

        collector.ReceivedIds.Should().Equal(Enumerable.Range(0, 95).Select(i => i.ToString()));
        collector.Received.Should().OnlyContain(b => b.Traces.Count <= 10);
    }

    [Fact]
    public void TelemetryIds_ShouldBeUniqueAndIncreaseOverTime()
    {
        var ids = new List<string>();
        for (var i = 0; i < 100; i++)
        {
            ids.Add(new LogRecord().Id);
            if (i % 25 == 0) Thread.Sleep(2);
        }

        ids.Should().OnlyHaveUniqueItems().And.OnlyContain(id => id.Length == 32);
        ids.Should().BeInAscendingOrder(StringComparer.Ordinal);
    }
}
