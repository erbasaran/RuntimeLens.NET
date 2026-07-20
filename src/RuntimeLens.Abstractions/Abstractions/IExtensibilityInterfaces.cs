using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Abstractions;

/// <summary>
/// Extensibility plugin interface for RuntimeLens lifecycle hook integration.
/// </summary>
public interface IPlugin
{
    string Name { get; }
    ValueTask InitializeAsync(IRuntimeLens runtimeLens, CancellationToken cancellationToken = default);
    ValueTask OnTraceCapturedAsync(TraceSnapshot snapshot, CancellationToken cancellationToken = default);
}

/// <summary>
/// Strategy interface for deciding whether a trace operation should be sampled.
/// </summary>
public interface ISamplingStrategy
{
    bool ShouldSample(string operationName);
}

/// <summary>
/// Runtime filter interface for filtering operations out of telemetry collection.
/// </summary>
public interface IRuntimeLensFilter
{
    bool ShouldIgnore(string operationName, string category);
}
