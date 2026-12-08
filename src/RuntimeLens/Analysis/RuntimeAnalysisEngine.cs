using System.Collections.Concurrent;
using System.Globalization;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis.Rules;
using RuntimeLens.Options;

namespace RuntimeLens.Analysis;

/// <summary>
/// Enterprise diagnostic and alerting engine evaluating span rules, log severity rules,
/// and periodic metric/runtime rules with consecutive-failure tracking, deduplication,
/// cooldowns, recovery transitions, acknowledgement, history, and notification dispatch.
/// </summary>
public sealed class RuntimeAnalysisEngine : IRuntimeAnalysisEngine
{
    private readonly ConcurrentBag<IDiagnosticRule> _diagnosticRules = new();
    private readonly ConcurrentBag<IAlertRule> _alertRules = new();
    private readonly ConcurrentDictionary<string, AlertRuleDefinition> _ruleDefinitions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentBag<INotificationProvider> _notificationProviders = new();

    private readonly object _alertLock = new();
    private readonly List<DiagnosticAlert> _alertHistory = new();
    private readonly Dictionary<string, DateTime> _lastFiredUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _consecutiveBreaches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DiagnosticAlert> _activePeriodicAlerts = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxHistory;
    private readonly bool _alertingEnabled;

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
            Name = "High GC Trigger Rate",
            ConditionType = AlertConditionType.HighGc,
            Threshold = 1,
            Severity = AlertSeverity.Critical,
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
        if (rule is not null) _diagnosticRules.Add(rule);
    }

    public void RegisterAlertRule(IAlertRule rule)
    {
        if (rule is not null) _alertRules.Add(rule);
    }

    public void RegisterRuleDefinition(AlertRuleDefinition definition)
    {
        if (definition is null || string.IsNullOrWhiteSpace(definition.Id)) return;
        _ruleDefinitions[definition.Id] = definition;
    }

    public void RegisterNotificationProvider(INotificationProvider provider)
    {
        if (provider is not null) _notificationProviders.Add(provider);
    }

    public IReadOnlyList<AlertRuleDefinition> GetRuleDefinitions()
    {
        return _ruleDefinitions.Values.OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public IReadOnlyList<DiagnosticAlert> Analyze(TraceSnapshot snapshot)
    {
        if (snapshot is null || !_alertingEnabled) return Array.Empty<DiagnosticAlert>();

        var generatedAlerts = new List<DiagnosticAlert>();

        // 1. Evaluate IAlertRule implementations
        foreach (var rule in _alertRules)
        {
            try
            {
                if (rule.Evaluate(snapshot, out var alert) && alert is not null)
                {
                    if (string.IsNullOrEmpty(alert.RuleId)) alert.RuleId = rule.RuleId;
                    if (TryRecordSpanAlert(alert))
                    {
                        generatedAlerts.Add(alert);
                    }
                }
            }
            catch
            {
                // Rule evaluation errors are isolated
            }
        }

        // 2. Evaluate standalone IDiagnosticRule implementations (avoiding duplicates with rules that also implement IAlertRule)
        foreach (var diagRule in _diagnosticRules)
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
                        ServiceName = snapshot.ServiceName,
                        Environment = snapshot.Environment,
                        InstanceId = snapshot.InstanceId
                    };

                    if (TryRecordSpanAlert(alert))
                    {
                        generatedAlerts.Add(alert);
                    }
                }
            }
            catch
            {
                // Isolate rule failure
            }
        }

        DispatchNotifications(generatedAlerts);
        return generatedAlerts;
    }

    public IReadOnlyList<DiagnosticAlert> AnalyzeLog(LogRecord logRecord)
    {
        if (logRecord is null || !_alertingEnabled) return Array.Empty<DiagnosticAlert>();

        var generated = new List<DiagnosticAlert>();

        foreach (var rule in _ruleDefinitions.Values)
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
                    generated.Add(alert);
                }
            }
        }

        DispatchNotifications(generated);
        return generated;
    }

    public IReadOnlyList<DiagnosticAlert> EvaluatePeriodicMetrics(
        RuntimeMetricsSnapshot? runtimeSnapshot,
        IReadOnlyList<TraceSnapshot> recentTraces,
        IReadOnlyList<MetricPoint> recentMetrics)
    {
        if (!_alertingEnabled) return Array.Empty<DiagnosticAlert>();

        var generated = new List<DiagnosticAlert>();
        var rootTraces = recentTraces.Where(t => string.IsNullOrEmpty(t.ParentSpanId)).ToList();
        if (rootTraces.Count == 0 && recentTraces.Count > 0)
        {
            rootTraces = recentTraces.ToList();
        }

        var durations = rootTraces.Select(t => t.DurationMs).OrderBy(d => d).ToArray();

        foreach (var rule in _ruleDefinitions.Values)
        {
            if (!rule.Enabled) continue;

            double? observedValue = rule.ConditionType switch
            {
                AlertConditionType.ErrorRate when rootTraces.Count > 0 =>
                    (double)rootTraces.Count(t => t.Exception != null || (t.HttpStatusCode.HasValue && t.HttpStatusCode.Value >= 500)) / rootTraces.Count * 100.0,
                AlertConditionType.P95Latency when durations.Length > 0 => ComputePercentile(durations, 95),
                AlertConditionType.P99Latency when durations.Length > 0 => ComputePercentile(durations, 99),
                AlertConditionType.ExceptionCount => rootTraces.Count(t => t.Exception != null),
                AlertConditionType.CpuUsage when runtimeSnapshot != null => runtimeSnapshot.CpuUsagePercent,
                AlertConditionType.ProcessMemoryMb when runtimeSnapshot != null => runtimeSnapshot.WorkingSetBytes / (1024.0 * 1024.0),
                AlertConditionType.ThreadPoolQueue when runtimeSnapshot != null => runtimeSnapshot.ThreadPoolQueueLength,
                AlertConditionType.CustomMetric when !string.IsNullOrWhiteSpace(rule.MetricName) =>
                    recentMetrics.Where(m => m.Name.Equals(rule.MetricName, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(m => m.TimestampUtc)
                        .Select(m => (double?)m.Value)
                        .FirstOrDefault(),
                _ => null
            };

            if (!observedValue.HasValue) continue;

            var value = observedValue.Value;
            var breached = Compare(value, rule.Threshold, rule.Operator);

            lock (_alertLock)
            {
                if (breached)
                {
                    _consecutiveBreaches.TryGetValue(rule.Id, out var count);
                    count++;
                    _consecutiveBreaches[rule.Id] = count;

                    if (count >= Math.Max(1, rule.ConsecutiveFailures))
                    {
                        var now = DateTime.UtcNow;
                        if (!_lastFiredUtc.TryGetValue(rule.Id, out var lastFired) || (now - lastFired) >= rule.Cooldown)
                        {
                            var severity = rule.CriticalThreshold.HasValue && Compare(value, rule.CriticalThreshold.Value, rule.Operator)
                                ? AlertSeverity.Critical
                                : rule.Severity;

                            var alert = new DiagnosticAlert
                            {
                                RuleId = rule.Id,
                                RuleName = rule.Name,
                                Message = string.Format(
                                    CultureInfo.InvariantCulture,
                                    "Rule '{0}' triggered: observed value {1:F2} breached threshold {2:F2}.",
                                    rule.Name, value, rule.Threshold),
                                Severity = severity,
                                State = AlertState.Firing,
                                ServiceName = runtimeSnapshot?.ServiceName ?? string.Empty,
                                Environment = runtimeSnapshot?.Environment ?? string.Empty,
                                InstanceId = runtimeSnapshot?.InstanceId ?? string.Empty,
                                TriggerValue = Math.Round(value, 2),
                                ThresholdValue = rule.Threshold,
                                TimestampUtc = now
                            };

                            _lastFiredUtc[rule.Id] = now;
                            _activePeriodicAlerts[rule.Id] = alert;
                            AddHistoryInternal(alert);
                            generated.Add(alert);
                        }
                    }
                }
                else
                {
                    _consecutiveBreaches[rule.Id] = 0;

                    if (_activePeriodicAlerts.TryGetValue(rule.Id, out var active) && active.State != AlertState.Resolved)
                    {
                        active.State = AlertState.Resolved;
                        active.ResolvedAtUtc = DateTime.UtcNow;
                        _activePeriodicAlerts.Remove(rule.Id);

                        var recoveryAlert = new DiagnosticAlert
                        {
                            RuleId = rule.Id,
                            RuleName = $"{rule.Name} (Recovered)",
                            Message = string.Format(
                                CultureInfo.InvariantCulture,
                                "Rule '{0}' recovered: observed value {1:F2} returned within threshold {2:F2}.",
                                rule.Name, value, rule.Threshold),
                            Severity = AlertSeverity.Info,
                            State = AlertState.Resolved,
                            ServiceName = runtimeSnapshot?.ServiceName ?? string.Empty,
                            Environment = runtimeSnapshot?.Environment ?? string.Empty,
                            InstanceId = runtimeSnapshot?.InstanceId ?? string.Empty,
                            TriggerValue = Math.Round(value, 2),
                            ThresholdValue = rule.Threshold,
                            ResolvedAtUtc = DateTime.UtcNow
                        };

                        AddHistoryInternal(recoveryAlert);
                        generated.Add(recoveryAlert);
                    }
                }
            }
        }

        DispatchNotifications(generated);
        return generated;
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
            IEnumerable<DiagnosticAlert> query = _alertHistory;

            if (options.State.HasValue)
                query = query.Where(a => a.State == options.State.Value);
            if (options.Severity.HasValue)
                query = query.Where(a => a.Severity == options.Severity.Value);
            if (!string.IsNullOrWhiteSpace(options.RuleId))
                query = query.Where(a => a.RuleId.Equals(options.RuleId, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(options.ServiceName))
                query = query.Where(a => a.ServiceName.Equals(options.ServiceName, StringComparison.OrdinalIgnoreCase));
            if (options.FromUtc.HasValue)
                query = query.Where(a => a.TimestampUtc >= options.FromUtc.Value);
            if (options.ToUtc.HasValue)
                query = query.Where(a => a.TimestampUtc <= options.ToUtc.Value);

            return query.OrderByDescending(a => a.TimestampUtc).Take(limit).ToList();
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
            _activePeriodicAlerts.Clear();
            _lastFiredUtc.Clear();
            _consecutiveBreaches.Clear();
        }
    }

    private bool TryRecordSpanAlert(DiagnosticAlert alert)
    {
        lock (_alertLock)
        {
            // Deduplicate by TraceId + RuleName to prevent parent-child double counting
            if (!string.IsNullOrEmpty(alert.TraceId) &&
                _alertHistory.Any(a => a.State != AlertState.Resolved &&
                                       a.TraceId == alert.TraceId &&
                                       a.RuleName == alert.RuleName))
            {
                return false;
            }

            AddHistoryInternal(alert);
            return true;
        }
    }

    private bool TryRecordRuleWithCooldown(AlertRuleDefinition rule, DiagnosticAlert alert)
    {
        lock (_alertLock)
        {
            var now = DateTime.UtcNow;
            if (_lastFiredUtc.TryGetValue(rule.Id, out var lastFired) && (now - lastFired) < rule.Cooldown)
            {
                return false;
            }

            _lastFiredUtc[rule.Id] = now;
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
        if (alerts.Count == 0 || _notificationProviders.IsEmpty) return;

        foreach (var alert in alerts)
        {
            foreach (var provider in _notificationProviders)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await provider.NotifyAsync(alert, CancellationToken.None).ConfigureAwait(false);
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

    private static double ComputePercentile(double[] sortedValues, double percentile)
    {
        if (sortedValues.Length == 0) return 0.0;
        if (sortedValues.Length == 1) return sortedValues[0];
        var rank = (percentile / 100.0) * (sortedValues.Length - 1);
        var lower = (int)Math.Floor(rank);
        var upper = (int)Math.Ceiling(rank);
        if (lower == upper) return sortedValues[lower];
        return sortedValues[lower] + (rank - lower) * (sortedValues[upper] - sortedValues[lower]);
    }
}
