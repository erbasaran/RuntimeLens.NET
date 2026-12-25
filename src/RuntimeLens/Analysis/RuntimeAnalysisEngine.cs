using System.Collections.Concurrent;
using System.Globalization;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis.Rules;
using RuntimeLens.Analytics;
using RuntimeLens.Options;
using RuntimeLens.Storage;
using RuntimeLens.Tracing;

namespace RuntimeLens.Analysis;

/// <summary>
/// Enterprise diagnostic and alerting engine evaluating span rules, log severity rules,
/// and periodic metric/runtime rules with consecutive-failure tracking, deduplication,
/// cooldowns, recovery transitions, acknowledgement, history, and notification dispatch.
/// </summary>
public sealed class RuntimeAnalysisEngine : IRuntimeAnalysisEngine
{
    private const int MaxTrackedOperations = 5000;

    /// <summary>An incident whose service or instance has not reported for this long is closed: the process probably no longer exists.</summary>
    private static readonly TimeSpan MinimumNoDataTimeout = TimeSpan.FromMinutes(5);

    /// <summary>How often a lasting incident is stored again, so that other processes can tell that it is still observed.</summary>
    private static readonly TimeSpan ObservationInterval = TimeSpan.FromMinutes(1);

    // Rules are registered rarely and evaluated for every span, so they are kept in arrays that are replaced on change.
    private IDiagnosticRule[] _diagnosticRules = Array.Empty<IDiagnosticRule>();
    private IAlertRule[] _alertRules = Array.Empty<IAlertRule>();
    private INotificationProvider[] _notificationProviders = Array.Empty<INotificationProvider>();
    private AlertRuleDefinition[] _definitions = Array.Empty<AlertRuleDefinition>();
    private readonly ConcurrentDictionary<string, AlertRuleDefinition> _ruleDefinitions = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _alertLock = new();
    private readonly List<DiagnosticAlert> _alertHistory = new();
    private readonly Dictionary<string, DateTime> _lastFiredUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AlertCondition> _conditions = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxHistory;
    private readonly int _minimumRequestCount;
    private readonly bool _alertingEnabled;

    /// <summary>Time without data after which an incident is closed.</summary>
    internal TimeSpan NoDataTimeout { get; set; }

    public RuntimeAnalysisEngine() : this(500.0)
    {
    }

    public RuntimeAnalysisEngine(double slowRequestThresholdMs)
        : this(CreateDefaultOptions(slowRequestThresholdMs))
    {
    }

    public RuntimeAnalysisEngine(RuntimeLensOptions options)
    {
        options ??= new RuntimeLensOptions();
        _alertingEnabled = options.EnableAlerting && options.Alerting.Enabled;
        _maxHistory = Math.Max(100, options.Retention.MaxAlertsInMemory);
        _minimumRequestCount = Math.Max(1, options.Alerting.MinimumRequestCount);
        var threeRuns = TimeSpan.FromTicks(options.Alerting.EvaluationInterval.Ticks * 3);
        NoDataTimeout = threeRuns > MinimumNoDataTimeout ? threeRuns : MinimumNoDataTimeout;

        var slowMs = options.Filters.SlowRequestThresholdMs > 0 ? options.Filters.SlowRequestThresholdMs : 500.0;
        RegisterAlertRule(new SlowRequestDiagnosticsRule(slowMs));
        RegisterAlertRule(new HighMemoryDiagnosticsRule(options.Alerting.HighMemoryAllocationBytes));
        RegisterAlertRule(new HighGcDiagnosticsRule());
        RegisterAlertRule(new SlowSqlDiagnosticsRule(options.Alerting.SlowSqlThresholdMs));
        RegisterAlertRule(new SlowRedisDiagnosticsRule(options.Alerting.SlowRedisThresholdMs));

        RegisterDefaultPeriodicRules(options, slowMs);

        foreach (var customRule in options.Alerting.CustomRules)
        {
            RegisterRuleDefinition(customRule);
        }
    }

    private static RuntimeLensOptions CreateDefaultOptions(double slowRequestThresholdMs)
    {
        var opts = new RuntimeLensOptions();
        opts.Filters.SlowRequestThresholdMs = slowRequestThresholdMs > 0 ? slowRequestThresholdMs : 500.0;
        return opts;
    }

    private void RegisterDefaultPeriodicRules(RuntimeLensOptions options, double slowMs)
    {
        var cooldown = options.Alerting.DefaultCooldown;

        RegisterRuleDefinition(new AlertRuleDefinition
        {
            Id = "RL001_SLOW_REQUEST",
            Name = "Slow Request Detection",
            ConditionType = AlertConditionType.SlowRequest,
            Threshold = slowMs,
            CriticalThreshold = slowMs * 3,
            Severity = AlertSeverity.Warning,
            Cooldown = cooldown
        });

        RegisterRuleDefinition(new AlertRuleDefinition
        {
            Id = "RL002_HIGH_MEMORY",
            Name = "High Memory Allocation",
            ConditionType = AlertConditionType.HighMemoryAllocation,
            Threshold = options.Alerting.HighMemoryAllocationBytes / (1024.0 * 1024.0),
            Severity = AlertSeverity.Warning,
            Cooldown = cooldown
        });

        RegisterRuleDefinition(new AlertRuleDefinition
        {
            Id = "RL003_HIGH_GC",
            Name = "High GC Activity",
            ConditionType = AlertConditionType.HighGc,
            Threshold = HighGcDiagnosticsRule.Gen2Threshold,
            CriticalThreshold = HighGcDiagnosticsRule.Gen2Threshold * 3,
            Severity = AlertSeverity.Warning,
            Cooldown = cooldown
        });

        RegisterRuleDefinition(new AlertRuleDefinition
        {
            Id = "RL004_SLOW_SQL",
            Name = "Slow SQL Query",
            ConditionType = AlertConditionType.SlowSql,
            Threshold = options.Alerting.SlowSqlThresholdMs,
            CriticalThreshold = options.Alerting.SlowSqlThresholdMs * 3,
            Severity = AlertSeverity.Warning,
            Cooldown = cooldown
        });

        RegisterRuleDefinition(new AlertRuleDefinition
        {
            Id = "RL005_SLOW_REDIS",
            Name = "Slow Redis Command",
            ConditionType = AlertConditionType.SlowRedis,
            Threshold = options.Alerting.SlowRedisThresholdMs,
            CriticalThreshold = options.Alerting.SlowRedisThresholdMs * 3,
            Severity = AlertSeverity.Warning,
            Cooldown = cooldown
        });

        RegisterRuleDefinition(new AlertRuleDefinition
        {
            Id = "RL010_ERROR_RATE",
            Name = "High HTTP Error Rate",
            ConditionType = AlertConditionType.ErrorRate,
            Threshold = options.Alerting.ErrorRateThresholdPercent,
            CriticalThreshold = Math.Min(100.0, options.Alerting.ErrorRateThresholdPercent * 2.5),
            Severity = AlertSeverity.Warning,
            ConsecutiveFailures = 2,
            Cooldown = cooldown
        });

        RegisterRuleDefinition(new AlertRuleDefinition
        {
            Id = "RL011_P95_LATENCY",
            Name = "High P95 Latency",
            ConditionType = AlertConditionType.P95Latency,
            Threshold = options.Alerting.P95LatencyThresholdMs,
            CriticalThreshold = options.Alerting.P95LatencyThresholdMs * 2,
            Severity = AlertSeverity.Warning,
            ConsecutiveFailures = 2,
            Cooldown = cooldown
        });

        RegisterRuleDefinition(new AlertRuleDefinition
        {
            Id = "RL012_P99_LATENCY",
            Name = "High P99 Latency",
            ConditionType = AlertConditionType.P99Latency,
            Threshold = options.Alerting.P99LatencyThresholdMs,
            CriticalThreshold = options.Alerting.P99LatencyThresholdMs * 2,
            Severity = AlertSeverity.Warning,
            ConsecutiveFailures = 2,
            Cooldown = cooldown
        });

        RegisterRuleDefinition(new AlertRuleDefinition
        {
            Id = "RL013_HIGH_CPU",
            Name = "High CPU Usage",
            ConditionType = AlertConditionType.CpuUsage,
            Threshold = options.Alerting.CpuThresholdPercent,
            CriticalThreshold = 95.0,
            Severity = AlertSeverity.Warning,
            ConsecutiveFailures = 2,
            Cooldown = cooldown
        });

        RegisterRuleDefinition(new AlertRuleDefinition
        {
            Id = "RL014_PROCESS_MEMORY",
            Name = "High Process Memory",
            ConditionType = AlertConditionType.ProcessMemoryMb,
            Threshold = options.Alerting.ProcessMemoryThresholdMb,
            CriticalThreshold = options.Alerting.ProcessMemoryThresholdMb * 1.5,
            Severity = AlertSeverity.Warning,
            ConsecutiveFailures = 2,
            Cooldown = cooldown
        });

        RegisterRuleDefinition(new AlertRuleDefinition
        {
            Id = "RL015_THREADPOOL_QUEUE",
            Name = "ThreadPool Queue Backlog",
            ConditionType = AlertConditionType.ThreadPoolQueue,
            Threshold = options.Alerting.ThreadPoolQueueThreshold,
            CriticalThreshold = options.Alerting.ThreadPoolQueueThreshold * 3,
            Severity = AlertSeverity.Warning,
            ConsecutiveFailures = 2,
            Cooldown = cooldown
        });
    }

    public void RegisterRule(IDiagnosticRule rule)
    {
        if (rule is not null) Append(ref _diagnosticRules, rule);
    }

    public void RegisterAlertRule(IAlertRule rule)
    {
        if (rule is not null) Append(ref _alertRules, rule);
    }

    private void Append<T>(ref T[] items, T item)
    {
        lock (_alertLock)
        {
            var updated = new T[items.Length + 1];
            Array.Copy(items, updated, items.Length);
            updated[items.Length] = item;
            Volatile.Write(ref items, updated);
        }
    }

    public void RegisterRuleDefinition(AlertRuleDefinition definition)
    {
        if (definition is null || string.IsNullOrWhiteSpace(definition.Id)) return;
        lock (_alertLock)
        {
            _ruleDefinitions[definition.Id] = definition;
            Volatile.Write(ref _definitions, _ruleDefinitions.Values.ToArray());
        }
    }

    public void RegisterNotificationProvider(INotificationProvider provider)
    {
        if (provider is not null) Append(ref _notificationProviders, provider);
    }

    public IReadOnlyList<AlertRuleDefinition> GetRuleDefinitions()
    {
        return Volatile.Read(ref _definitions).OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public IReadOnlyList<DiagnosticAlert> Analyze(TraceSnapshot snapshot)
    {
        if (snapshot is null || !_alertingEnabled) return Array.Empty<DiagnosticAlert>();

        List<DiagnosticAlert>? generatedAlerts = null;

        // 1. Evaluate IAlertRule implementations
        foreach (var rule in Volatile.Read(ref _alertRules))
        {
            if (_ruleDefinitions.TryGetValue(rule.RuleId, out var definition) && !definition.Enabled) continue;

            try
            {
                if (rule.Evaluate(snapshot, out var alert) && alert is not null)
                {
                    if (string.IsNullOrEmpty(alert.RuleId)) alert.RuleId = rule.RuleId;
                    if (TryRecordSpanAlert(alert))
                    {
                        (generatedAlerts ??= new List<DiagnosticAlert>()).Add(alert);
                    }
                }
            }
            catch
            {
                // Rule evaluation errors are isolated
            }
        }

        // 2. Evaluate standalone IDiagnosticRule implementations (avoiding duplicates with rules that also implement IAlertRule)
        foreach (var diagRule in Volatile.Read(ref _diagnosticRules))
        {
            if (diagRule is IAlertRule) continue;

            try
            {
                if (diagRule.Evaluate(snapshot, out var reason))
                {
                    var alert = new DiagnosticAlert
                    {
                        RuleId = diagRule.RuleId,
                        RuleName = diagRule.Name,
                        Message = string.IsNullOrEmpty(reason) ? $"Rule '{diagRule.Name}' triggered on '{snapshot.OperationName}'." : reason,
                        Severity = AlertSeverity.Warning,
                        TraceId = snapshot.TraceId,
                        OperationName = snapshot.Endpoint.Length > 0 ? snapshot.Endpoint : snapshot.OperationName,
                        ServiceName = snapshot.ServiceName,
                        Environment = snapshot.Environment,
                        InstanceId = snapshot.InstanceId
                    };

                    if (TryRecordSpanAlert(alert))
                    {
                        (generatedAlerts ??= new List<DiagnosticAlert>()).Add(alert);
                    }
                }
            }
            catch
            {
                // Isolate rule failure
            }
        }

        if (generatedAlerts is null) return Array.Empty<DiagnosticAlert>();
        DispatchNotifications(generatedAlerts);
        return generatedAlerts;
    }

    public IReadOnlyList<DiagnosticAlert> AnalyzeLog(LogRecord logRecord)
    {
        if (logRecord is null || !_alertingEnabled) return Array.Empty<DiagnosticAlert>();

        List<DiagnosticAlert>? generated = null;

        foreach (var rule in Volatile.Read(ref _definitions))
        {
            if (!rule.Enabled || rule.ConditionType != AlertConditionType.LogSeverity)
                continue;

            if (logRecord.Severity >= rule.MinLogSeverity)
            {
                var alert = new DiagnosticAlert
                {
                    RuleId = rule.Id,
                    RuleName = string.IsNullOrEmpty(rule.Name) ? "Log Severity Alert" : rule.Name,
                    Message = $"[{logRecord.Severity}] {logRecord.Category}: {logRecord.Message}",
                    Severity = logRecord.Severity >= LogSeverity.Critical ? AlertSeverity.Critical : rule.Severity,
                    TraceId = logRecord.TraceId,
                    ServiceName = logRecord.ServiceName,
                    Environment = logRecord.Environment,
                    InstanceId = logRecord.InstanceId
                };

                if (TryRecordRuleWithCooldown(rule, alert))
                {
                    (generated ??= new List<DiagnosticAlert>()).Add(alert);
                }
            }
        }

        if (generated is null) return Array.Empty<DiagnosticAlert>();
        DispatchNotifications(generated);
        return generated;
    }

    public IReadOnlyList<DiagnosticAlert> EvaluatePeriodicMetrics(
        RuntimeMetricsSnapshot? runtimeSnapshot,
        IReadOnlyList<TraceSnapshot> recentTraces,
        IReadOnlyList<MetricPoint> recentMetrics)
        => EvaluatePeriodicMetrics(
            runtimeSnapshot is null ? Array.Empty<RuntimeMetricsSnapshot>() : new[] { runtimeSnapshot },
            recentTraces.Count == 0 ? Array.Empty<SpanRollup>() : SpanRollupAggregator.Aggregate(recentTraces, 60),
            recentMetrics).Created;

    /// <summary>
    /// Evaluates request rules per service, process rules per instance, and custom metric rules per service.
    /// </summary>
    /// <param name="runtimeSnapshots">Latest sample of each instance.</param>
    /// <param name="recentRollups">Requests of the evaluation window.</param>
    /// <param name="recentMetrics">Latest values of custom metrics.</param>
    /// <param name="closeSilent">Closes incidents without data. Must be <c>false</c> when the data could not be read.</param>
    internal AlertEvaluation EvaluatePeriodicMetrics(
        IReadOnlyList<RuntimeMetricsSnapshot> runtimeSnapshots,
        IReadOnlyList<SpanRollup> recentRollups,
        IReadOnlyList<MetricPoint> recentMetrics,
        bool closeSilent = true)
    {
        var evaluation = new AlertEvaluation();
        if (!_alertingEnabled) return evaluation;

        var now = DateTime.UtcNow;
        var notifications = new List<DiagnosticAlert>();
        var services = recentRollups.Where(r => r.IsEntry)
            .GroupBy(r => (r.ServiceName, r.Environment))
            .Select(g => RequestStatistics.From(g.Key.ServiceName, g.Key.Environment, g))
            .ToList();

        foreach (var rule in Volatile.Read(ref _definitions))
        {
            if (!rule.Enabled) continue;

            switch (rule.ConditionType)
            {
                case AlertConditionType.ErrorRate:
                case AlertConditionType.P95Latency:
                case AlertConditionType.P99Latency:
                case AlertConditionType.ExceptionCount:
                    foreach (var service in services)
                    {
                        if (rule.ConditionType != AlertConditionType.ExceptionCount && service.Count < _minimumRequestCount) continue;
                        var observed = rule.ConditionType switch
                        {
                            AlertConditionType.ErrorRate => (double)service.Errors / service.Count * 100.0,
                            AlertConditionType.P95Latency => service.Histogram.Percentile(95),
                            AlertConditionType.P99Latency => service.Histogram.Percentile(99),
                            _ => service.Exceptions
                        };
                        EvaluateValue(rule, observed, service.ServiceName, service.Environment, string.Empty, now, evaluation, notifications);
                    }
                    break;

                case AlertConditionType.CpuUsage:
                case AlertConditionType.ProcessMemoryMb:
                case AlertConditionType.ThreadPoolQueue:
                    foreach (var runtime in runtimeSnapshots)
                    {
                        var observed = rule.ConditionType switch
                        {
                            AlertConditionType.CpuUsage => runtime.CpuUsagePercent,
                            AlertConditionType.ProcessMemoryMb => runtime.WorkingSetBytes / (1024.0 * 1024.0),
                            _ => runtime.ThreadPoolQueueLength
                        };
                        EvaluateValue(rule, observed, runtime.ServiceName, runtime.Environment, runtime.InstanceId, now, evaluation, notifications);
                    }
                    break;

                case AlertConditionType.CustomMetric when !string.IsNullOrWhiteSpace(rule.MetricName):
                    foreach (var metric in recentMetrics
                        .Where(m => m.Name.Equals(rule.MetricName, StringComparison.OrdinalIgnoreCase))
                        .GroupBy(m => (m.ServiceName, m.Environment, m.InstanceId)))
                    {
                        var latest = metric.OrderByDescending(m => m.TimestampUtc).First();
                        EvaluateValue(rule, latest.Value, latest.ServiceName, latest.Environment, latest.InstanceId, now, evaluation, notifications);
                    }
                    break;
            }
        }

        if (closeSilent) CloseSilentConditions(now, evaluation);
        notifications.AddRange(evaluation.Created);
        DispatchNotifications(notifications);
        return evaluation;
    }

    private sealed class RequestStatistics
    {
        public string ServiceName { get; private set; } = string.Empty;
        public string Environment { get; private set; } = string.Empty;
        public long Count { get; private set; }
        public long Errors { get; private set; }
        public long Exceptions { get; private set; }
        public LatencyHistogram Histogram { get; } = new();

        public static RequestStatistics From(string service, string environment, IEnumerable<SpanRollup> rows)
        {
            var result = new RequestStatistics { ServiceName = service, Environment = environment };
            foreach (var row in rows)
            {
                result.Count += row.Count;
                result.Errors += row.ErrorCount;
                if (row.ErrorType.Length > 0 && !row.ErrorType.StartsWith("HTTP ", StringComparison.Ordinal)) result.Exceptions += row.ErrorCount;
                result.Histogram.Merge(row.Histogram);
            }
            return result;
        }
    }

    private AlertCondition GetCondition(AlertRuleDefinition rule, string service, string environment, string instance)
    {
        var key = string.Join("|", rule.Id, service, environment, instance);
        if (!_conditions.TryGetValue(key, out var condition))
        {
            condition = new AlertCondition { RuleId = rule.Id, ServiceName = service, Environment = environment, InstanceId = instance };
            _conditions[key] = condition;
        }
        condition.Cooldown = rule.Cooldown;
        return condition;
    }

    private void EvaluateValue(
        AlertRuleDefinition rule, double value, string service, string environment, string instance, DateTime now, AlertEvaluation evaluation, List<DiagnosticAlert> reminders)
    {
        lock (_alertLock)
        {
            var condition = GetCondition(rule, service, environment, instance);
            condition.LastSeenUtc = now;

            if (!Compare(value, rule.Threshold, rule.Operator))
            {
                condition.Breaches = 0;
                Resolve(condition, now, evaluation, value, string.Format(
                    CultureInfo.InvariantCulture, "Rule '{0}' recovered: observed value {1:F2} returned within threshold {2:F2}.", rule.Name, value, rule.Threshold));
                return;
            }

            condition.Breaches++;
            var severity = rule.CriticalThreshold.HasValue && Compare(value, rule.CriticalThreshold.Value, rule.Operator) ? AlertSeverity.Critical : rule.Severity;
            var message = string.Format(
                CultureInfo.InvariantCulture, "Rule '{0}' triggered: observed value {1:F2} breached threshold {2:F2}.", rule.Name, value, rule.Threshold);

            // One alert per incident. Channels are reminded according to their own repeat interval until somebody acknowledges it.
            if (condition.OpenAlert is { } open)
            {
                open.TriggerValue = Math.Round(value, 2);
                var isEscalation = severity > open.Severity;
                if (isEscalation)
                {
                    // Whoever acknowledged the warning has not seen that it became critical.
                    open.Severity = severity;
                    open.Message = message;
                    open.State = AlertState.Firing;
                }

                if (isEscalation || now - (open.LastObservedUtc ?? open.TimestampUtc) >= ObservationInterval)
                {
                    open.LastObservedUtc = now;
                    evaluation.Updated.Add(open);
                }

                if (isEscalation || (open.State == AlertState.Firing && now - condition.LastFiredUtc >= rule.Cooldown))
                {
                    condition.LastFiredUtc = now;
                    reminders.Add(open);
                }
                return;
            }

            if (condition.Breaches < Math.Max(1, rule.ConsecutiveFailures) || now - condition.LastFiredUtc < rule.Cooldown) return;

            var alert = CreatePeriodicAlert(rule.Id, rule.Name, value, rule.Threshold, service, environment, instance);
            alert.Message = message;
            alert.Severity = severity;
            alert.LastObservedUtc = now;

            condition.LastFiredUtc = now;
            condition.Alert = alert;
            AddHistoryInternal(alert);
            evaluation.Created.Add(alert);
        }
    }

    /// <summary>Closes the incident of a condition, if there is one, and records the recovery.</summary>
    private void Resolve(AlertCondition condition, DateTime now, AlertEvaluation evaluation, double? value, string message)
    {
        var open = condition.OpenAlert;
        condition.Alert = null;
        if (open is null) return;

        open.State = AlertState.Resolved;
        open.ResolvedAtUtc = now;

        var recovery = CreatePeriodicAlert(condition.RuleId, $"{open.RuleName} (Recovered)", value, open.ThresholdValue, condition.ServiceName, condition.Environment, condition.InstanceId);
        recovery.Message = message;
        recovery.Severity = AlertSeverity.Info;
        recovery.State = AlertState.Resolved;
        recovery.ResolvedAtUtc = now;
        recovery.ResolvesAlertId = open.Id;

        AddHistoryInternal(recovery);
        evaluation.Created.Add(recovery);
    }

    /// <summary>Closes incidents of services and instances that no longer report, for example after a deployment with new instance names.</summary>
    private void CloseSilentConditions(DateTime now, AlertEvaluation evaluation)
    {
        lock (_alertLock)
        {
            foreach (var pair in _conditions.ToList())
            {
                var condition = pair.Value;
                if (now - condition.LastSeenUtc < NoDataTimeout) continue;

                if (condition.OpenAlert is { } open)
                {
                    Resolve(condition, now, evaluation, null, string.Format(
                        CultureInfo.InvariantCulture, "Rule '{0}' closed: no data has been received for {1:F0} minutes.", open.RuleName, NoDataTimeout.TotalMinutes));
                }

                // Remembered until the cooldown is over, so that an unstable service does not notify more often than a stable one.
                if (now - condition.LastFiredUtc >= condition.Cooldown) _conditions.Remove(pair.Key);
            }
        }
    }

    /// <summary>
    /// Applies changes that were made in the store, for example by the dashboard of another process, and takes over incidents that
    /// were opened before a restart or by the process that evaluated the rules until now.
    /// </summary>
    /// <param name="stored">Open alerts of the store.</param>
    /// <param name="isComplete">Whether <paramref name="stored"/> contains all open alerts.</param>
    /// <param name="isUnsaved">Returns whether an alert still has to be written to the store.</param>
    /// <param name="isResponsible">Returns whether this process evaluates the rule of an alert.</param>
    internal void SynchronizeOpenAlerts(IReadOnlyList<DiagnosticAlert> stored, bool isComplete, Func<DiagnosticAlert, bool> isUnsaved, Func<DiagnosticAlert, bool> isResponsible)
    {
        var now = DateTime.UtcNow;
        lock (_alertLock)
        {
            var storedById = new Dictionary<string, DiagnosticAlert>(StringComparer.OrdinalIgnoreCase);
            foreach (var alert in stored) storedById[alert.Id] = alert;

            foreach (var condition in _conditions.Values)
            {
                if (condition.OpenAlert is not { } open || isUnsaved(open)) continue;
                if (storedById.TryGetValue(open.Id, out var current))
                {
                    open.State = current.State;
                    open.AcknowledgedAtUtc = current.AcknowledgedAtUtc;
                    open.AcknowledgedBy = current.AcknowledgedBy;
                }
                else if (isComplete)
                {
                    open.State = AlertState.Resolved;
                    open.ResolvedAtUtc = now;
                }
            }

            foreach (var alert in stored)
            {
                if (alert.ResolvesAlertId.Length > 0 || !_ruleDefinitions.TryGetValue(alert.RuleId, out var rule) || !IsPeriodic(rule.ConditionType) || !isResponsible(alert)) continue;

                var condition = GetCondition(rule, alert.ServiceName, alert.Environment, alert.InstanceId);
                if (condition.OpenAlert != null) continue;
                condition.Alert = alert;
                condition.LastSeenUtc = now;
                condition.LastFiredUtc = now;
                if (_alertHistory.All(a => a.Id != alert.Id)) AddHistoryInternal(alert);
            }
        }
    }

    /// <summary>Stops observing a service because another process evaluates its rules now. Its incidents stay open.</summary>
    internal void Release(string serviceName, string environment, string ownInstanceId)
    {
        lock (_alertLock)
        {
            foreach (var pair in _conditions.ToList())
            {
                var condition = pair.Value;
                if (condition.ServiceName == serviceName && condition.Environment == environment && condition.InstanceId != ownInstanceId) _conditions.Remove(pair.Key);
            }
        }
    }

    private static bool IsPeriodic(AlertConditionType type) => type
        is AlertConditionType.ErrorRate or AlertConditionType.P95Latency or AlertConditionType.P99Latency or AlertConditionType.ExceptionCount
        or AlertConditionType.CpuUsage or AlertConditionType.ProcessMemoryMb or AlertConditionType.ThreadPoolQueue or AlertConditionType.CustomMetric;

    private static DiagnosticAlert CreatePeriodicAlert(
        string ruleId, string name, double? value, double? threshold, string service, string environment, string instance) => new()
    {
        RuleId = ruleId,
        RuleName = name,
        ServiceName = service,
        Environment = environment,
        InstanceId = instance,
        TriggerValue = value.HasValue ? Math.Round(value.Value, 2) : null,
        ThresholdValue = threshold
    };

    /// <summary>Returns whether the alert reports a condition that is still being observed.</summary>
    internal bool IsOngoing(string alertId)
    {
        lock (_alertLock)
        {
            return _conditions.Values.Any(c => c.OpenAlert?.Id == alertId);
        }
    }

    /// <summary>Mirrors a state change that was made in the store.</summary>
    internal void MarkResolved(string alertId)
    {
        lock (_alertLock)
        {
            var alert = _alertHistory.FirstOrDefault(a => a.Id == alertId);
            if (alert is null || alert.State == AlertState.Resolved) return;
            alert.State = AlertState.Resolved;
            alert.ResolvedAtUtc = DateTime.UtcNow;
        }
    }

    public IReadOnlyList<DiagnosticAlert> GetActiveAlerts()
    {
        lock (_alertLock)
        {
            return _alertHistory
                .Where(a => a.State != AlertState.Resolved)
                .GroupBy(a => string.IsNullOrEmpty(a.TraceId) ? a.Id : $"{a.TraceId}_{a.RuleName}")
                .Select(g => g.First())
                .OrderByDescending(a => a.TimestampUtc)
                .ToList();
        }
    }

    public IReadOnlyList<DiagnosticAlert> GetAlertHistory(AlertQueryOptions? options = null)
    {
        options ??= new AlertQueryOptions();
        var limit = Math.Max(1, Math.Min(1000, options.Limit));

        lock (_alertLock)
        {
            return _alertHistory.Where(a => TraceQueryEngine.MatchesAlert(a, options)).OrderByDescending(a => a.TimestampUtc).Take(limit).ToList();
        }
    }

    public bool AcknowledgeAlert(string alertId, string? acknowledgedBy = null)
    {
        if (string.IsNullOrWhiteSpace(alertId)) return false;

        lock (_alertLock)
        {
            var alert = _alertHistory.FirstOrDefault(a => a.Id.Equals(alertId, StringComparison.OrdinalIgnoreCase));
            if (alert is null) return false;

            alert.State = AlertState.Acknowledged;
            alert.AcknowledgedAtUtc = DateTime.UtcNow;
            alert.AcknowledgedBy = acknowledgedBy ?? "dashboard";
            return true;
        }
    }

    public void ClearAlerts()
    {
        lock (_alertLock)
        {
            _alertHistory.Clear();
            _conditions.Clear();
            _lastFiredUtc.Clear();
        }
    }

    /// <summary>Forgets certain alerts. A condition that still applies is reported again as a new alert.</summary>
    internal void ClearAlerts(IReadOnlyCollection<string> alertIds)
    {
        var ids = new HashSet<string>(alertIds, StringComparer.OrdinalIgnoreCase);
        lock (_alertLock)
        {
            _alertHistory.RemoveAll(a => ids.Contains(a.Id));
            foreach (var key in _conditions.Where(c => c.Value.OpenAlert is { } alert && ids.Contains(alert.Id)).Select(c => c.Key).ToList())
            {
                _conditions.Remove(key);
            }
        }
    }

    private bool TryRecordSpanAlert(DiagnosticAlert alert)
    {
        lock (_alertLock)
        {
            // One alert per trace and rule, regardless of how many of its spans match.
            if (!string.IsNullOrEmpty(alert.TraceId) &&
                _alertHistory.Any(a => a.State != AlertState.Resolved && a.TraceId == alert.TraceId && a.RuleName == alert.RuleName))
            {
                return false;
            }

            // A permanently slow endpoint would otherwise produce one alert per request.
            if (_ruleDefinitions.TryGetValue(alert.RuleId, out var definition) && definition.Cooldown > TimeSpan.Zero)
            {
                var key = string.Join("|", alert.RuleId, alert.ServiceName, alert.InstanceId, alert.OperationName);
                var now = DateTime.UtcNow;
                if (_lastFiredUtc.TryGetValue(key, out var lastFired) && now - lastFired < definition.Cooldown) return false;
                if (_lastFiredUtc.Count >= MaxTrackedOperations) _lastFiredUtc.Clear();
                _lastFiredUtc[key] = now;
            }

            AddHistoryInternal(alert);
            return true;
        }
    }

    private bool TryRecordRuleWithCooldown(AlertRuleDefinition rule, DiagnosticAlert alert)
    {
        lock (_alertLock)
        {
            // Errors of one service must not hide those of another.
            var key = string.Join("|", rule.Id, alert.ServiceName, alert.Environment, alert.InstanceId);
            var now = DateTime.UtcNow;
            if (_lastFiredUtc.TryGetValue(key, out var lastFired) && now - lastFired < rule.Cooldown) return false;
            if (_lastFiredUtc.Count >= MaxTrackedOperations) _lastFiredUtc.Clear();

            _lastFiredUtc[key] = now;
            AddHistoryInternal(alert);
            return true;
        }
    }

    private void AddHistoryInternal(DiagnosticAlert alert)
    {
        _alertHistory.Add(alert);
        while (_alertHistory.Count > _maxHistory)
        {
            _alertHistory.RemoveAt(0);
        }
    }

    private void DispatchNotifications(List<DiagnosticAlert> alerts)
    {
        var providers = Volatile.Read(ref _notificationProviders);
        if (alerts.Count == 0 || providers.Length == 0) return;

        foreach (var item in alerts)
        {
            // Deliveries run in the background. By then the incident may have changed.
            var alert = item.Copy();
            foreach (var provider in providers)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // Deliveries are RuntimeLens traffic and must not show up as dependencies of the application.
                        using (RuntimeLensActivityContext.SuppressInstrumentation())
                        {
                            await provider.NotifyAsync(alert, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                        // Notification provider errors must never impact host application
                    }
                });
            }
        }
    }

    private static bool Compare(double value, double threshold, AlertOperator op) => op switch
    {
        AlertOperator.GreaterThan => value > threshold,
        AlertOperator.GreaterThanOrEqual => value >= threshold,
        AlertOperator.LessThan => value < threshold,
        AlertOperator.LessThanOrEqual => value <= threshold,
        _ => value > threshold
    };
}
