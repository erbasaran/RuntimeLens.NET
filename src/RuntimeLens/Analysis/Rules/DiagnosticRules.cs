using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Analysis.Rules;

public sealed class SlowRequestDiagnosticsRule : IDiagnosticRule, IAlertRule
{
    public string RuleId => "RL001_SLOW_REQUEST";
    public string Name => "Slow Request Detection";
    
    private readonly double _thresholdMs;

    public SlowRequestDiagnosticsRule(double thresholdMs = 500.0)
    {
        _thresholdMs = thresholdMs;
    }

    public bool Evaluate(TraceSnapshot snapshot, out string reason)
    {
        if (snapshot.DurationMs > _thresholdMs)
        {
            reason = $"Operation '{snapshot.OperationName}' took {snapshot.DurationMs:F2} ms, exceeding threshold of {_thresholdMs:F2} ms.";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    public bool Evaluate(TraceSnapshot snapshot, out DiagnosticAlert? alert)
    {
        if (Evaluate(snapshot, out string reason))
        {
            alert = new DiagnosticAlert
            {
                RuleName = Name,
                Message = reason,
                Severity = snapshot.DurationMs > (_thresholdMs * 3) ? AlertSeverity.Critical : AlertSeverity.Warning,
                TraceId = snapshot.TraceId
            };
            return true;
        }

        alert = null;
        return false;
    }
}

public sealed class HighMemoryDiagnosticsRule : IDiagnosticRule, IAlertRule
{
    public string RuleId => "RL002_HIGH_MEMORY";
    public string Name => "High Memory Allocation";

    private readonly long _thresholdBytes;

    public HighMemoryDiagnosticsRule(long thresholdBytes = 10 * 1024 * 1024) // 10 MB
    {
        _thresholdBytes = thresholdBytes;
    }

    public bool Evaluate(TraceSnapshot snapshot, out string reason)
    {
        if (snapshot.MemoryAllocatedBytes > _thresholdBytes)
        {
            reason = $"Operation '{snapshot.OperationName}' allocated {snapshot.MemoryAllocatedBytes / 1024 / 1024:F2} MB, exceeding threshold.";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    public bool Evaluate(TraceSnapshot snapshot, out DiagnosticAlert? alert)
    {
        if (Evaluate(snapshot, out string reason))
        {
            alert = new DiagnosticAlert
            {
                RuleName = Name,
                Message = reason,
                Severity = AlertSeverity.Warning,
                TraceId = snapshot.TraceId
            };
            return true;
        }

        alert = null;
        return false;
    }
}

public sealed class HighGcDiagnosticsRule : IDiagnosticRule, IAlertRule
{
    public string RuleId => "RL003_HIGH_GC";
    public string Name => "High GC Trigger Rate";

    public bool Evaluate(TraceSnapshot snapshot, out string reason)
    {
        if (snapshot.Gen2Collections > 0 || snapshot.Gen1Collections > 2)
        {
            reason = $"Operation '{snapshot.OperationName}' triggered Gen1/Gen2 Garbage Collection (Gen1: {snapshot.Gen1Collections}, Gen2: {snapshot.Gen2Collections}).";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    public bool Evaluate(TraceSnapshot snapshot, out DiagnosticAlert? alert)
    {
        if (Evaluate(snapshot, out string reason))
        {
            alert = new DiagnosticAlert
            {
                RuleName = Name,
                Message = reason,
                Severity = snapshot.Gen2Collections > 0 ? AlertSeverity.Critical : AlertSeverity.Warning,
                TraceId = snapshot.TraceId
            };
            return true;
        }

        alert = null;
        return false;
    }
}
