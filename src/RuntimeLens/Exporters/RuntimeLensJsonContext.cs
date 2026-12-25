using System.Text.Json;
using System.Text.Json.Serialization;
using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Exporters;

/// <summary>
/// AOT-safe JSON converter for the immutable <see cref="DiagnosticTag"/> readonly struct
/// so deserialization preserves Key and Value across SQLite and JSONL persistence without adding
/// System.Text.Json dependencies to RuntimeLens.Abstractions.
/// </summary>
public sealed class DiagnosticTagJsonConverter : JsonConverter<DiagnosticTag>
{
    public override DiagnosticTag Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Expected StartObject token for DiagnosticTag.");

        string key = string.Empty;
        string value = string.Empty;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                return new DiagnosticTag(key, value);

            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                var propName = reader.GetString();
                reader.Read();
                if (string.Equals(propName, "key", StringComparison.OrdinalIgnoreCase))
                {
                    key = reader.GetString() ?? string.Empty;
                }
                else if (string.Equals(propName, "value", StringComparison.OrdinalIgnoreCase))
                {
                    value = reader.GetString() ?? string.Empty;
                }
                else
                {
                    reader.Skip();
                }
            }
        }

        return new DiagnosticTag(key, value);
    }

    public override void Write(Utf8JsonWriter writer, DiagnosticTag value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("key", value.Key);
        writer.WriteString("value", value.Value);
        writer.WriteEndObject();
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false,
    MaxDepth = MaxDepth,
    Converters = new[] { typeof(DiagnosticTagJsonConverter), typeof(FiniteDoubleJsonConverter) })]
[JsonSerializable(typeof(TraceSnapshot))]
[JsonSerializable(typeof(List<TraceSnapshot>))]
[JsonSerializable(typeof(LogRecord))]
[JsonSerializable(typeof(List<LogRecord>))]
[JsonSerializable(typeof(MetricPoint))]
[JsonSerializable(typeof(List<MetricPoint>))]
[JsonSerializable(typeof(RuntimeMetricsSnapshot))]
[JsonSerializable(typeof(List<RuntimeMetricsSnapshot>))]
[JsonSerializable(typeof(DiagnosticAlert))]
[JsonSerializable(typeof(List<DiagnosticAlert>))]
[JsonSerializable(typeof(DashboardDefinition))]
[JsonSerializable(typeof(List<DashboardDefinition>))]
[JsonSerializable(typeof(DashboardUser))]
[JsonSerializable(typeof(List<DashboardUser>))]
[JsonSerializable(typeof(DashboardAuditEntry))]
[JsonSerializable(typeof(List<DashboardAuditEntry>))]
[JsonSerializable(typeof(AlertNotificationSettings))]
[JsonSerializable(typeof(AlertNotificationChannel))]
[JsonSerializable(typeof(List<AlertNotificationChannel>))]
[JsonSerializable(typeof(NotificationDeliveryRecord))]
[JsonSerializable(typeof(List<NotificationDeliveryRecord>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(TelemetryIngestBatch))]
[JsonSerializable(typeof(PipelineStats))]
[JsonSerializable(typeof(StorageStats))]
public sealed partial class RuntimeLensJsonContext : JsonSerializerContext
{
    /// <summary>Each level of a call tree takes two levels of JSON. <see cref="RuntimeLensScope"/> limits the tree to a quarter of this depth.</summary>
    internal const int MaxDepth = 256;
}
