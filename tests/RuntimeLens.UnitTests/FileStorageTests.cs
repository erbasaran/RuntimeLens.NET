using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Storage;
using Xunit;

namespace RuntimeLens.UnitTests;

public class FileStorageTests : IDisposable
{
    private readonly string _testFilePath = $"test-traces-{Guid.NewGuid():N}.json";

    public void Dispose()
    {
        if (File.Exists(_testFilePath))
        {
            try { File.Delete(_testFilePath); } catch { }
        }
    }

    [Fact]
    public async Task FileStorageProvider_ShouldPersistAndReloadTracesFromDisk()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new StorageOptions
        {
            Mode = StorageMode.File,
            FilePath = _testFilePath,
            MaxSnapshotsInMemory = 100
        };

        // 1. Store trace snapshot in first provider instance
        using (var provider1 = new FileStorageProvider(options))
        {
            var snapshot = new TraceSnapshot
            {
                TraceId = "test-trace-001",
                SpanId = "span-001",
                OperationName = "POST /api/orders/checkout",
                Category = "HTTP",
                DurationMs = 120.5,
                MemoryAllocatedBytes = 4096
            };

            await provider1.StoreAsync(snapshot, ct);

            var traces = await provider1.GetTracesAsync(cancellationToken: ct);
            Assert.Single(traces);
            Assert.Equal("test-trace-001", traces[0].TraceId);
        }

        // Verify file exists on disk
        Assert.True(File.Exists(_testFilePath));

        // 2. Simulate Application Restart: Instantiate new provider loading from the same file
        using (var provider2 = new FileStorageProvider(options))
        {
            var reloadedTraces = await provider2.GetTracesAsync(cancellationToken: ct);
            Assert.Single(reloadedTraces);
            Assert.Equal("test-trace-001", reloadedTraces[0].TraceId);
            Assert.Equal("POST /api/orders/checkout", reloadedTraces[0].OperationName);
            Assert.Equal(120.5, reloadedTraces[0].DurationMs);

            // 3. Clear storage
            await provider2.ClearAsync(ct);

            var clearedTraces = await provider2.GetTracesAsync(cancellationToken: ct);
            Assert.Empty(clearedTraces);
        }

        // Verify file deleted on clear
        Assert.False(File.Exists(_testFilePath));
    }
}
