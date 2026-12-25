using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analytics;

namespace RuntimeLens.Dashboard.Analytics;

internal sealed partial class TelemetryAnalytics
{
    private const string ClientsNodeId = "clients";
    private const double UnattributedShare = 0.05;
    private const string ServiceType = "service";
    private const int MaxDependencyNodes = 80;
    private const int NodeSeriesPoints = 24;
    private static readonly TimeSpan LinkRange = TimeSpan.FromHours(6);
    private static readonly TimeSpan IdleRange = TimeSpan.FromHours(24);

    private sealed class EdgeBuilder(string source, string target, string type)
    {
        public string Source { get; } = source;
        public string Target { get; } = target;
        public string Type { get; } = type;
        public RollupStats Stats { get; } = new();
        public long? CountOverride { get; set; }
        public bool IsInferred { get; set; }
    }

    /// <summary>
    /// Derives the application map from observed traffic: who calls the services, how the services call each other, and which
    /// databases, caches, brokers, and external APIs they rely on.
    /// </summary>
    public async Task<TopologyGraph> GetTopologyAsync(AnalyticsScope scope, IReadOnlyList<DiagnosticAlert> activeAlerts, CancellationToken cancellationToken)
    {
        // The callers of the selected service belong to its map, so the service filter is applied to the finished graph.
        var data = await LoadAsync(scope with { Service = string.Empty }, cancellationToken).ConfigureAwait(false);
        var links = scope.IsEmpty ? [] : await GetServiceLinksAsync(scope, data, cancellationToken).ConfigureAwait(false);

        var services = data.Rows.Select(r => r.ServiceName).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(s => s, ServiceId, StringComparer.OrdinalIgnoreCase);
        var hosts = MapHostsToServices(data.Entries);
        var callees = links
            .Where(l => services.ContainsKey(l.CalleeService))
            .GroupBy(l => (Caller: l.CallerService.ToUpperInvariant(), Target: l.Target.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.Select(l => l.CalleeService).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

        var edges = new Dictionary<(string, string), EdgeBuilder>();
        EdgeBuilder Edge(string source, string target, string type)
        {
            if (!edges.TryGetValue((source, target), out var edge)) edges[(source, target)] = edge = new EdgeBuilder(source, target, type);
            return edge;
        }

        var dependencies = new Dictionary<string, List<SpanRollup>>(StringComparer.Ordinal);
        foreach (var row in data.Rows)
        {
            if (row.DependencySystem.Length == 0 || !services.TryGetValue(row.ServiceName, out var service)) continue;

            var isRemoteCall = row.DependencyType is DependencyTypes.Http or DependencyTypes.Rpc;
            if (isRemoteCall)
            {
                var known = callees.GetValueOrDefault((row.ServiceName.ToUpperInvariant(), row.DependencyTarget.ToUpperInvariant()));
                var callee = known is { Count: 1 } ? known[0] : known is null ? hosts.GetValueOrDefault(row.DependencyTarget) : null;
                if (callee != null)
                {
                    Edge(service, services[callee], row.DependencyType).Stats.Add(row);
                    continue;
                }

                // One address in front of several services is a gateway: keep it visible and connect it to what is behind it.
                foreach (var behind in known ?? [])
                {
                    Edge(TopologyDependencyId(row), services[behind], row.DependencyType).IsInferred = true;
                }
            }

            var id = TopologyDependencyId(row);
            if (!dependencies.TryGetValue(id, out var rows)) dependencies[id] = rows = [];
            rows.Add(row);

            // Messages flow from the producer through the destination to the consumer.
            var edge = row.Kind == TelemetrySpanKind.Consumer ? Edge(id, service, row.DependencyType) : Edge(service, id, row.DependencyType);
            edge.Stats.Add(row);
        }

        var entriesByService = data.Entries.GroupBy(r => r.ServiceName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        AddExternalClients(services, entriesByService, edges, Edge);

        var visible = dependencies.OrderByDescending(d => d.Value.Sum(r => r.Count)).Take(MaxDependencyNodes).ToList();
        var nodes = visible.Select(d => CreateDependencyNode(d.Key, d.Value, data)).ToList();
        foreach (var (name, id) in services)
        {
            nodes.Add(CreateServiceNode(name, id, entriesByService.GetValueOrDefault(name) ?? [], data, activeAlerts));
        }
        if (edges.Values.Any(e => e.Source == ClientsNodeId))
        {
            nodes.Add(CreateClientsNode(edges.Values.Where(e => e.Source == ClientsNodeId).ToList(), data));
        }
        if (string.IsNullOrEmpty(scope.Environment) && string.IsNullOrEmpty(scope.Instance))
        {
            nodes.AddRange(await GetIdleServicesAsync(scope, services, activeAlerts, cancellationToken).ConfigureAwait(false));
        }

        var ids = nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var visibleEdges = edges.Values.Where(e => ids.Contains(e.Source) && ids.Contains(e.Target)).ToList();
        if (!string.IsNullOrEmpty(scope.Service))
        {
            var selected = ServiceId(scope.Service);
            visibleEdges = visibleEdges.Where(e => e.Source == selected || e.Target == selected).ToList();
            var connected = visibleEdges.SelectMany(e => new[] { e.Source, e.Target }).Append(selected).ToHashSet(StringComparer.Ordinal);
            nodes = nodes.Where(n => connected.Contains(n.Id)).ToList();
        }

        return new TopologyGraph
        {
            FromUtc = data.FromUtc,
            ToUtc = data.ToUtc,
            Nodes = nodes,
            Edges = visibleEdges.Select(e => ToEdge(e, data.Seconds)).ToList(),
            HiddenNodeCount = Math.Max(0, dependencies.Count - visible.Count)
        };
    }

    private Task<IReadOnlyList<ServiceLink>> GetServiceLinksAsync(AnalyticsScope scope, AnalyticsData data, CancellationToken cancellationToken)
    {
        // Connections between services rarely change, so the newest part of a long range is sufficient to find them.
        var from = data.ToUtc - data.FromUtc > LinkRange ? data.ToUtc - LinkRange : data.FromUtc;
        var lifetime = TimeSpan.FromSeconds(15);
        return CachedAsync(string.Join('\u001f', "links", Slot(from, lifetime), Slot(data.ToUtc, lifetime)), lifetime, async ct =>
        {
            if (_store is IServiceLinkStore store) return await store.GetServiceLinksAsync(from, data.ToUtc, ct).ConfigureAwait(false);
            var spans = await _store.GetTracesInRangeAsync(from, data.ToUtc, limit: FallbackSpanLimit, cancellationToken: ct).ConfigureAwait(false);
            return ServiceLinkResolver.Resolve(spans);
        }, cancellationToken);
    }

    /// <summary>An address that several services answer to, such as a gateway, identifies none of them.</summary>
    private static Dictionary<string, string> MapHostsToServices(IEnumerable<SpanRollup> entries)
        => entries
            .Where(r => r.Kind == TelemetrySpanKind.Server && r.DependencySystem.Length == 0 && r.DependencyTarget.Length > 0)
            .GroupBy(r => r.DependencyTarget, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Host: g.Key, Services: g.Select(r => r.ServiceName).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList()))
            .Where(g => g.Services.Count == 1)
            .ToDictionary(g => g.Host, g => g.Services[0], StringComparer.OrdinalIgnoreCase);

    private static void AddExternalClients(
        Dictionary<string, string> services,
        Dictionary<string, List<SpanRollup>> entriesByService,
        Dictionary<(string, string), EdgeBuilder> edges,
        Func<string, string, string, EdgeBuilder> edge)
    {
        foreach (var (name, id) in services)
        {
            var requests = entriesByService.GetValueOrDefault(name)?.Where(r => r.Kind == TelemetrySpanKind.Server).ToList();
            if (requests is not { Count: > 0 }) continue;

            var inbound = edges.Values.Where(e => e.Target == id && e.Type is DependencyTypes.Http or DependencyTypes.Rpc).ToList();
            if (inbound.Any(e => e.IsInferred)) continue;

            // Calls of known services are drawn separately; the rest comes from browsers, apps, and systems that are not monitored.
            var external = requests.Sum(r => r.Count) - inbound.Sum(e => e.Stats.Count);
            if (external <= 0) continue;

            // Requests at the edges of the time range, or whose caller was stopped before it reported, also end up here.
            // Next to known callers such a remainder would draw a connection that does not exist.
            if (inbound.Count > 0 && external < requests.Sum(r => r.Count) * UnattributedShare) continue;
            var clients = edge(ClientsNodeId, id, DependencyTypes.Http);
            foreach (var row in requests) clients.Stats.Add(row);
            clients.CountOverride = external;
        }
    }

    private async Task<List<TopologyNode>> GetIdleServicesAsync(AnalyticsScope scope, Dictionary<string, string> active, IReadOnlyList<DiagnosticAlert> activeAlerts, CancellationToken cancellationToken)
    {
        // A service that stopped reporting is one of the most important things the map can show.
        var now = DateTime.UtcNow;
        if (scope.IsEmpty || scope.ToUtc is { } to && to < now.AddMinutes(-5)) return [];
        var recent = await QueryAsync(scope with { Service = string.Empty }, now - IdleRange, now, cancellationToken).ConfigureAwait(false);
        return recent.Rows
            .GroupBy(r => r.ServiceName, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Key.Length > 0 && !active.ContainsKey(g.Key))
            .Select(g => new TopologyNode
            {
                Id = ServiceId(g.Key),
                Type = ServiceType,
                Label = g.Key,
                Environments = Distinct(g.Select(r => r.Environment)),
                InstanceCount = g.Select(r => r.InstanceId).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                ActiveAlerts = CountAlerts(activeAlerts, g.Key)
            })
            .ToList();
    }

    private TopologyNode CreateServiceNode(string name, string id, List<SpanRollup> entries, AnalyticsData data, IReadOnlyList<DiagnosticAlert> activeAlerts)
    {
        var stats = RollupStats.From(entries);
        var all = data.Rows.Where(r => r.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        return new TopologyNode
        {
            Id = id,
            Type = ServiceType,
            Label = name,
            Status = HealthStatus.Evaluate(stats.Count, stats.Errors, stats.Percentile(95), _options.Filters.SlowRequestThresholdMs),
            Count = stats.Count,
            Rps = Math.Round(stats.Count / data.Seconds, 3),
            ErrorCount = stats.Errors,
            ErrorRatePercent = RollupStats.Round(stats.ErrorRatePercent),
            AvgLatencyMs = RollupStats.Round(stats.AverageMs),
            P95LatencyMs = RollupStats.Round(stats.Percentile(95)),
            InstanceCount = all.Select(r => r.InstanceId).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            Environments = Distinct(all.Select(r => r.Environment)),
            ActiveAlerts = CountAlerts(activeAlerts, name),
            Operations = ToOperations(entries, data.Seconds, _options.Filters.SlowRequestThresholdMs, limit: 6),
            Series = CreateSeries(entries, data.FromUtc, data.ToUtc, NodeSeriesPoints).Points
        };
    }

    private TopologyNode CreateDependencyNode(string id, List<SpanRollup> rows, AnalyticsData data)
    {
        var sample = rows[0];
        var threshold = GetSlowThreshold(sample.DependencyType);
        var stats = RollupStats.From(rows);
        var label = sample.DependencyType is DependencyTypes.Database or DependencyTypes.Messaging or DependencyTypes.Search && sample.DependencyName.Length > 0
            ? sample.DependencyName
            : sample.DependencyTarget;

        return new TopologyNode
        {
            Id = id,
            Type = sample.DependencyType,
            System = sample.DependencySystem,
            Label = label.Length > 0 ? label : sample.DependencySystem,
            Target = sample.DependencyTarget,
            Status = HealthStatus.Evaluate(stats.Count, stats.Errors, stats.Percentile(95), threshold),
            Count = stats.Count,
            Rps = Math.Round(stats.Count / data.Seconds, 3),
            ErrorCount = stats.Errors,
            ErrorRatePercent = RollupStats.Round(stats.ErrorRatePercent),
            AvgLatencyMs = RollupStats.Round(stats.AverageMs),
            P95LatencyMs = RollupStats.Round(stats.Percentile(95)),
            Environments = Distinct(rows.Select(r => r.Environment)),
            Operations = ToOperations(rows, data.Seconds, threshold, limit: 6),
            Series = CreateSeries(rows, data.FromUtc, data.ToUtc, NodeSeriesPoints).Points
        };
    }

    private static TopologyNode CreateClientsNode(List<EdgeBuilder> outgoing, AnalyticsData data)
    {
        var count = outgoing.Sum(e => e.CountOverride ?? 0);
        return new TopologyNode
        {
            Id = ClientsNodeId,
            Type = ClientsNodeId,
            Status = HealthStatus.Healthy,
            Count = count,
            Rps = Math.Round(count / data.Seconds, 3)
        };
    }

    private TopologyEdge ToEdge(EdgeBuilder edge, double seconds)
    {
        var stats = edge.Stats;
        var threshold = GetSlowThreshold(edge.Type);
        var count = edge.CountOverride ?? stats.Count;
        return new TopologyEdge
        {
            Id = edge.Source + ">" + edge.Target,
            Source = edge.Source,
            Target = edge.Target,
            Type = edge.Type,
            Status = edge.IsInferred ? HealthStatus.Healthy : HealthStatus.Evaluate(stats.Count, stats.Errors, stats.Percentile(95), threshold),
            Count = edge.IsInferred ? null : count,
            Rps = Math.Round(count / seconds, 3),
            ErrorCount = stats.Errors,
            ErrorRatePercent = RollupStats.Round(stats.ErrorRatePercent),
            AvgLatencyMs = RollupStats.Round(stats.AverageMs),
            P95LatencyMs = RollupStats.Round(stats.Percentile(95))
        };
    }

    private static int CountAlerts(IReadOnlyList<DiagnosticAlert> alerts, string service)
        => alerts.Count(a => string.Equals(a.ServiceName, service, StringComparison.OrdinalIgnoreCase));

    private static string ServiceId(string name) => "service:" + name.ToLowerInvariant();

    private static string TopologyDependencyId(SpanRollup row) => DependencyId(row);
}
