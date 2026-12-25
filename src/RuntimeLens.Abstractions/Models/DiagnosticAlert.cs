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

    /// <summary>Endpoint or operation that triggered the alert. Empty for process-wide rules.</summary>
    public string OperationName { get; set; } = string.Empty;

    /// <summary>For recovery notifications, the identifier of the alert that is resolved by this event.</summary>
    public string ResolvesAlertId { get; set; } = string.Empty;

    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public double? TriggerValue { get; set; }
    public double? ThresholdValue { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    /// <summary>For conditions that last, the time at which they were still observed.</summary>
    public DateTime? LastObservedUtc { get; set; }
    public DateTime? AcknowledgedAtUtc { get; set; }
    public string AcknowledgedBy { get; set; } = string.Empty;
    public DateTime? ResolvedAtUtc { get; set; }
}
