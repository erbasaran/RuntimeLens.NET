using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using RuntimeLens;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Security;
using RuntimeLens.Storage;
using RuntimeLens.Storage.SQLite;

// The in-process toolchain runs on every .NET version, including those which BenchmarkDotNet does not know yet.
var job = Job.ShortRun.WithToolchain(InProcessEmitToolchain.Instance);
BenchmarkSwitcher.FromAssembly(typeof(RuntimeLensBenchmarks).Assembly).Run(args, DefaultConfig.Instance.AddJob(job));

[MemoryDiagnoser]
public class RuntimeLensBenchmarks : IDisposable
{
    private RuntimeLensEngine _disabledEngine = null!;
    private RuntimeLensEngine _enabledEngine = null!;
    private RuntimeLensEngine _sampledZeroEngine = null!;
    private SensitiveDataMasker _masker = null!;
    private InMemoryStorageProvider _inMemoryStore = null!;
    private JsonLinesStorageProvider _jsonlStore = null!;
    private SqliteStorageProvider _sqliteStore = null!;
    private string _tempDir = string.Empty;
    private TraceSnapshot[] _batch100 = null!;
    private TraceSnapshot[] _batch1000 = null!;
    private TraceSnapshot[][] _batches = null!;
    private int _nextBatch;

    [GlobalSetup]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"rl-bench-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        var disabledOpts = new RuntimeLensOptions { EnableTracing = false, EnableMetrics = false, EnableLogging = false };
        _disabledEngine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(disabledOpts));

        var enabledOpts = new RuntimeLensOptions();
        enabledOpts.Pipeline.QueueCapacity = 50000;
        _enabledEngine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(enabledOpts));

        var zeroSampleOpts = new RuntimeLensOptions();
        zeroSampleOpts.Sampling.Rate = 0.0;
        _sampledZeroEngine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(zeroSampleOpts));

        _masker = new SensitiveDataMasker(new MaskingOptions());

        _inMemoryStore = new InMemoryStorageProvider(new StorageOptions { MaxSnapshotsInMemory = 10000 });
        _jsonlStore = new JsonLinesStorageProvider(new StorageOptions
        {
            Mode = StorageMode.File,
            FilePath = Path.Combine(_tempDir, "bench.jsonl"),
            MaxSnapshotsInMemory = 10000
        });
        _sqliteStore = new SqliteStorageProvider(new SqliteStorageOptions
        {
            FilePath = Path.Combine(_tempDir, "bench.db"),
            EnableWalMode = true
        });

        static TraceSnapshot[] CreateBatch(int count) => Enumerable.Range(0, count).Select(i => new TraceSnapshot
        {
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16],
            OperationName = $"GET /api/orders/{i}",
            Endpoint = "GET /api/orders/{id}",
            Category = "HTTP",
            ServiceName = "BenchService",
            Environment = "Production",
            DurationMs = 12.5 + (i % 50),
            MemoryAllocatedBytes = 2048
        }).ToArray();
        _batch100 = CreateBatch(100);
        _batch1000 = CreateBatch(1000);
        // More spans than the stores keep in memory, so that no span is stored again while it is still present.
        _batches = Enumerable.Range(0, 200).Select(_ => CreateBatch(100)).ToArray();

        // Pre-seed storage for query benchmarks
        for (var b = 0; b < 10; b++)
        {
            var chunk = Enumerable.Range(0, 100).Select(i => new TraceSnapshot
            {
                TraceId = $"seed-{b}-{i}",
                SpanId = $"seed-s-{b}-{i}",
                OperationName = $"GET /api/items/{i}",
                Endpoint = "GET /api/items/{id}",
                Category = "HTTP",
                ServiceName = "BenchService",
                DurationMs = 10 + i,
                StartTimestampUtc = DateTime.UtcNow.AddMinutes(-i)
            }).ToArray();

            _inMemoryStore.StoreTracesBatchAsync(chunk).AsTask().GetAwaiter().GetResult();
            _sqliteStore.StoreTracesBatchAsync(chunk).AsTask().GetAwaiter().GetResult();
        }
    }

    [Benchmark(Description = "Scope lifecycle (Monitoring Disabled)")]
    public void Scope_MonitoringDisabled()
    {
        using var scope = _disabledEngine.StartScope("GET /api/orders/1", "HTTP");
        scope.AddTag("http.method", "GET");
    }

    [Benchmark(Description = "Scope lifecycle (Monitoring Enabled)")]
    public void Scope_MonitoringEnabled()
    {
        using var scope = _enabledEngine.StartScope("GET /api/orders/1", "HTTP");
        scope.AddTag("http.method", "GET");
        scope.AddTag("http.status_code", "200");
    }

    [Benchmark(Description = "Log entry with two properties")]
    public void Log_Record() => _enabledEngine.RecordLog(new LogRecord
    {
        Severity = LogSeverity.Information,
        Category = "Orders",
        Message = "Order 42 with 20 lines loaded",
        Properties = { ["OrderId"] = "42", ["Lines"] = "20" }
    });

    [Benchmark(Description = "Scope lifecycle (0% Sampling)")]
    public void Scope_ZeroSampling()
    {
        using var scope = _sampledZeroEngine.StartScope("GET /api/orders/1", "HTTP");
        scope.AddTag("http.method", "GET");
    }

    [Benchmark(Description = "Custom Metrics (Counter + Gauge + Histogram)")]
    public void CustomMetrics_Record()
    {
        _enabledEngine.Metrics.Counter("bench.requests", "count").Increment();
        _enabledEngine.Metrics.Gauge("bench.queue", "items").Set(42);
        _enabledEngine.Metrics.Histogram("bench.latency", "ms").Record(18.5);
    }

    [Benchmark(Description = "SensitiveDataMasker (SQL + Bearer + ConnString)")]
    public string SensitiveDataMasking()
    {
        var sql = _masker.MaskSql("SELECT * FROM Users WHERE Email = 'alice@example.com' AND Password = 'secret'");
        var url = _masker.MaskUrl("https://api.local/orders?token=abc123&page=1");
        return sql + url;
    }

    [Benchmark(Description = "InMemory Batch Store (100 traces)")]
    public ValueTask InMemory_StoreBatch100() => _inMemoryStore.StoreTracesBatchAsync(_batches[_nextBatch++ % _batches.Length]);

    [Benchmark(Description = "JSONL Batch Store (100 traces)")]
    public ValueTask Jsonl_StoreBatch100() => _jsonlStore.StoreTracesBatchAsync(_batches[_nextBatch++ % _batches.Length]);

    [Benchmark(Description = "SQLite WAL Batch Store (100 traces)")]
    public ValueTask Sqlite_StoreBatch100() => _sqliteStore.StoreTracesBatchAsync(WithNewIds(_batch100));

    [Benchmark(Description = "SQLite WAL Batch Store (1000 traces)")]
    public ValueTask Sqlite_StoreBatch1000() => _sqliteStore.StoreTracesBatchAsync(WithNewIds(_batch1000));

    // Storing the same spans again would only replace rows, which is not what happens in production.
    private static TraceSnapshot[] WithNewIds(TraceSnapshot[] batch)
    {
        foreach (var span in batch)
        {
            span.TraceId = Guid.NewGuid().ToString("N");
            span.SpanId = span.TraceId.Substring(16);
            span.StartTimestampUtc = DateTime.UtcNow;
        }
        return batch;
    }

    [Benchmark(Description = "InMemory Paginated Query (1000 traces)")]
    public ValueTask<PagedQueryResult<TraceSnapshot>> InMemory_Query1000()
        => _inMemoryStore.QueryTracesAsync(new TraceQueryOptions { Page = 1, PageSize = 25, SortBy = "Duration", SortDescending = true });

    [Benchmark(Description = "SQLite Indexed Paginated Query (1000 traces)")]
    public ValueTask<PagedQueryResult<TraceSnapshot>> Sqlite_Query1000()
        => _sqliteStore.QueryTracesAsync(new TraceQueryOptions { Page = 1, PageSize = 25, SortBy = "Duration", SortDescending = true });

    [GlobalCleanup]
    public void Dispose()
    {
        _disabledEngine?.Dispose();
        _enabledEngine?.Dispose();
        _sampledZeroEngine?.Dispose();
        _jsonlStore?.Dispose();
        _sqliteStore?.Dispose();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }
}
