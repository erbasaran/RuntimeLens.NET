using System.Text.Json;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Exporters;

/// <summary>
/// NativeAOT-compatible JSON exporter for diagnostic traces and logs.
/// </summary>
public sealed class JsonExportProvider : IExportProvider
{
    public string Name => "JSON";

    public async ValueTask ExportAsync(IEnumerable<TraceSnapshot> snapshots, Stream outputStream, CancellationToken cancellationToken = default)
    {
        if (outputStream is null) return;
        var list = snapshots is List<TraceSnapshot> l ? l : snapshots.ToList();
        await JsonSerializer.SerializeAsync(outputStream, list, RuntimeLensJsonContext.Default.ListTraceSnapshot, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask ExportLogsAsync(IEnumerable<LogRecord> logs, Stream outputStream, CancellationToken cancellationToken = default)
    {
        if (outputStream is null) return;
        var list = logs is List<LogRecord> l ? l : logs.ToList();
        await JsonSerializer.SerializeAsync(outputStream, list, RuntimeLensJsonContext.Default.ListLogRecord, cancellationToken).ConfigureAwait(false);
    }
}
