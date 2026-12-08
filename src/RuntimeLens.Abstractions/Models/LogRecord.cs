namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Severity levels for structured diagnostic log records.
/// </summary>
public enum LogSeverity
{
    Trace = 0,
    Debug = 1,
    Information = 2,
    Warning = 3,
    Error = 4,
    Critical = 5
}

/// <summary>
/// Structured diagnostic log record correlated with active traces and service metadata.
/// </summary>
public sealed class LogRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public LogSeverity Severity { get; set; } = LogSeverity.Information;
    public string Category { get; set; } = string.Empty;
    public int EventId { get; set; }
    public string Message { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public string TraceId { get; set; } = string.Empty;
    public string SpanId { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public DiagnosticExceptionInfo? Exception { get; set; }
    public Dictionary<string, string> Properties { get; set; } = new();
}

/// <summary>
/// Filter and pagination options for structured log queries.
/// </summary>
public sealed class LogQueryOptions
{
    public string Query { get; set; } = string.Empty;
    public LogSeverity? MinSeverity { get; set; }
    public LogSeverity? Severity { get; set; }
    public string Category { get; set; } = string.Empty;
    public DateTime? FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public string TraceId { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public bool OnlyErrors { get; set; }
    public string SortBy { get; set; } = "Timestamp";
    public bool SortDescending { get; set; } = true;
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}
