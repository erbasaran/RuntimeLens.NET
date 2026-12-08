using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Abstractions;

/// <summary>
/// Primary runtime profiling, logging, metrics, and observability interface.
/// </summary>
public interface IRuntimeLens
{
    IMetricsRegistry Metrics { get; }

    ISpanScope StartScope(string operationName, string category = "Custom");
    void TrackException(Exception exception);
    void AddTag(string key, string value);
    void RecordMetric(string name, double value, string unit = "");
    void RecordLog(string message);
    void RecordLog(LogRecord logRecord);
    void CaptureSnapshot(TraceSnapshot snapshot);
    PipelineStats GetPipelineStats();
}
