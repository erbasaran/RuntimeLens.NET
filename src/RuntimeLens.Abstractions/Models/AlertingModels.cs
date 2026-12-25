namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Lifecycle state of an alert instance.
/// </summary>
public enum AlertState
{
    Firing = 0,
    Acknowledged = 1,
    Resolved = 2
}

/// <summary>
/// Telemetry signal categories supported by declarative alert rules.
/// </summary>
public enum AlertConditionType
{
    SlowRequest = 0,
    HighMemoryAllocation = 1,
    HighGc = 2,
    ErrorRate = 3,
    P95Latency = 4,
    P99Latency = 5,
    CpuUsage = 6,
    ProcessMemoryMb = 7,
    ThreadPoolQueue = 8,
    SlowSql = 9,
    SlowRedis = 10,
    ExceptionCount = 11,
    LogSeverity = 12,
    CustomMetric = 13
}

/// <summary>
/// Comparison operator for threshold alert rules.
/// </summary>
public enum AlertOperator
{
    GreaterThan = 0,
    GreaterThanOrEqual = 1,
    LessThan = 2,
    LessThanOrEqual = 3
}

/// <summary>
/// Configurable alert rule definition supporting consecutive failures, cooldown, and recovery.
/// </summary>
public sealed class AlertRuleDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public AlertConditionType ConditionType { get; set; } = AlertConditionType.SlowRequest;
    public string MetricName { get; set; } = string.Empty;
    public double Threshold { get; set; }
    public double? CriticalThreshold { get; set; }
    public AlertOperator Operator { get; set; } = AlertOperator.GreaterThan;
    public AlertSeverity Severity { get; set; } = AlertSeverity.Warning;
    public TimeSpan EvaluationWindow { get; set; } = TimeSpan.FromMinutes(1);
    public int ConsecutiveFailures { get; set; } = 1;
    public TimeSpan Cooldown { get; set; } = TimeSpan.FromMinutes(1);
    public bool Enabled { get; set; } = true;
    public LogSeverity MinLogSeverity { get; set; } = LogSeverity.Error;
}

/// <summary>
/// Query filter for alert history and active alerts.
/// </summary>
public sealed class AlertQueryOptions
{
    public AlertState? State { get; set; }
    public AlertSeverity? Severity { get; set; }
    public string RuleId { get; set; } = string.Empty;
    public DateTime? FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
    public string ServiceName { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;

    /// <summary>When not <c>null</c>, only alerts of the listed services are returned. An empty list matches nothing.</summary>
    public IReadOnlyCollection<string>? AllowedServices { get; set; }
    public int Limit { get; set; } = 200;
}
