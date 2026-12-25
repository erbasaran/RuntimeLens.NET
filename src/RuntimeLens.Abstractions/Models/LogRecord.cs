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
    private Dictionary<string, string>? _properties;

    public string Id { get; set; } = TelemetryId.New();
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

    public Dictionary<string, string> Properties
    {
        get => _properties ??= new Dictionary<string, string>();
        set => _properties = value;
    }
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

    /// <summary>When not <c>null</c>, only logs of the listed services are returned. An empty list matches nothing.</summary>
    public IReadOnlyCollection<string>? AllowedServices { get; set; }

    public string SortBy { get; set; } = "Timestamp";
    public bool SortDescending { get; set; } = true;
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}
