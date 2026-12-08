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
    public string RuleId { get; set; } = string.Empty;
    public string RuleName { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public AlertSeverity Severity { get; set; } = AlertSeverity.Warning;
    public AlertState State { get; set; } = AlertState.Firing;
    public string TraceId { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public double? TriggerValue { get; set; }
    public double? ThresholdValue { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public DateTime? AcknowledgedAtUtc { get; set; }
    public string AcknowledgedBy { get; set; } = string.Empty;
    public DateTime? ResolvedAtUtc { get; set; }
}
