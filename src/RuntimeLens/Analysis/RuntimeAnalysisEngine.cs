using System.Collections.Concurrent;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis.Rules;

namespace RuntimeLens.Analysis;

/// <summary>
/// Diagnostic analysis engine evaluating diagnostic and alert rules across captured traces.
/// Automatically deduplicates parent-child span alerts to prevent duplicate alert reporting.
/// </summary>
public sealed class RuntimeAnalysisEngine : IRuntimeAnalysisEngine
{
    private readonly ConcurrentBag<IDiagnosticRule> _diagnosticRules = new();
    private readonly ConcurrentBag<IAlertRule> _alertRules = new();
    private readonly ConcurrentQueue<DiagnosticAlert> _activeAlerts = new();

    public RuntimeAnalysisEngine() : this(500.0)
    {
    }

    public RuntimeAnalysisEngine(double slowRequestThresholdMs)
    {
        RegisterAlertRule(new SlowRequestDiagnosticsRule(slowRequestThresholdMs > 0 ? slowRequestThresholdMs : 500.0));
        RegisterAlertRule(new HighMemoryDiagnosticsRule());
        RegisterAlertRule(new HighGcDiagnosticsRule());
    }

    public void RegisterRule(IDiagnosticRule rule)
    {
        if (rule is not null) _diagnosticRules.Add(rule);
    }

    public void RegisterAlertRule(IAlertRule rule)
    {
        if (rule is not null) _alertRules.Add(rule);
    }

    public IReadOnlyList<DiagnosticAlert> Analyze(TraceSnapshot snapshot)
    {
        if (snapshot is null) return Array.Empty<DiagnosticAlert>();

        var generatedAlerts = new List<DiagnosticAlert>();

        foreach (var rule in _alertRules)
        {
            if (rule.Evaluate(snapshot, out var alert) && alert is not null)
            {
                // Deduplicate by TraceId and RuleName to prevent parent-child double counting
                bool duplicateExists = _activeAlerts.Any(a => 
                    !string.IsNullOrEmpty(a.TraceId) && 
                    a.TraceId == alert.TraceId && 
                    a.RuleName == alert.RuleName);

                if (!duplicateExists)
                {
                    generatedAlerts.Add(alert);
                    _activeAlerts.Enqueue(alert);
                }
            }
        }

        while (_activeAlerts.Count > 100 && _activeAlerts.TryDequeue(out _)) { }

        return generatedAlerts;
    }

    public IReadOnlyList<DiagnosticAlert> GetActiveAlerts()
    {
        // Deduplicate active alerts by TraceId and RuleName to ensure accurate parent-child alert counts
        return _activeAlerts
            .GroupBy(a => string.IsNullOrEmpty(a.TraceId) ? a.Id : $"{a.TraceId}_{a.RuleName}")
            .Select(g => g.First())
            .Reverse()
            .ToList();
    }

    public void ClearAlerts()
    {
        while (_activeAlerts.TryDequeue(out _)) { }
    }
}
