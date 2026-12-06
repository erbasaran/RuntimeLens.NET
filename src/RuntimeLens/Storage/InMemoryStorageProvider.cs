using System.Collections.Concurrent;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Utils;

namespace RuntimeLens.Storage;

/// <summary>
/// High-performance in-memory ring-buffer trace storage implementation with paged and sorted querying.
/// </summary>
public sealed class InMemoryStorageProvider : IStorageProvider
{
    private readonly ConcurrentQueue<TraceSnapshot> _snapshots = new();
    private readonly ConcurrentDictionary<string, TraceSnapshot> _index = new();
    private readonly int _maxCapacity;

    public InMemoryStorageProvider(StorageOptions options)
    {
        _maxCapacity = options?.MaxSnapshotsInMemory > 0 ? options.MaxSnapshotsInMemory : 5000;
    }

    public ValueTask StoreAsync(TraceSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        if (snapshot is null || string.IsNullOrEmpty(snapshot.TraceId))
            return default;

        // Skip DevTools noise, favicons, hot reload, and system requests
        if (NoiseFilter.IsNoisePath(snapshot.OperationName))
            return default;

        _snapshots.Enqueue(snapshot);
        // Store index by SpanId if present, otherwise TraceId
        var key = !string.IsNullOrEmpty(snapshot.SpanId) ? snapshot.SpanId : snapshot.TraceId;
        _index[key] = snapshot;

        while (_snapshots.Count > _maxCapacity && _snapshots.TryDequeue(out var evicted))
        {
            var evictedKey = !string.IsNullOrEmpty(evicted.SpanId) ? evicted.SpanId : evicted.TraceId;
            _index.TryRemove(evictedKey, out _);
        }

        return default;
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

        // 1. Text Search Filter (If no search text is specified, default to Root Spans to avoid duplicated rows)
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
            // Default trace view: Root transaction spans only
            var roots = filtered.Where(s => string.IsNullOrEmpty(s.ParentSpanId)).ToList();
            if (roots.Count > 0)
            {
                filtered = roots;
            }
        }

        // 2. Category Filter
        if (!string.IsNullOrWhiteSpace(queryOptions.Category))
        {
            var cat = queryOptions.Category.Trim();
            filtered = filtered.Where(s => s.Category.Equals(cat, StringComparison.OrdinalIgnoreCase));
        }

        // 3. Slow Requests Filter
        if (queryOptions.OnlySlow)
        {
            filtered = filtered.Where(s => s.DurationMs >= queryOptions.SlowThresholdMs);
        }

        // 4. Errors Filter
        if (queryOptions.OnlyErrors)
        {
            filtered = filtered.Where(s => s.Exception != null);
        }

        // 3. Sorting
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

    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        while (_snapshots.TryDequeue(out _)) { }
        _index.Clear();
        return default;
    }
}
