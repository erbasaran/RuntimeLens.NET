using RuntimeLens.Abstractions;

namespace RuntimeLens.Storage;

/// <summary>
/// Implemented by stores that can list the metrics of certain services, so that restricted accounts do not see the metrics of others.
/// </summary>
internal interface IMetricNameStore
{
    ValueTask<IReadOnlyList<string>> GetMetricNamesAsync(IReadOnlyCollection<string> serviceNames, CancellationToken cancellationToken = default);
}

internal static class MetricNameStoreExtensions
{
    /// <summary>Lists the metrics of the given services, or all of them when <paramref name="serviceNames"/> is <c>null</c>.</summary>
    /// <remarks>Stores that cannot filter report nothing to a restricted account instead of too much.</remarks>
    public static ValueTask<IReadOnlyList<string>> GetMetricNamesAsync(this IRuntimeLensStore store, IReadOnlyCollection<string>? serviceNames, CancellationToken cancellationToken)
    {
        if (serviceNames is null) return store.GetMetricNamesAsync(cancellationToken);
        return serviceNames.Count > 0 && store is IMetricNameStore filtered
            ? filtered.GetMetricNamesAsync(serviceNames, cancellationToken)
            : new ValueTask<IReadOnlyList<string>>(Array.Empty<string>());
    }
}
