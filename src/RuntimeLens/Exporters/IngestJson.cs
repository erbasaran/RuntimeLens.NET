using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Exporters;

/// <summary>
/// Reads batches of other processes. Senders that are not written in .NET often send <c>null</c> for values they do not have. Such
/// properties keep their default, so that one of them cannot spoil a batch with the telemetry of others. Kinds and severities are
/// accepted as numbers and by name.
/// </summary>
internal static class IngestJson
{
    public static JsonTypeInfo<TelemetryIngestBatch> Batch { get; } = CreateTypeInfo();

    /// <summary>Removes missing elements from the lists of a batch.</summary>
    public static void RemoveMissingItems(TelemetryIngestBatch batch)
    {
        batch.Traces.RemoveAll(static t => t is null);
        batch.Logs.RemoveAll(static l => l is null);
        batch.Metrics.RemoveAll(static m => m is null);
        batch.RuntimeSnapshots.RemoveAll(static r => r is null);

        foreach (var trace in batch.Traces)
        {
            trace.Logs.RemoveAll(static l => l is null);
            trace.Metrics.RemoveAll(static m => m is null);
            RemoveMissingChildren(trace.CallTree);
        }
    }

    // The depth is limited by the JSON reader.
    private static void RemoveMissingChildren(CallTreeNode node)
    {
        node.Children.RemoveAll(static c => c is null);
        foreach (var child in node.Children) RemoveMissingChildren(child);
    }

    private static JsonTypeInfo<TelemetryIngestBatch> CreateTypeInfo()
    {
        var options = new JsonSerializerOptions(RuntimeLensJsonContext.Default.Options)
        {
            TypeInfoResolver = RuntimeLensJsonContext.Default.WithAddedModifier(IgnoreNulls),
            Converters = { new JsonStringEnumConverter<TelemetrySpanKind>(), new JsonStringEnumConverter<LogSeverity>(), new JsonStringEnumConverter<MetricType>() }
        };
        return (JsonTypeInfo<TelemetryIngestBatch>)options.GetTypeInfo(typeof(TelemetryIngestBatch));
    }

    private static void IgnoreNulls(JsonTypeInfo type)
    {
        if (type.Kind != JsonTypeInfoKind.Object) return;
        foreach (var property in type.Properties)
        {
            if (property.Set is not { } set || property.IsSetNullable || property.PropertyType.IsValueType) continue;
            property.Set = (target, value) =>
            {
                if (value != null) set(target, value);
            };
        }
    }
}
