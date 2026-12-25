namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Captured execution snapshot containing full telemetry, correlation, and diagnostics data.
/// </summary>
public sealed class TraceSnapshot
{
    // Spans nearly always bring their own tree, so none is created in advance.
    private CallTreeNode? _callTree;

    public string TraceId { get; set; } = string.Empty;
    public string SpanId { get; set; } = string.Empty;
    public string ParentSpanId { get; set; } = string.Empty;
    public string OperationName { get; set; } = string.Empty;

    /// <summary>
    /// Logical category. Built-in values are listed in <see cref="TelemetryCategories"/>.
    /// </summary>
    public string Category { get; set; } = "General";

    /// <summary>
    /// Role of this span in a distributed trace (inbound, outbound, producer, consumer, or internal).
    /// </summary>
    public TelemetrySpanKind Kind { get; set; }

    /// <summary>
    /// Explicit entry-point marker. Entry spans are the units of work a service was asked to perform: inbound HTTP
    /// requests, consumed messages, and root background operations. When <c>null</c> the value is inferred by <see cref="IsEntrySpan"/>.
    /// </summary>
    public bool? IsEntry { get; set; }

    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public int? HttpStatusCode { get; set; }
    public DateTime StartTimestampUtc { get; set; } = DateTime.UtcNow;
    public double DurationMs { get; set; }
    public long MemoryAllocatedBytes { get; set; }
    public int Gen0Collections { get; set; }
    public int Gen1Collections { get; set; }
    public int Gen2Collections { get; set; }
    public int ThreadId { get; set; }
    public string ThreadName { get; set; } = string.Empty;

    public DiagnosticExceptionInfo? Exception { get; set; }
    public SqlDiagnosticInfo? SqlDetails { get; set; }
    public HttpDiagnosticInfo? HttpDetails { get; set; }
    public RedisDiagnosticInfo? RedisDetails { get; set; }
    public MessagingDiagnosticInfo? MessagingDetails { get; set; }

    /// <summary>
    /// Normalized description of the remote component this span talked to. <c>null</c> for in-process work.
    /// </summary>
    public DependencyInfo? Dependency { get; set; }

    public CallTreeNode CallTree
    {
        get => _callTree ??= new CallTreeNode();
        set => _callTree = value;
    }

    public List<DiagnosticTag> Tags { get; set; } = new();
    public List<DiagnosticMetric> Metrics { get; set; } = new();
    public List<string> Logs { get; set; } = new();
    public Dictionary<string, string> Baggage { get; set; } = new();

    /// <summary>
    /// Returns <c>true</c> when this span is the entry point of a unit of work within its service, even if it was
    /// called by another service and therefore has a remote parent.
    /// </summary>
    public bool IsEntrySpan()
        => IsEntry ?? (string.IsNullOrEmpty(ParentSpanId) && Kind != TelemetrySpanKind.Client && Kind != TelemetrySpanKind.Producer);

    /// <summary>
    /// Returns <c>true</c> when the span captured an exception or completed with a server error status.
    /// </summary>
    public bool IsError() => Exception != null || (HttpStatusCode ?? 0) >= 500;
}
