using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Analysis;

/// <summary>Alerts that have to be stored after an evaluation of the periodic rules.</summary>
internal sealed class AlertEvaluation
{
    /// <summary>New incidents and recoveries.</summary>
    public List<DiagnosticAlert> Created { get; } = new();

    /// <summary>Known incidents that got worse or are still being observed.</summary>
    public List<DiagnosticAlert> Updated { get; } = new();
}

/// <summary>State of one rule for one service or instance.</summary>
internal sealed class AlertCondition
{
    public string RuleId { get; init; } = string.Empty;
    public string ServiceName { get; init; } = string.Empty;
    public string Environment { get; init; } = string.Empty;
    public string InstanceId { get; init; } = string.Empty;
    public TimeSpan Cooldown { get; set; }
    public int Breaches { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public DateTime LastFiredUtc { get; set; }

    /// <summary>The incident that belongs to the current breach.</summary>
    public DiagnosticAlert? Alert { get; set; }

    /// <summary>The incident as long as nobody has resolved it.</summary>
    public DiagnosticAlert? OpenAlert => Alert is { } alert && alert.State != AlertState.Resolved ? alert : null;
}

internal static class DiagnosticAlertExtensions
{
    public static DiagnosticAlert Copy(this DiagnosticAlert source)
    {
        var copy = new DiagnosticAlert();
        source.CopyTo(copy);
        return copy;
    }

    public static void CopyTo(this DiagnosticAlert source, DiagnosticAlert target)
    {
        target.Id = source.Id;
        target.RuleId = source.RuleId;
        target.RuleName = source.RuleName;
        target.Message = source.Message;
        target.Severity = source.Severity;
        target.State = source.State;
        target.TraceId = source.TraceId;
        target.OperationName = source.OperationName;
        target.ResolvesAlertId = source.ResolvesAlertId;
        target.ServiceName = source.ServiceName;
        target.Environment = source.Environment;
        target.InstanceId = source.InstanceId;
        target.TriggerValue = source.TriggerValue;
        target.ThresholdValue = source.ThresholdValue;
        target.TimestampUtc = source.TimestampUtc;
        target.LastObservedUtc = source.LastObservedUtc;
        target.AcknowledgedAtUtc = source.AcknowledgedAtUtc;
        target.AcknowledgedBy = source.AcknowledgedBy;
        target.ResolvedAtUtc = source.ResolvedAtUtc;
    }
}
