using System.Globalization;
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
        _thresholdMs = thresholdMs > 0 ? thresholdMs : 500.0;
    }

    public bool Evaluate(TraceSnapshot snapshot, out string reason)
    {
        if (snapshot.IsEntrySpan() && snapshot.DurationMs > _thresholdMs)
        {
            reason = string.Format(
                CultureInfo.InvariantCulture,
                "Operation '{0}' took {1:F2} ms, exceeding threshold of {2:F2} ms.",
                snapshot.OperationName, snapshot.DurationMs, _thresholdMs);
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
                RuleId = RuleId,
                RuleName = Name,
                Message = reason,
                Severity = snapshot.DurationMs > (_thresholdMs * 3) ? AlertSeverity.Critical : AlertSeverity.Warning,
                TraceId = snapshot.TraceId,
                OperationName = snapshot.Endpoint.Length > 0 ? snapshot.Endpoint : snapshot.OperationName,
                ServiceName = snapshot.ServiceName,
                Environment = snapshot.Environment,
                InstanceId = snapshot.InstanceId,
                TriggerValue = snapshot.DurationMs,
                ThresholdValue = _thresholdMs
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
        _thresholdBytes = thresholdBytes > 0 ? thresholdBytes : 10 * 1024 * 1024;
    }

    public bool Evaluate(TraceSnapshot snapshot, out string reason)
    {
        if (snapshot.IsEntrySpan() && snapshot.MemoryAllocatedBytes > _thresholdBytes)
        {
            double allocatedMb = snapshot.MemoryAllocatedBytes / (1024.0 * 1024.0);
            double thresholdMb = _thresholdBytes / (1024.0 * 1024.0);
            reason = string.Format(
                CultureInfo.InvariantCulture,
                "Operation '{0}' allocated {1:F2} MB, exceeding threshold of {2:F2} MB.",
                snapshot.OperationName, allocatedMb, thresholdMb);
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
                RuleId = RuleId,
                RuleName = Name,
                Message = reason,
                Severity = snapshot.MemoryAllocatedBytes > (_thresholdBytes * 3) ? AlertSeverity.Critical : AlertSeverity.Warning,
                TraceId = snapshot.TraceId,
                OperationName = snapshot.Endpoint.Length > 0 ? snapshot.Endpoint : snapshot.OperationName,
                ServiceName = snapshot.ServiceName,
                Environment = snapshot.Environment,
                InstanceId = snapshot.InstanceId,
                TriggerValue = snapshot.MemoryAllocatedBytes / (1024.0 * 1024.0),
                ThresholdValue = _thresholdBytes / (1024.0 * 1024.0)
            };
            return true;
        }

        alert = null;
        return false;
    }
}

public sealed class HighGcDiagnosticsRule : IDiagnosticRule, IAlertRule
{
    /// <summary>
    /// Collections are counted for the whole process, and an occasional full collection is routine. Only several of them while one
    /// operation runs indicate memory pressure.
    /// </summary>
    internal const int Gen2Threshold = 3;

    public string RuleId => "RL003_HIGH_GC";
    public string Name => "High GC Activity";

    public bool Evaluate(TraceSnapshot snapshot, out string reason)
    {
        if (snapshot.IsEntrySpan() && snapshot.Gen2Collections >= Gen2Threshold)
        {
            reason = $"{snapshot.Gen2Collections} full garbage collections ran during operation '{snapshot.OperationName}' (threshold: {Gen2Threshold}).";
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
                RuleId = RuleId,
                RuleName = Name,
                Message = reason,
                Severity = snapshot.Gen2Collections >= Gen2Threshold * 3 ? AlertSeverity.Critical : AlertSeverity.Warning,
                TraceId = snapshot.TraceId,
                OperationName = snapshot.Endpoint.Length > 0 ? snapshot.Endpoint : snapshot.OperationName,
                ServiceName = snapshot.ServiceName,
                Environment = snapshot.Environment,
                InstanceId = snapshot.InstanceId,
                TriggerValue = snapshot.Gen2Collections,
                ThresholdValue = Gen2Threshold
            };
            return true;
        }

        alert = null;
        return false;
    }
}

public sealed class SlowSqlDiagnosticsRule : IDiagnosticRule, IAlertRule
{
    public string RuleId => "RL004_SLOW_SQL";
    public string Name => "Slow SQL Query";

    private readonly double _thresholdMs;

    public SlowSqlDiagnosticsRule(double thresholdMs = 300.0)
    {
        _thresholdMs = thresholdMs > 0 ? thresholdMs : 300.0;
    }

    public bool Evaluate(TraceSnapshot snapshot, out string reason)
    {
        if (snapshot.SqlDetails != null && snapshot.DurationMs > _thresholdMs)
        {
            reason = string.Format(
                CultureInfo.InvariantCulture,
                "SQL query on '{0}' took {1:F2} ms, exceeding threshold of {2:F2} ms.",
                string.IsNullOrEmpty(snapshot.SqlDetails.Database) ? "Database" : snapshot.SqlDetails.Database,
                snapshot.DurationMs,
                _thresholdMs);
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
                RuleId = RuleId,
                RuleName = Name,
                Message = reason,
                Severity = snapshot.DurationMs > (_thresholdMs * 3) ? AlertSeverity.Critical : AlertSeverity.Warning,
                TraceId = snapshot.TraceId,
                OperationName = snapshot.Endpoint.Length > 0 ? snapshot.Endpoint : snapshot.OperationName,
                ServiceName = snapshot.ServiceName,
                Environment = snapshot.Environment,
                InstanceId = snapshot.InstanceId,
                TriggerValue = snapshot.DurationMs,
                ThresholdValue = _thresholdMs
            };
            return true;
        }

        alert = null;
        return false;
    }
}

public sealed class SlowRedisDiagnosticsRule : IDiagnosticRule, IAlertRule
{
    public string RuleId => "RL005_SLOW_REDIS";
    public string Name => "Slow Redis Command";

    private readonly double _thresholdMs;

    public SlowRedisDiagnosticsRule(double thresholdMs = 100.0)
    {
        _thresholdMs = thresholdMs > 0 ? thresholdMs : 100.0;
    }

    public bool Evaluate(TraceSnapshot snapshot, out string reason)
    {
        if (snapshot.RedisDetails != null && snapshot.DurationMs > _thresholdMs)
        {
            reason = string.Format(
                CultureInfo.InvariantCulture,
                "Redis command '{0}' took {1:F2} ms, exceeding threshold of {2:F2} ms.",
                snapshot.RedisDetails.Command, snapshot.DurationMs, _thresholdMs);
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
                RuleId = RuleId,
                RuleName = Name,
                Message = reason,
                Severity = snapshot.DurationMs > (_thresholdMs * 3) ? AlertSeverity.Critical : AlertSeverity.Warning,
                TraceId = snapshot.TraceId,
                OperationName = snapshot.Endpoint.Length > 0 ? snapshot.Endpoint : snapshot.OperationName,
                ServiceName = snapshot.ServiceName,
                Environment = snapshot.Environment,
                InstanceId = snapshot.InstanceId,
                TriggerValue = snapshot.DurationMs,
                ThresholdValue = _thresholdMs
            };
            return true;
        }

        alert = null;
        return false;
    }
}
