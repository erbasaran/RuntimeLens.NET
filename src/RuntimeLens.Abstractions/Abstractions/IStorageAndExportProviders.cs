using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Abstractions;

/// <summary>
/// Query result envelope containing paginated items and total counts.
/// </summary>
public sealed class PagedQueryResult<T>
{
    public IReadOnlyList<T> Items { get; set; } = Array.Empty<T>();
    public int TotalCount { get; set; }

    /// <summary><c>true</c> when more rows match than <see cref="TotalCount"/> states, because the store stopped counting.</summary>
    public bool IsTotalCapped { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
    public int TotalPages => PageSize > 0 ? (int)Math.Ceiling((double)TotalCount / PageSize) : 0;
}

/// <summary>
/// Query filter options for querying stored trace snapshots.
/// </summary>
public sealed class TraceQueryOptions
{
    public string Query { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public bool OnlySlow { get; set; } = false;
    public bool OnlyErrors { get; set; } = false;
    public double SlowThresholdMs { get; set; } = 500.0;
    public DateTime? FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public bool IncludeChildSpans { get; set; }

    /// <summary>When not <c>null</c>, only spans of the listed services are returned. An empty list matches nothing.</summary>
    public IReadOnlyCollection<string>? AllowedServices { get; set; }

    /// <summary>Filters by normalized dependency system such as <c>postgresql</c> or <c>rabbitmq</c>.</summary>
    public string DependencySystem { get; set; } = string.Empty;

    /// <summary>Filters by normalized dependency target (<c>host[:port]</c> or data source).</summary>
    public string DependencyTarget { get; set; } = string.Empty;

    public string SortBy { get; set; } = "Date"; // "Date", "Duration", "Memory"
    public bool SortDescending { get; set; } = true;
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
}

/// <summary>
/// Storage provider interface for persisting and querying diagnostic trace snapshots.
/// </summary>
public interface IStorageProvider
{
    ValueTask StoreAsync(TraceSnapshot snapshot, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<TraceSnapshot>> GetTracesAsync(int limit = 100, int offset = 0, CancellationToken cancellationToken = default);
    ValueTask<PagedQueryResult<TraceSnapshot>> QueryTracesAsync(TraceQueryOptions queryOptions, CancellationToken cancellationToken = default);
    ValueTask<TraceSnapshot?> GetTraceByIdAsync(string traceId, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<TraceSnapshot>> SearchTracesAsync(string query, CancellationToken cancellationToken = default);
    ValueTask ClearAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Exporter interface for exporting diagnostic traces to external formats/destinations.
/// </summary>
public interface IExportProvider
{
    string Name { get; }
    ValueTask ExportAsync(IEnumerable<TraceSnapshot> snapshots, Stream outputStream, CancellationToken cancellationToken = default);
}
