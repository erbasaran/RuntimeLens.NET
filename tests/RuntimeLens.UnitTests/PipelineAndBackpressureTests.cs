using AwesomeAssertions;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using Xunit;

namespace RuntimeLens.UnitTests;

public class PipelineAndBackpressureTests
{
    [Fact]
    public async Task GracefulShutdown_ShouldDrainPendingQueuedEventsBeforeCompleting()
    {
        var ct = TestContext.Current.CancellationToken;
        var opts = new RuntimeLensOptions();
        opts.Pipeline.BatchSize = 20;
        opts.Pipeline.FlushIntervalMs = 200;
        opts.Pipeline.ShutdownFlushTimeoutMs = 5000;

        var storage = new Storage.InMemoryStorageProvider(opts.Storage, opts.Retention);
        var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(opts), storage);

        for (var i = 0; i < 60; i++)
        {
            engine.CaptureSnapshot(new TraceSnapshot
            {
                TraceId = $"drain-trace-{i}",
                SpanId = $"drain-span-{i}",
                OperationName = $"Op-{i}",
                DurationMs = 5
            });
        }

        await engine.DisposeAsync();

        var stored = await storage.GetTracesAsync(100, cancellationToken: ct);
        stored.Should().HaveCount(60);
        engine.GetPipelineStats().ProcessedCount.Should().Be(60);
    }

    [Fact]
    public async Task QueueSaturation_DropNewest_ShouldCountDropsAndNeverBlockOrThrow()
    {
        var ct = TestContext.Current.CancellationToken;
        var slowStore = new SlowFailingStorage(delayMs: 40, failFirstAttempts: 0);
        var opts = new RuntimeLensOptions();
        opts.Pipeline.QueueCapacity = 16;
        opts.Pipeline.BatchSize = 4;
        opts.Pipeline.DropPolicy = QueueFullPolicy.DropNewest;

        await using var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(opts), slowStore);

        for (var i = 0; i < 200; i++)
        {
            engine.CaptureSnapshot(new TraceSnapshot
            {
                TraceId = $"sat-{i}",
                SpanId = $"sat-s-{i}",
                OperationName = "HighVolumeOp"
            });
        }

        await Task.Delay(120, ct);
        var stats = engine.GetPipelineStats();
        stats.DroppedCount.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task StorageFailure_ShouldRetryAndIsolatePermanentFailuresWithoutCrashingHost()
    {
        var ct = TestContext.Current.CancellationToken;
        var flakyStore = new SlowFailingStorage(delayMs: 1, failFirstAttempts: 1);
        var opts = new RuntimeLensOptions();
        opts.Pipeline.MaxRetryAttempts = 2;
        opts.Pipeline.RetryDelayMs = 15;
        opts.Pipeline.FlushIntervalMs = 50;

        await using (var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(opts), flakyStore))
        {
            engine.CaptureSnapshot(new TraceSnapshot { TraceId = "retry-1", SpanId = "retry-s1", OperationName = "RetryOp" });
            await engine.FlushAsync(TimeSpan.FromSeconds(2), ct);
            await Task.Delay(150, ct);
        }

        flakyStore.StoredCount.Should().Be(1);

        // Permanent failure must not throw
        var brokenStore = new SlowFailingStorage(delayMs: 1, failFirstAttempts: 999);
        await using (var engine2 = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(opts), brokenStore))
        {
            engine2.CaptureSnapshot(new TraceSnapshot { TraceId = "broken-1", SpanId = "broken-s1", OperationName = "BrokenOp" });
            await Task.Delay(200, ct);
            engine2.GetPipelineStats().FailedCount.Should().BeGreaterThanOrEqualTo(1);
        }
    }

    [Fact]
    public async Task HighConcurrency_ParallelScopesLogsMetrics_ShouldStayThreadSafe()
    {
        var ct = TestContext.Current.CancellationToken;
        var opts = new RuntimeLensOptions();
        opts.Pipeline.QueueCapacity = 10000;
        opts.Pipeline.BatchSize = 64;
        opts.Pipeline.FlushIntervalMs = 50;

        await using var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(opts));

        var tasks = Enumerable.Range(0, 16).Select(worker => Task.Run(async () =>
        {
            for (var i = 0; i < 25; i++)
            {
                using var root = engine.StartScope($"Worker-{worker}-Op-{i}", "Stress");
                root.AddTag("worker", worker.ToString());
                engine.RecordLog($"Worker {worker} iteration {i}");
                engine.Metrics.Counter("stress.ops").Increment();

                var childTasks = Enumerable.Range(0, 2).Select(c => Task.Run(() =>
                {
                    using var child = engine.StartScope($"Child-{c}", "Sub");
                    child.AddTag("child", c.ToString());
                }, ct));
                await Task.WhenAll(childTasks);
            }
        }, ct)).ToArray();

        await Task.WhenAll(tasks);
        await engine.FlushAsync(TimeSpan.FromSeconds(3), ct);
        await Task.Delay(100, ct);

        var stats = engine.GetPipelineStats();
        stats.FailedCount.Should().Be(0);
        stats.ProcessedCount.Should().BeGreaterThan(400);
    }

    [Fact]
    public void InvalidConfiguration_ShouldThrowArgumentOutOfRangeException()
    {
        var opts1 = new RuntimeLensOptions();
        opts1.Sampling.Rate = 1.5;
        Action act1 = () => opts1.Validate();
        act1.Should().Throw<ArgumentOutOfRangeException>();

        var opts2 = new RuntimeLensOptions();
        opts2.Pipeline.QueueCapacity = 4;
        Action act2 = () => opts2.Validate();
        act2.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task FeatureFlags_Plugins_Filters_AndSamplingStrategy_ShouldBeEnforced()
    {
        var ct = TestContext.Current.CancellationToken;
        var plugin = new RecordingPlugin();
        var filter = new PrefixFilter("IgnoredByCustomFilter");
        var sampler = new DenySpecificSampler("DroppedByStrategy");

        var opts = new RuntimeLensOptions
        {
            EnableMemoryTracking = false,
            EnableGcTracking = false
        };
        opts.Pipeline.FlushIntervalMs = 50;

        await using var engine = new RuntimeLensEngine(
            Microsoft.Extensions.Options.Options.Create(opts),
            samplingStrategy: sampler,
            filters: new[] { filter },
            plugins: new[] { plugin });

        await engine.InitializePluginsAsync(ct);
        plugin.Initialized.Should().BeTrue();

        using (var ignored = engine.StartScope("IgnoredByCustomFilter.Op"))
        {
            ignored.TraceId.Should().BeEmpty(); // NoOpSpanScope
        }

        using (engine.StartScope("DroppedByStrategy")) { }

        using (var kept = engine.StartScope("AllowedOp", "Business"))
        {
            var buf = new byte[512 * 1024];
            Array.Fill(buf, (byte)1);
        }

        await engine.FlushAsync(TimeSpan.FromSeconds(2), ct);
        await Task.Delay(100, ct);

        var traces = await engine.Storage.GetTracesAsync(20, cancellationToken: ct);
        traces.Should().ContainSingle(t => t.OperationName == "AllowedOp");
        traces[0].MemoryAllocatedBytes.Should().Be(0); // EnableMemoryTracking = false honored
        traces[0].Gen0Collections.Should().Be(0);      // EnableGcTracking = false honored
        plugin.CapturedCount.Should().Be(1);
    }

    [Fact]
    public void TracingDisabled_ShouldReturnNoOpScopeWithZeroOverhead()
    {
        var opts = new RuntimeLensOptions { EnableTracing = false };
        using var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(opts));
        using var scope = engine.StartScope("DisabledOp");
        scope.TraceId.Should().BeEmpty();
        scope.SpanId.Should().BeEmpty();
    }

    private sealed class SlowFailingStorage : IStorageProvider
    {
        private readonly int _delayMs;
        private readonly int _failFirstAttempts;
        private int _attempts;
        private int _stored;
        public int StoredCount => Volatile.Read(ref _stored);

        public SlowFailingStorage(int delayMs, int failFirstAttempts)
        {
            _delayMs = delayMs;
            _failFirstAttempts = failFirstAttempts;
        }

        public async ValueTask StoreAsync(TraceSnapshot snapshot, CancellationToken cancellationToken = default)
        {
            if (_delayMs > 0) await Task.Delay(_delayMs, cancellationToken);
            if (Interlocked.Increment(ref _attempts) <= _failFirstAttempts)
                throw new IOException("Simulated transient storage failure");
            Interlocked.Increment(ref _stored);
        }

        public ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesAsync(int limit = 100, int offset = 0, CancellationToken cancellationToken = default)
            => new(Array.Empty<TraceSnapshot>());
        public ValueTask<PagedQueryResult<TraceSnapshot>> QueryTracesAsync(TraceQueryOptions queryOptions, CancellationToken cancellationToken = default)
            => new(new PagedQueryResult<TraceSnapshot>());
        public ValueTask<TraceSnapshot?> GetTraceByIdAsync(string traceId, CancellationToken cancellationToken = default)
            => new((TraceSnapshot?)null);
        public ValueTask<IReadOnlyList<TraceSnapshot>> SearchTracesAsync(string query, CancellationToken cancellationToken = default)
            => new(Array.Empty<TraceSnapshot>());
        public ValueTask ClearAsync(CancellationToken cancellationToken = default) => default;
    }

    private sealed class RecordingPlugin : IPlugin
    {
        public string Name => "RecordingPlugin";
        public bool Initialized { get; private set; }
        public int CapturedCount;

        public ValueTask InitializeAsync(IRuntimeLens runtimeLens, CancellationToken cancellationToken = default)
        {
            Initialized = true;
            return default;
        }

        public ValueTask OnTraceCapturedAsync(TraceSnapshot snapshot, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref CapturedCount);
            return default;
        }
    }

    private sealed class PrefixFilter(string prefix) : IRuntimeLensFilter
    {
        public bool ShouldIgnore(string operationName, string category)
            => operationName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class DenySpecificSampler(string deniedOp) : ISamplingStrategy
    {
        public bool ShouldSample(string operationName)
            => !string.Equals(operationName, deniedOp, StringComparison.OrdinalIgnoreCase);
    }
}
