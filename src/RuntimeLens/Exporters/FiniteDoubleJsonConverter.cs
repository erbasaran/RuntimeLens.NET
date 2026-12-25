using System.Text.Json;
using System.Text.Json.Serialization;

namespace RuntimeLens.Exporters;

/// <summary>
/// Writes NaN and infinity as 0. JSON has no representation for them, and the default behavior is an exception that would discard
/// the complete batch because of one value.
/// </summary>
internal sealed class FiniteDoubleJsonConverter : JsonConverter<double>
{
    public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetDouble();

    public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
        => writer.WriteNumberValue(double.IsNaN(value) || double.IsInfinity(value) ? 0 : value);
}
