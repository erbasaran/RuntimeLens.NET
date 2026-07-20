using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Abstractions;

/// <summary>
/// Primary runtime profiling and observability interface.
/// </summary>
public interface IRuntimeLens
{
    ISpanScope StartScope(string operationName, string category = "Custom");
    void TrackException(Exception exception);
    void AddTag(string key, string value);
    void RecordMetric(string name, double value, string unit = "");
    void RecordLog(string message);
    void CaptureSnapshot(TraceSnapshot snapshot);
}
