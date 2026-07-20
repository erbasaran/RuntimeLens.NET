namespace RuntimeLens.Abstractions.Models;

public enum AlertSeverity
{
    Info,
    Warning,
    Critical
}

/// <summary>
/// Diagnostic alert event produced when a rule threshold is violated.
/// </summary>
public sealed class DiagnosticAlert
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RuleName { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public AlertSeverity Severity { get; set; } = AlertSeverity.Warning;
    public string TraceId { get; set; } = string.Empty;
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
}
