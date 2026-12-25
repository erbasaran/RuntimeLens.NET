namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Point-in-time custom or system metric sample.
/// </summary>
public sealed class MetricPoint
{
    public string Id { get; set; } = TelemetryId.New();
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string Name { get; set; } = string.Empty;
    public MetricType Type { get; set; } = MetricType.Gauge;
    public double Value { get; set; }

    /// <summary>Number of recorded values represented by this point. Only set for histograms, where <see cref="Value"/> is the mean.</summary>
    public long? Count { get; set; }

    /// <summary>Largest recorded value represented by this point. Only set for histograms.</summary>
    public double? Max { get; set; }

    /// <summary>95th percentile of the values represented by this point. Only set for histograms.</summary>
    public double? P95 { get; set; }

    public string Unit { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public Dictionary<string, string> Tags { get; set; } = new();
}

/// <summary>
/// Query options for retrieving time-series metric points.
/// </summary>
public sealed class MetricQueryOptions
{
    public string Name { get; set; } = string.Empty;
    public DateTime? FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;

    /// <summary>
    /// Restricts the result to these services. Empty means no service is allowed, <c>null</c> means no restriction.
    /// </summary>
    public IReadOnlyCollection<string>? AllowedServices { get; set; }

    public int Limit { get; set; } = 500;
}

/// <summary>
/// Captured .NET runtime and process health snapshot.
/// </summary>
public sealed class RuntimeMetricsSnapshot
{
    public string Id { get; set; } = TelemetryId.New();
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;

    public double CpuUsagePercent { get; set; }
    public long WorkingSetBytes { get; set; }
    public long PrivateMemoryBytes { get; set; }
    public long ManagedHeapBytes { get; set; }
    public double AllocationRateBytesPerSec { get; set; }
    public int Gen0Collections { get; set; }
    public int Gen1Collections { get; set; }
    public int Gen2Collections { get; set; }
    public long LohSizeBytes { get; set; }
    public double GcPauseTimePercentage { get; set; }
    public int ThreadPoolWorkerThreads { get; set; }
    public int ThreadPoolCompletionPortThreads { get; set; }
    public long ThreadPoolQueueLength { get; set; }
    public long ExceptionCount { get; set; }
    public long UptimeSeconds { get; set; }
    public string FrameworkDescription { get; set; } = string.Empty;
    public string OsDescription { get; set; } = string.Empty;
    public int ProcessorCount { get; set; }
    public int ProcessId { get; set; }
    public string ProcessName { get; set; } = string.Empty;
}

/// <summary>
/// Live telemetry pipeline throughput, queue depth, and backpressure statistics.
/// </summary>
public sealed class PipelineStats
{
    public long EnqueuedCount { get; set; }
    public long ProcessedCount { get; set; }
    public long DroppedCount { get; set; }
    public long FailedCount { get; set; }
    public long BatchesFlushed { get; set; }

    /// <summary>Time of the last successful write, or null if nothing has been written yet.</summary>
    public DateTime? LastFlushUtc { get; set; }
    public int CurrentQueueDepth { get; set; }
    public int QueueCapacity { get; set; }
}

/// <summary>
/// Storage provider telemetry volume and capacity metrics.
/// </summary>
public sealed class StorageStats
{
    public string ProviderName { get; set; } = string.Empty;
    public long TraceCount { get; set; }
    public long LogCount { get; set; }
    public long MetricCount { get; set; }
    public long RuntimeSnapshotCount { get; set; }
    public long AlertCount { get; set; }
    public long DashboardCount { get; set; }
    public long EstimatedSizeBytes { get; set; }
    public int PartitionCount { get; set; } = 1;
}
