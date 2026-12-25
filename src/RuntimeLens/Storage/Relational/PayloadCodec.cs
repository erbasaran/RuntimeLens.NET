using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Storage.Relational;

/// <summary>
/// Serializes records to UTF-8 JSON and compresses them when it pays off.
/// </summary>
internal static class PayloadCodec
{
    private const int CompressionThreshold = 384;
    private const int MaxReusedBufferBytes = 256 * 1024;

    /// <summary>Payloads are encoded one after the other on the thread that writes them, so one buffer serves all.</summary>
    [ThreadStatic] private static MemoryStream? t_buffer;

    public static byte[] Encode<T>(T value, JsonTypeInfo<T> typeInfo, bool compress)
    {
        var raw = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        if (!compress || raw.Length < CompressionThreshold) return raw;

        var buffer = t_buffer ??= new MemoryStream(4096);
        buffer.SetLength(0);
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(raw, 0, raw.Length);
        }
        if (buffer.Capacity > MaxReusedBufferBytes) t_buffer = null;
        return buffer.Length < raw.Length ? buffer.ToArray() : raw;
    }

    /// <summary>Decodes a value written by <see cref="Encode"/> or a plain JSON string. Unreadable rows return <c>null</c>.</summary>
    public static T? Decode<T>(object? value, JsonTypeInfo<T> typeInfo) where T : class
    {
        try
        {
            if (value is string text) return text.Length == 0 ? null : JsonSerializer.Deserialize(text, typeInfo);
            if (value is not byte[] { Length: > 0 } bytes) return null;
            if (bytes.Length < 2 || bytes[0] != 0x1F || bytes[1] != 0x8B) return JsonSerializer.Deserialize(new ReadOnlySpan<byte>(bytes), typeInfo);

            using var input = new MemoryStream(bytes);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            return JsonSerializer.Deserialize(gzip, typeInfo);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Concatenates the parts of a span that are searchable but have no column of their own.</summary>
    public static string BuildSearchText(TraceSnapshot span, int maxLength)
    {
        var text = new StringBuilder(128);
        Append(text, span.SqlDetails?.CommandText, maxLength);
        Append(text, span.HttpDetails?.Url, maxLength);
        Append(text, span.RedisDetails?.Key, maxLength);
        if (span.Dependency is { } dependency)
        {
            Append(text, dependency.System, maxLength);
            Append(text, dependency.Target, maxLength);
            Append(text, dependency.Name, maxLength);
        }
        Append(text, span.Exception?.Type, maxLength);
        foreach (var tag in span.Tags)
        {
            if (text.Length >= maxLength) break;
            Append(text, tag.Key + "=" + tag.Value, maxLength);
        }
        return Truncate(text.ToString(), maxLength);
    }

    public static string BuildSearchText(LogRecord log, int maxLength)
    {
        if (log.Properties.Count == 0) return string.Empty;
        var text = new StringBuilder(128);
        foreach (var property in log.Properties)
        {
            if (text.Length >= maxLength) break;
            Append(text, property.Key + "=" + property.Value, maxLength);
        }
        return Truncate(text.ToString(), maxLength);
    }

    public static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value!.Length <= maxLength) return value;
        var end = char.IsHighSurrogate(value[maxLength - 1]) ? maxLength - 1 : maxLength;
        return value.Substring(0, end);
    }

    private static void Append(StringBuilder text, string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || text.Length >= maxLength) return;
        if (text.Length > 0) text.Append(' ');
        text.Append(value, 0, Math.Min(value!.Length, maxLength - text.Length + 1));
    }
}
