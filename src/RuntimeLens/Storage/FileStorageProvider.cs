using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Utils;

namespace RuntimeLens.Storage;

/// <summary>
/// High-performance persistent JSON file storage provider that survives application restarts.
/// Retains in-memory cache for ultra-fast queries while persisting telemetry to disk.
/// </summary>
public sealed class FileStorageProvider : IStorageProvider, IDisposable
{
    private readonly ConcurrentQueue<TraceSnapshot> _snapshots = new();
    private readonly ConcurrentDictionary<string, TraceSnapshot> _index = new();
    private readonly int _maxCapacity;
    private readonly string _filePath;
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private bool _disposed;

    public FileStorageProvider(StorageOptions options)
    {
        _maxCapacity = options != null && options.MaxSnapshotsInMemory > 0 ? options.MaxSnapshotsInMemory : 5000;
        _filePath = options != null && !string.IsNullOrWhiteSpace(options.FilePath) ? options.FilePath : "runtimelens-traces.json";

        // Load existing persisted traces from disk on startup
        LoadFromDisk();
    }

#if NET6_0_OR_GREATER
    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "JSON trace snapshot serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:MembersAnnotatedWithRequiresDynamicCode", Justification = "JSON trace snapshot serialization.")]
#endif
    private void LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_filePath)) return;

            var lines = File.ReadAllLines(_filePath);
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var snapshot = JsonSerializer.Deserialize<TraceSnapshot>(line);
                    if (snapshot != null && !string.IsNullOrEmpty(snapshot.TraceId))
                    {
                        if (!NoiseFilter.IsNoisePath(snapshot.OperationName))
                        {
                            _snapshots.Enqueue(snapshot);
                            var key = !string.IsNullOrEmpty(snapshot.SpanId) ? snapshot.SpanId : snapshot.TraceId;
                            _index[key] = snapshot;
                        }
                    }
                }
                catch
                {
                    // Ignore corrupted individual lines during load
                }
            }

            // Trim if loaded count exceeds max capacity
            while (_snapshots.Count > _maxCapacity && _snapshots.TryDequeue(out var evicted))
            {
                var evictedKey = !string.IsNullOrEmpty(evicted.SpanId) ? evicted.SpanId : evicted.TraceId;
                _index.TryRemove(evictedKey, out _);
            }
        }
        catch
        {
            // Ignore file read issues on startup to prevent crashing host app
        }
    }

#if NET6_0_OR_GREATER
    [UnconditionalSuppressMessage("Trimming", "IL2026:MembersAnnotatedWithRequiresUnreferencedCode", Justification = "JSON trace snapshot serialization.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:MembersAnnotatedWithRequiresDynamicCode", Justification = "JSON trace snapshot serialization.")]
#endif
    public async ValueTask StoreAsync(TraceSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        if (snapshot is null || string.IsNullOrEmpty(snapshot.TraceId))
            return;

        if (NoiseFilter.IsNoisePath(snapshot.OperationName))
            return;

        _snapshots.Enqueue(snapshot);
        var key = !string.IsNullOrEmpty(snapshot.SpanId) ? snapshot.SpanId : snapshot.TraceId;
        _index[key] = snapshot;

        bool needsFullRewrite = false;
        while (_snapshots.Count > _maxCapacity && _snapshots.TryDequeue(out var evicted))
        {
            var evictedKey = !string.IsNullOrEmpty(evicted.SpanId) ? evicted.SpanId : evicted.TraceId;
            _index.TryRemove(evictedKey, out _);
            needsFullRewrite = true;
        }

        // Persist to disk
        try
        {
            await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (needsFullRewrite)
                {
                    var allLines = _snapshots.Select(s => JsonSerializer.Serialize(s));
                    await WriteAllLinesAsyncHelper(_filePath, allLines, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var line = JsonSerializer.Serialize(snapshot) + Environment.NewLine;
                    await AppendAllTextAsyncHelper(_filePath, line, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _fileLock.Release();
            }
        }
        catch
        {
            // Ignore disk write errors gracefully
        }
    }

    public ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesAsync(int limit = 100, int offset = 0, CancellationToken cancellationToken = default)
    {
        var list = _snapshots.Reverse().Skip(offset).Take(limit).ToList();
        return new ValueTask<IReadOnlyList<TraceSnapshot>>(list);
    }

    public ValueTask<PagedQueryResult<TraceSnapshot>> QueryTracesAsync(TraceQueryOptions queryOptions, CancellationToken cancellationToken = default)
    {
        queryOptions ??= new TraceQueryOptions();
        var page = Math.Max(1, queryOptions.Page);
        var pageSize = Math.Max(5, Math.Min(100, queryOptions.PageSize));

        IEnumerable<TraceSnapshot> filtered = _snapshots;

        if (!string.IsNullOrWhiteSpace(queryOptions.Query))
        {
            var q = queryOptions.Query.Trim();
            filtered = filtered.Where(s =>
                s.TraceId.Equals(q, StringComparison.OrdinalIgnoreCase) ||
                s.SpanId.Equals(q, StringComparison.OrdinalIgnoreCase) ||
                s.OperationName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (s.Exception != null && s.Exception.Message.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                s.Tags.Any(t => t.Key.Contains(q, StringComparison.OrdinalIgnoreCase) || t.Value.Contains(q, StringComparison.OrdinalIgnoreCase))
            );
        }
        else if (string.IsNullOrWhiteSpace(queryOptions.Category))
        {
            var roots = filtered.Where(s => string.IsNullOrEmpty(s.ParentSpanId)).ToList();
            if (roots.Count > 0)
            {
                filtered = roots;
            }
        }

        if (!string.IsNullOrWhiteSpace(queryOptions.Category))
        {
            var cat = queryOptions.Category.Trim();
            filtered = filtered.Where(s => s.Category.Equals(cat, StringComparison.OrdinalIgnoreCase));
        }

        if (queryOptions.OnlySlow)
        {
            filtered = filtered.Where(s => s.DurationMs >= queryOptions.SlowThresholdMs);
        }

        if (queryOptions.OnlyErrors)
        {
            filtered = filtered.Where(s => s.Exception != null);
        }

        filtered = queryOptions.SortBy?.ToLowerInvariant() switch
        {
            "duration" => queryOptions.SortDescending ? filtered.OrderByDescending(s => s.DurationMs) : filtered.OrderBy(s => s.DurationMs),
            "memory" => queryOptions.SortDescending ? filtered.OrderByDescending(s => s.MemoryAllocatedBytes) : filtered.OrderBy(s => s.MemoryAllocatedBytes),
            _ => queryOptions.SortDescending ? filtered.OrderByDescending(s => s.StartTimestampUtc) : filtered.OrderBy(s => s.StartTimestampUtc)
        };

        var filteredList = filtered.ToList();
        var totalCount = filteredList.Count;

        var pagedItems = filteredList
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList();

        var result = new PagedQueryResult<TraceSnapshot>
        {
            Items = pagedItems,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };

        return new ValueTask<PagedQueryResult<TraceSnapshot>>(result);
    }

    public ValueTask<TraceSnapshot?> GetTraceByIdAsync(string traceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(traceId))
        {
            return new ValueTask<TraceSnapshot?>((TraceSnapshot?)null);
        }

        if (_index.TryGetValue(traceId, out var snapshot))
        {
            return new ValueTask<TraceSnapshot?>(snapshot);
        }

        var match = _snapshots.FirstOrDefault(s =>
            s.TraceId.Equals(traceId, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(s.ParentSpanId))
            ?? _snapshots.FirstOrDefault(s => s.TraceId.Equals(traceId, StringComparison.OrdinalIgnoreCase));

        return new ValueTask<TraceSnapshot?>(match);
    }

    public ValueTask<IReadOnlyList<TraceSnapshot>> SearchTracesAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return GetTracesAsync(100, 0, cancellationToken);
        }

        var results = _snapshots.Where(s =>
            s.TraceId.Equals(query, StringComparison.OrdinalIgnoreCase) ||
            s.SpanId.Equals(query, StringComparison.OrdinalIgnoreCase) ||
            s.OperationName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            s.Category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            (s.Exception != null && s.Exception.Message.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
            s.Tags.Any(t => t.Key.Contains(query, StringComparison.OrdinalIgnoreCase) || t.Value.Contains(query, StringComparison.OrdinalIgnoreCase))
        ).Reverse().Take(100).ToList();

        return new ValueTask<IReadOnlyList<TraceSnapshot>>(results);
    }

    public async ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        while (_snapshots.TryDequeue(out _)) { }
        _index.Clear();

        try
        {
            await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (File.Exists(_filePath))
                {
                    File.Delete(_filePath);
                }
            }
            finally
            {
                _fileLock.Release();
            }
        }
        catch
        {
            // Ignore file deletion errors
        }
    }

    private static async Task WriteAllLinesAsyncHelper(string path, IEnumerable<string> contents, CancellationToken cancellationToken)
    {
#if NETCOREAPP2_1_OR_GREATER || NETSTANDARD2_1_OR_GREATER
        await File.WriteAllLinesAsync(path, contents, cancellationToken).ConfigureAwait(false);
#else
        await Task.Run(() => File.WriteAllLines(path, contents.ToArray()), cancellationToken).ConfigureAwait(false);
#endif
    }

    private static async Task AppendAllTextAsyncHelper(string path, string contents, CancellationToken cancellationToken)
    {
#if NETCOREAPP2_1_OR_GREATER || NETSTANDARD2_1_OR_GREATER
        await File.AppendAllTextAsync(path, contents, cancellationToken).ConfigureAwait(false);
#else
        await Task.Run(() => File.AppendAllText(path, contents), cancellationToken).ConfigureAwait(false);
#endif
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _fileLock.Dispose();
    }
}
