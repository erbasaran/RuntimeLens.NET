using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Abstractions;

/// <summary>
/// Diagnostic rule interface for runtime evaluation on trace snapshots.
/// </summary>
public interface IDiagnosticRule
{
    string RuleId { get; }
    string Name { get; }
    bool Evaluate(TraceSnapshot snapshot, out string reason);
}

/// <summary>
/// Alert rule interface for evaluating severity and generating alerts.
/// </summary>
public interface IAlertRule
{
    string RuleId { get; }
    bool Evaluate(TraceSnapshot snapshot, out DiagnosticAlert? alert);
}

/// <summary>
/// Engine interface responsible for executing diagnostic and alert rules across captured telemetry.
/// </summary>
public interface IRuntimeAnalysisEngine
{
    void RegisterRule(IDiagnosticRule rule);
    void RegisterAlertRule(IAlertRule rule);
    IReadOnlyList<DiagnosticAlert> Analyze(TraceSnapshot snapshot);
    IReadOnlyList<DiagnosticAlert> GetActiveAlerts();
    void ClearAlerts();
}
