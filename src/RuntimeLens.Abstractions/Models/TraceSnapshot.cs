namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Immutable captured execution snapshot containing full telemetry and diagnostics data.
/// </summary>
public sealed class TraceSnapshot
{
    public string TraceId { get; set; } = string.Empty;
    public string SpanId { get; set; } = string.Empty;
    public string ParentSpanId { get; set; } = string.Empty;
    public string OperationName { get; set; } = string.Empty;
    public string Category { get; set; } = "General";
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
    
    public CallTreeNode CallTree { get; set; } = new();
    public List<DiagnosticTag> Tags { get; set; } = new();
    public List<DiagnosticMetric> Metrics { get; set; } = new();
    public List<string> Logs { get; set; } = new();
}
