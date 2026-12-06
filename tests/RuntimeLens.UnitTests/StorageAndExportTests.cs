using AwesomeAssertions;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Exporters;
using RuntimeLens.Options;
using RuntimeLens.Storage;
using Xunit;

namespace RuntimeLens.UnitTests;

public class StorageAndExportTests
{
    [Fact]
    public async Task InMemoryStorage_ShouldEnforceMaxCapacityRingBuffer()
    {
        // Arrange
        var storage = new InMemoryStorageProvider(new StorageOptions { MaxSnapshotsInMemory = 3 });

        // Act
        var ct = TestContext.Current.CancellationToken;
        for (int i = 1; i <= 5; i++)
        {
            await storage.StoreAsync(new TraceSnapshot
            {
                TraceId = $"trace-{i}",
                OperationName = $"Op-{i}"
            }, ct);
        }

        var traces = await storage.GetTracesAsync(10, cancellationToken: ct);

        // Assert
        traces.Should().HaveCount(3);
        traces.Select(t => t.TraceId).Should().Contain(new[] { "trace-5", "trace-4", "trace-3" });
    }

    [Fact]
    public async Task QueryTracesAsync_ShouldSupportPaginationSortingAndSlowFilter()
    {
        // Arrange
        var storage = new InMemoryStorageProvider(new StorageOptions { MaxSnapshotsInMemory = 100 });

        var ct = TestContext.Current.CancellationToken;
        for (int i = 1; i <= 30; i++)
        {
            await storage.StoreAsync(new TraceSnapshot
            {
                TraceId = $"t-{i}",
                OperationName = $"Op-{i}",
                DurationMs = i * 20.0, // 20ms to 600ms
                StartTimestampUtc = DateTime.UtcNow.AddMinutes(i)
            }, ct);
        }

        // Act 1: Query Page 1 with pageSize 10
        var page1 = await storage.QueryTracesAsync(new TraceQueryOptions { Page = 1, PageSize = 10, SortBy = "Date", SortDescending = true }, ct);

        // Act 2: Query Only Slow (>= 500ms)
        var slowResults = await storage.QueryTracesAsync(new TraceQueryOptions { OnlySlow = true, SlowThresholdMs = 500.0 }, ct);

        // Assert
        page1.Items.Should().HaveCount(10);
        page1.TotalCount.Should().Be(30);
        page1.TotalPages.Should().Be(3);

        slowResults.Items.Should().OnlyContain(t => t.DurationMs >= 500.0);
    }

    [Fact]
    public async Task ExportProviders_ShouldGenerateValidOutput()
    {
        // Arrange
        var snapshots = new List<TraceSnapshot>
        {
            new TraceSnapshot { TraceId = "t1", OperationName = "GET /api/test", DurationMs = 15.5, Category = "HTTP" }
        };

        var jsonExporter = new JsonExportProvider();
        var csvExporter = new CsvExportProvider();

        // Act
        var ct = TestContext.Current.CancellationToken;
        using var jsonStream = new MemoryStream();
        await jsonExporter.ExportAsync(snapshots, jsonStream, ct);
        var jsonText = System.Text.Encoding.UTF8.GetString(jsonStream.ToArray());

        using var csvStream = new MemoryStream();
        await csvExporter.ExportAsync(snapshots, csvStream, ct);
        var csvText = System.Text.Encoding.UTF8.GetString(csvStream.ToArray());

        // Assert
        jsonText.Should().Contain("GET /api/test");
        csvText.Should().Contain("GET /api/test");
        csvText.Should().Contain("TraceId");
        csvText.Should().Contain("OperationName");
    }

    [Fact]
    public async Task InMemoryStorage_GetTraceByIdAsync_ShouldResolveByTraceIdAndSpanId()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new InMemoryStorageProvider(new StorageOptions { MaxSnapshotsInMemory = 50 });

        await storage.StoreAsync(new TraceSnapshot
        {
            TraceId = "root-trace-abc",
            SpanId = "root-span-123",
            OperationName = "GET /api/orders"
        }, ct);

        var bySpan = await storage.GetTraceByIdAsync("root-span-123", ct);
        var byTrace = await storage.GetTraceByIdAsync("root-trace-abc", ct);
        var missing = await storage.GetTraceByIdAsync("non-existent", ct);

        bySpan.Should().NotBeNull();
        byTrace.Should().NotBeNull();
        byTrace!.SpanId.Should().Be("root-span-123");
        missing.Should().BeNull();
    }

    [Fact]
    public async Task QueryTracesAsync_ShouldFilterByCategoryAndOnlyErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new InMemoryStorageProvider(new StorageOptions { MaxSnapshotsInMemory = 50 });

        await storage.StoreAsync(new TraceSnapshot { TraceId = "t1", SpanId = "s1", OperationName = "GET /ok", Category = "HTTP" }, ct);
        await storage.StoreAsync(new TraceSnapshot
        {
            TraceId = "t2",
            SpanId = "s2",
            OperationName = "GET /fail",
            Category = "HTTP",
            Exception = new DiagnosticExceptionInfo { Type = "System.Exception", Message = "Boom" }
        }, ct);
        await storage.StoreAsync(new TraceSnapshot { TraceId = "t3", SpanId = "s3", OperationName = "SELECT 1", Category = "SQL" }, ct);

        var sqlOnly = await storage.QueryTracesAsync(new TraceQueryOptions { Category = "SQL" }, ct);
        var errorsOnly = await storage.QueryTracesAsync(new TraceQueryOptions { OnlyErrors = true }, ct);

        sqlOnly.Items.Should().ContainSingle(t => t.TraceId == "t3");
        errorsOnly.Items.Should().ContainSingle(t => t.TraceId == "t2");
    }
}
