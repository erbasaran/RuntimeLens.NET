using System.Text.Json;
using System.Text.Json.Serialization;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Exporters;

[JsonSerializable(typeof(List<TraceSnapshot>))]
[JsonSerializable(typeof(TraceSnapshot))]
internal partial class RuntimeLensJsonContext : JsonSerializerContext
{
}

/// <summary>
/// NativeAOT-compatible JSON exporter for diagnostic traces.
/// </summary>
public sealed class JsonExportProvider : IExportProvider
{
    public string Name => "JSON";

    public async ValueTask ExportAsync(IEnumerable<TraceSnapshot> snapshots, Stream outputStream, CancellationToken cancellationToken = default)
    {
        var list = snapshots is List<TraceSnapshot> l ? l : snapshots.ToList();
        await JsonSerializer.SerializeAsync(outputStream, list, RuntimeLensJsonContext.Default.ListTraceSnapshot, cancellationToken).ConfigureAwait(false);
    }
}
