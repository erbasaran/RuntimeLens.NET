using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Abstractions;

/// <summary>
/// Active profiling span scope supporting both synchronous and asynchronous disposal.
/// </summary>
public interface ISpanScope : IDisposable, IAsyncDisposable
{
    string TraceId { get; }
    string SpanId { get; }
    
    void AddTag(string key, string value);
    void RecordMetric(string name, double value, string unit = "");
    void TrackException(Exception exception);
}
