using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Abstractions;

/// <summary>
/// Optional capability implemented by stores that maintain pre-aggregated span statistics. Dashboards use it to compute
/// throughput, error rates, percentiles, dependencies, and topology without scanning individual spans.
/// Stores that do not implement it are aggregated on the fly from a bounded number of recent spans.
/// </summary>
public interface ISpanRollupStore
{
    ValueTask<IReadOnlyList<SpanRollup>> QuerySpanRollupsAsync(SpanRollupQuery query, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional capability implemented by stores that can resolve which services call each other from recorded spans.
/// </summary>
public interface IServiceLinkStore
{
    ValueTask<IReadOnlyList<ServiceLink>> GetServiceLinksAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default);
}
