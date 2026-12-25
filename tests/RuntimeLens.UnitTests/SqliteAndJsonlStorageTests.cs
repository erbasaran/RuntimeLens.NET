using AwesomeAssertions;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Storage;
using RuntimeLens.Storage.SQLite;
using Xunit;

namespace RuntimeLens.UnitTests;

public class SqliteAndJsonlStorageTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"runtimelens-test-{Guid.NewGuid():N}");

    public SqliteAndJsonlStorageTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task SqliteStorageProvider_ShouldPersistAllTelemetryTypesAcrossRestartAndSupportQueries()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbPath = Path.Combine(_tempDir, "telemetry.db");

        using (var store1 = new SqliteStorageProvider(new SqliteStorageOptions { FilePath = dbPath, EnableWalMode = true }))
        {
            await store1.StoreTracesBatchAsync(new[]
            {
                new TraceSnapshot
                {
                    TraceId = "sql-trace-1",
                    SpanId = "sql-span-root",
                    OperationName = "GET /api/orders/42",
                    Endpoint = "GET /api/orders/{id}",
                    Category = "HTTP",
                    ServiceName = "OrdersApi",
                    Environment = "Production",
                    DurationMs = 142.5,
                    MemoryAllocatedBytes = 8192,
                    HttpStatusCode = 200,
                    Tags = new List<DiagnosticTag> { new("order.id", "42") }
                },
                new TraceSnapshot
                {
                    TraceId = "sql-trace-1",
                    SpanId = "sql-span-child",
                    ParentSpanId = "sql-span-root",
                    OperationName = "SQL OrdersDb",
                    Category = "SQL",
                    ServiceName = "OrdersApi",
                    Environment = "Production",
                    DurationMs = 35.2,
                    SqlDetails = new SqlDiagnosticInfo { CommandText = "SELECT * FROM Orders WHERE Id = '?'", Database = "OrdersDb", DurationMs = 35.2 }
                }
            }, ct);

            await store1.StoreLogsBatchAsync(new[]
            {
                new LogRecord { Severity = LogSeverity.Error, Category = "OrdersController", Message = "Payment gateway timeout", TraceId = "sql-trace-1", ServiceName = "OrdersApi" },
                new LogRecord { Severity = LogSeverity.Information, Category = "OrdersController", Message = "Order created successfully", TraceId = "sql-trace-1", ServiceName = "OrdersApi" }
            }, ct);

            await store1.StoreMetricsBatchAsync(new[]
            {
                new MetricPoint { Name = "orders.created", Type = MetricType.Counter, Value = 15, Unit = "count", ServiceName = "OrdersApi" }
            }, ct);

            await store1.StoreRuntimeSnapshotsBatchAsync(new[]
            {
                new RuntimeMetricsSnapshot { CpuUsagePercent = 22.5, WorkingSetBytes = 128 * 1024 * 1024, ManagedHeapBytes = 42 * 1024 * 1024, ServiceName = "OrdersApi" }
            }, ct);

            var alert = new DiagnosticAlert { Id = "alert-sqlite-1", RuleId = "RL001", RuleName = "Slow", Message = "Slow req", Severity = AlertSeverity.Warning, TraceId = "sql-trace-1" };
            await store1.StoreAlertAsync(alert, ct);
            (await store1.UpdateAlertStateAsync("alert-sqlite-1", AlertState.Acknowledged, "ops-admin", ct)).Should().BeTrue();

            await store1.SaveDashboardAsync(new DashboardDefinition
            {
                Id = "custom-sla",
                Name = "Orders SLA Dashboard",
                Widgets = new List<DashboardWidgetDefinition> { new() { Id = "w1", Title = "Latency", Type = WidgetType.LineChart, DataSource = WidgetDataSource.LatencySeries } }
            }, ct);
        }

        // Re-open database to verify true persistence across restarts
        using (var store2 = new SqliteStorageProvider(new SqliteStorageOptions { FilePath = dbPath }))
        {
            var spans = await store2.GetTraceSpansAsync("sql-trace-1", ct);
            spans.Should().HaveCount(2);

            var root = await store2.GetTraceByIdAsync("sql-trace-1", ct);
            root.Should().NotBeNull();
            root!.Tags.Should().Contain(t => t.Key == "order.id" && t.Value == "42");

            var errorLogs = await store2.QueryLogsAsync(new LogQueryOptions { Query = "gateway", OnlyErrors = true }, ct);
            errorLogs.Items.Should().ContainSingle(l => l.Message.Contains("Payment gateway timeout"));

            var metricNames = await store2.GetMetricNamesAsync(ct);
            metricNames.Should().Contain("orders.created");

            var rtSnaps = await store2.GetRuntimeSnapshotsAsync(null, null, "OrdersApi", null, null, 10, ct);
            rtSnaps.Should().ContainSingle(r => r.CpuUsagePercent == 22.5);

            var alerts = await store2.QueryAlertsAsync(new AlertQueryOptions { State = AlertState.Acknowledged }, ct);
            alerts.Should().ContainSingle(a => a.AcknowledgedBy == "ops-admin");

            var dash = await store2.GetDashboardByIdAsync("custom-sla", ct);
            dash.Should().NotBeNull();
            dash!.Widgets.Should().ContainSingle();

            var stats = await store2.GetStorageStatsAsync(ct);
            stats.ProviderName.Should().Be("SQLite");
            stats.TraceCount.Should().Be(2);
            stats.LogCount.Should().Be(2);
            stats.EstimatedSizeBytes.Should().BeGreaterThan(0);

            // Retention purge should delete expired items
            await store2.StoreTracesBatchAsync(new[]
            {
                new TraceSnapshot { TraceId = "old-trace", SpanId = "old-span", OperationName = "OldOp", StartTimestampUtc = DateTime.UtcNow.AddDays(-10) }
            }, ct);

            await store2.PurgeExpiredAsync(new RetentionPolicy { Traces = TimeSpan.FromDays(3) }, ct);
            (await store2.GetTraceByIdAsync("old-trace", ct)).Should().BeNull();
            (await store2.GetTraceByIdAsync("sql-trace-1", ct)).Should().NotBeNull();
        }
    }

    [Fact]
    public async Task SqliteStorageProvider_ConcurrentReadsAndWrites_ShouldSucceedUnderWalMode()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbPath = Path.Combine(_tempDir, "concurrent.db");
        using var store = new SqliteStorageProvider(new SqliteStorageOptions { FilePath = dbPath, EnableWalMode = true });

        var writers = Enumerable.Range(0, 8).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < 10; i++)
            {
                await store.StoreTracesBatchAsync(new[]
                {
                    new TraceSnapshot { TraceId = $"cw-{w}-{i}", SpanId = $"cs-{w}-{i}", OperationName = $"ConcurrentOp-{w}" }
                }, ct);
            }
        }, ct));

        var readers = Enumerable.Range(0, 4).Select(readerIdx => Task.Run(async () =>
        {
            for (var i = 0; i < 10; i++)
            {
                _ = await store.QueryTracesAsync(new TraceQueryOptions { Page = 1, PageSize = 10 }, ct);
            }
        }, ct));

        await Task.WhenAll(writers.Concat(readers));
        var stats = await store.GetStorageStatsAsync(ct);
        stats.TraceCount.Should().Be(80);
    }

    [Fact]
    public async Task JsonLinesStorageProvider_ShouldRotateArchivesAndTolerateCorruptedLines()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(_tempDir, "rotating-traces.jsonl");

        using (var store = new JsonLinesStorageProvider(new StorageOptions
        {
            Mode = StorageMode.File,
            FilePath = path,
            MaxFileSizeBytes = 1024, // Tiny threshold to force rotation
            MaxArchivedFiles = 2,
            EnableRotation = true
        }))
        {
            for (var i = 0; i < 20; i++)
            {
                await store.StoreAsync(new TraceSnapshot
                {
                    TraceId = $"rot-{i}",
                    SpanId = $"rot-s-{i}",
                    OperationName = $"POST /api/payload/{i}",
                    Tags = new List<DiagnosticTag> { new("payload", new string('x', 200)) }
                }, ct);
            }
        }

        // Verify archives were created and pruned to at most MaxArchivedFiles
        var files = Directory.GetFiles(_tempDir, "rotating-traces*.jsonl");
        files.Length.Should().BeGreaterThanOrEqualTo(2);
        files.Length.Should().BeLessThanOrEqualTo(3); // 1 active + up to 2 archives

        // Append corrupted line and ensure reload survives cleanly
        await File.AppendAllTextAsync(path, "{not-valid-json\n", ct);
        using var reloaded = new JsonLinesStorageProvider(new StorageOptions { FilePath = path });
        var loaded = await reloaded.GetTracesAsync(100, cancellationToken: ct);
        loaded.Should().NotBeEmpty();
    }

    [Fact]
    public async Task RetentionOptions_KeepForDays30_ShouldPurgeOlderThan30DaysInSqliteAndKeepRecent()
    {
        var ct = TestContext.Current.CancellationToken;
        var opts = new RuntimeLensOptions();
        opts.Retention.KeepForDays(30);

        opts.Retention.Traces.Should().Be(TimeSpan.FromDays(30));
        opts.Retention.Logs.Should().Be(TimeSpan.FromDays(30));
        opts.Retention.Metrics.Should().Be(TimeSpan.FromDays(30));
        opts.Retention.RuntimeSnapshots.Should().Be(TimeSpan.FromDays(30));
        opts.Retention.Alerts.Should().Be(TimeSpan.FromDays(30));

        var dbPath = Path.Combine(_tempDir, "retention-30d.db");
        using var store = new SqliteStorageProvider(new SqliteStorageOptions { FilePath = dbPath });

        var oldTs = DateTime.UtcNow.AddDays(-35);
        var recentTs = DateTime.UtcNow.AddDays(-5);

        await store.StoreTracesBatchAsync(new[]
        {
            new TraceSnapshot { TraceId = "old-35d", SpanId = "old-s", OperationName = "GET /old", StartTimestampUtc = oldTs },
            new TraceSnapshot { TraceId = "keep-5d", SpanId = "keep-s", OperationName = "GET /recent", StartTimestampUtc = recentTs }
        }, ct);

        await store.StoreLogsBatchAsync(new[]
        {
            new LogRecord { Message = "Expired log 35d ago", TimestampUtc = oldTs },
            new LogRecord { Message = "Active log 5d ago", TimestampUtc = recentTs }
        }, ct);

        await store.PurgeExpiredAsync(opts.Retention.ToPersistentPolicy(), ct);

        var traces = await store.GetTracesAsync(10, cancellationToken: ct);
        traces.Should().ContainSingle(t => t.TraceId == "keep-5d");

        var logs = await store.QueryLogsAsync(new LogQueryOptions { Page = 1, PageSize = 10 }, ct);
        logs.Items.Should().ContainSingle(l => l.Message == "Active log 5d ago");
    }

    [Fact]
    public void RetentionOptions_FluentTimeDiskAndHighVolumePreset_ShouldValidateAndUseSingleSourceOfTruth()
    {
        var combined = new RuntimeLensOptions();
        combined.UseHighVolumePreset(retentionDays: 365, maxDiskGb: 50);
        combined.Validate();

        combined.Retention.EnforceTimeRetention.Should().BeTrue();
        combined.Retention.EnforceRowCaps.Should().BeFalse();
        combined.Retention.Traces.Should().Be(TimeSpan.FromDays(365));
        combined.Retention.MaxDiskBytes.Should().Be(50L * 1024 * 1024 * 1024);
        combined.Pipeline.QueueCapacity.Should().Be(50_000);
        combined.Pipeline.BatchSize.Should().Be(512);

        var sizeOnly = new RuntimeLensOptions();
        sizeOnly.Retention.UnlimitedTime().MaxDiskSizeMb(256);
        sizeOnly.Validate();
        var persistentPolicy = sizeOnly.Retention.ToPersistentPolicy();
        persistentPolicy.EnforceTimeRetention.Should().BeFalse();
        persistentPolicy.EnforceRowCaps.Should().BeFalse();
        persistentPolicy.MaxDiskBytes.Should().Be(256L * 1024 * 1024);
        persistentPolicy.DiskLowWatermarkRatio.Should().Be(0.85);

        var timeOnly = new RuntimeLensOptions();
        timeOnly.Retention.KeepForDays(90).UnlimitedDisk();
        timeOnly.Validate();
        timeOnly.Retention.ToPersistentPolicy().MaxDiskBytes.Should().Be(0);
    }

    [Fact]
    public async Task SqliteStorageProvider_DailyTimePartitioning_ShouldDropExpiredShardsInstantlyAndAggregateHourlyRollups()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbPath = Path.Combine(_tempDir, "partitioned.db");
        var now = DateTime.UtcNow;
        var day400Ago = now.AddDays(-400);
        var day10Ago = now.AddDays(-10);

        using (var store = new SqliteStorageProvider(new SqliteStorageOptions
        {
            FilePath = dbPath,
            EnableWalMode = true,
            EnableTimePartitioning = true,
            EnablePayloadCompression = true
        }))
        {
            var bigTag = new string('A', 900); // Triggers transparent GZip payload compression
            await store.StoreTracesBatchAsync(new[]
            {
                new TraceSnapshot { TraceId = "t-400d", SpanId = "s-400d", OperationName = "GET /legacy", Endpoint = "GET /legacy", Category = "HTTP", ServiceName = "Billing", DurationMs = 120, HttpStatusCode = 200, StartTimestampUtc = day400Ago, Tags = new List<DiagnosticTag> { new("blob", bigTag) } },
                new TraceSnapshot { TraceId = "t-10d", SpanId = "s-10d", OperationName = "GET /orders", Endpoint = "GET /orders", Category = "HTTP", ServiceName = "Billing", DurationMs = 640, HttpStatusCode = 500, StartTimestampUtc = day10Ago, Tags = new List<DiagnosticTag> { new("blob", bigTag) } },
                new TraceSnapshot { TraceId = "t-now", SpanId = "s-now", OperationName = "GET /orders", Endpoint = "GET /orders", Category = "HTTP", ServiceName = "Billing", DurationMs = 45, HttpStatusCode = 200, StartTimestampUtc = now, Tags = new List<DiagnosticTag> { new("blob", bigTag) } }
            }, ct);

            var statsBefore = await store.GetStorageStatsAsync(ct);
            statsBefore.PartitionCount.Should().Be(3);
            statsBefore.TraceCount.Should().Be(3);

            // Compressed payload must round-trip cleanly including large tags
            var fetched = await store.GetTraceByIdAsync("t-now", ct);
            fetched.Should().NotBeNull();
            fetched!.Tags.Should().Contain(t => t.Key == "blob" && t.Value == bigTag);

            // Hourly rollups should aggregate all 3 root requests across 3 days
            var rollupsBefore = await store.GetHourlyRollupsAsync(day400Ago.AddHours(-1), now.AddHours(1), "Billing", null, null, ct);
            rollupsBefore.Sum(r => r.RequestCount).Should().Be(3);
            rollupsBefore.Sum(r => r.ErrorCount).Should().Be(1);

            // Apply 365-day retention -> the 400-day daily shard file must be physically dropped in O(1)
            var opts = new RuntimeLensOptions();
            opts.Retention.KeepForDays(365).UnlimitedDisk();
            await store.PurgeExpiredAsync(opts.Retention.ToPersistentPolicy(), ct);

            var oldShardFile = Path.Combine(_tempDir, $"partitioned.{day400Ago:yyyy-MM-dd}.db");
            File.Exists(oldShardFile).Should().BeFalse();

            var statsAfter = await store.GetStorageStatsAsync(ct);
            statsAfter.PartitionCount.Should().Be(2);
            statsAfter.TraceCount.Should().Be(2);

            (await store.GetTraceByIdAsync("t-400d", ct)).Should().BeNull();
            (await store.GetTraceByIdAsync("t-10d", ct)).Should().NotBeNull();
            (await store.GetTraceByIdAsync("t-now", ct)).Should().NotBeNull();
        }
    }

    [Fact]
    public async Task SqliteStorageProvider_DiskBudgetSingleSourceOfTruth_ShouldDropOldestPartitionsOnSizeLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbPath = Path.Combine(_tempDir, "diskcap.db");
        var now = DateTime.UtcNow;

        using var store = new SqliteStorageProvider(new SqliteStorageOptions
        {
            FilePath = dbPath,
            EnableTimePartitioning = true,
            EnablePayloadCompression = false,
            MaxDiskBytes = null // Defer exclusively to RetentionPolicy.MaxDiskBytes
        });

        for (var dayOffset = 4; dayOffset >= 0; dayOffset--)
        {
            var ts = now.AddDays(-dayOffset);
            var batch = Enumerable.Range(0, 30).Select(i => new TraceSnapshot
            {
                TraceId = $"d{dayOffset}-{i}",
                SpanId = $"s{dayOffset}-{i}",
                OperationName = $"GET /item/{i}",
                StartTimestampUtc = ts.AddSeconds(i),
                Tags = new List<DiagnosticTag> { new("data", new string('Z', 512)) }
            }).ToList();
            await store.StoreTracesBatchAsync(batch, ct);
        }

        var before = await store.GetStorageStatsAsync(ct);
        before.PartitionCount.Should().Be(5);

        // Enforce a tight size-only policy (unlimited time, max ~120 KB) -> oldest daily shards must be dropped
        var policy = new RetentionPolicy
        {
            EnforceTimeRetention = false,
            EnforceRowCaps = false,
            MaxDiskBytes = 120 * 1024,
            DiskLowWatermarkRatio = 0.80
        };
        await store.PurgeExpiredAsync(policy, ct);

        var after = await store.GetStorageStatsAsync(ct);
        after.PartitionCount.Should().BeLessThan(5);
        (await store.GetTraceByIdAsync("d0-29", ct)).Should().NotBeNull();
    }

    [Fact]
    public async Task SqliteStorageProvider_DiskBudget_ShouldRemoveOnlyAsMuchAsNecessary()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new SqliteStorageProvider(new SqliteStorageOptions { FilePath = Path.Combine(_tempDir, "budget.db"), EnableTimePartitioning = false, EnablePayloadCompression = false });
        const int count = 6000;
        var start = DateTime.UtcNow.AddMinutes(-30);
        await store.StoreLogsBatchAsync(Enumerable.Range(0, count).Select(i => new LogRecord { TimestampUtc = start.AddMilliseconds(i * 200), Message = $"{i} {new string('x', 1000)}" }).ToList(), ct);

        // Without a limit, the sweep only empties the write-ahead log.
        await store.PurgeExpiredAsync(new RetentionPolicy { EnforceTimeRetention = false, EnforceRowCaps = false, MaxDiskBytes = 1024 * 1024 * 1024 }, ct);
        var budget = (long)(new FileInfo(Path.Combine(_tempDir, "budget.db")).Length * 0.9);

        await store.PurgeExpiredAsync(new RetentionPolicy { EnforceTimeRetention = false, EnforceRowCaps = false, MaxDiskBytes = budget, DiskLowWatermarkRatio = 0.98 }, ct);

        var stats = await store.GetStorageStatsAsync(ct);
        stats.EstimatedSizeBytes.Should().BeLessThanOrEqualTo(budget);
        stats.LogCount.Should().BeInRange((long)(count * 0.75), (long)(count * 0.92));
        (await store.QueryLogsAsync(new LogQueryOptions { PageSize = 1 }, ct)).Items[0].Message.Should().StartWith($"{count - 1} ");
    }

    [Fact]
    public async Task SqliteStorageProvider_DiskBudget_ShouldNotDeleteTelemetryBecauseOfTheWriteAheadLog()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new SqliteStorageProvider(Path.Combine(_tempDir, "walbudget.db"));
        for (var batch = 0; batch < 40; batch++)
        {
            await store.StoreTracesBatchAsync(Enumerable.Range(0, 25).Select(i => new TraceSnapshot { TraceId = Guid.NewGuid().ToString("N"), OperationName = "GET /" }).ToList(), ct);
        }

        var logBytes = Directory.GetFiles(_tempDir, "walbudget*-wal").Sum(f => new FileInfo(f).Length);
        logBytes.Should().BeGreaterThan(1024 * 1024);
        var total = (await store.GetStorageStatsAsync(ct)).EstimatedSizeBytes;

        await store.PurgeExpiredAsync(new RetentionPolicy { EnforceTimeRetention = false, EnforceRowCaps = false, MaxDiskBytes = total - logBytes / 4 }, ct);

        var after = await store.GetStorageStatsAsync(ct);
        after.TraceCount.Should().Be(1000);
        after.EstimatedSizeBytes.Should().BeLessThan(total - logBytes / 4);
    }

    [Fact]
    public async Task JsonLinesStorageProvider_LockedFile_ShouldReportTheErrorAndWriteTheLinesLater()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(_tempDir, "locked.jsonl");
        using (var store = new JsonLinesStorageProvider(new StorageOptions { FilePath = path }))
        {
            await store.StoreTracesBatchAsync([new TraceSnapshot { TraceId = "t", SpanId = "before", OperationName = "GET /" }], ct);
            var batch = new[] { new TraceSnapshot { TraceId = "t", SpanId = "while-locked", OperationName = "GET /" } };
            await using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Func<Task> act = async () => await store.StoreTracesBatchAsync(batch, ct);
                await act.Should().ThrowAsync<IOException>("the pipeline has to know that nothing was written");
            }
            await store.StoreTracesBatchAsync(batch, ct);
        }

        using var reloaded = new JsonLinesStorageProvider(new StorageOptions { FilePath = path });
        (await reloaded.GetTracesAsync(10, cancellationToken: ct)).Select(t => t.SpanId).Should().BeEquivalentTo("before", "while-locked");
    }

    [Fact]
    public async Task JsonLinesStorageProvider_MaxDiskBytes_ShouldPruneOldestArchives()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(_tempDir, "budget-traces.jsonl");

        using var store = new JsonLinesStorageProvider(new StorageOptions
        {
            Mode = StorageMode.File,
            FilePath = path,
            MaxFileSizeBytes = 1024,
            MaxArchivedFiles = 10,
            EnableRotation = true
        });

        for (var i = 0; i < 40; i++)
        {
            await store.StoreAsync(new TraceSnapshot
            {
                TraceId = $"jb-{i}",
                SpanId = $"jbs-{i}",
                OperationName = $"GET /budget/{i}",
                Tags = new List<DiagnosticTag> { new("payload", new string('k', 300)) }
            }, ct);
        }

        var beforeFiles = Directory.GetFiles(_tempDir, "budget-traces*.jsonl").Length;
        beforeFiles.Should().BeGreaterThan(2);

        await store.PurgeExpiredAsync(new RetentionPolicy
        {
            EnforceTimeRetention = false,
            MaxDiskBytes = 4096,
            DiskLowWatermarkRatio = 0.75
        }, ct);

        var afterFiles = Directory.GetFiles(_tempDir, "budget-traces*.jsonl").Length;
        afterFiles.Should().BeLessThan(beforeFiles);
    }
}
