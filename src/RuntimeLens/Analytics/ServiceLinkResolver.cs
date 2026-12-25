using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Analytics;

/// <summary>
/// Matches outbound spans with the inbound spans they caused in other services.
/// </summary>
internal static class ServiceLinkResolver
{
    public static IReadOnlyList<ServiceLink> Resolve(IEnumerable<TraceSnapshot> spans)
    {
        var callers = new Dictionary<string, TraceSnapshot>(StringComparer.Ordinal);
        var callees = new List<TraceSnapshot>();

        foreach (var span in spans)
        {
            if (span.Kind is TelemetrySpanKind.Client or TelemetrySpanKind.Producer) callers[span.SpanId] = span;
            else if (span.IsEntrySpan() && span.ParentSpanId.Length > 0) callees.Add(span);
        }

        var links = new Dictionary<(string, string, string), ServiceLink>();
        foreach (var callee in callees)
        {
            if (!callers.TryGetValue(callee.ParentSpanId, out var caller) ||
                caller.ServiceName.Equals(callee.ServiceName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var target = caller.Dependency?.Target ?? string.Empty;
            var key = (caller.ServiceName, callee.ServiceName, target);
            if (!links.ContainsKey(key))
            {
                links[key] = new ServiceLink { CallerService = caller.ServiceName, CalleeService = callee.ServiceName, Target = target, CallerKind = caller.Kind };
            }
        }

        return links.Values.ToList();
    }
}
