using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using System.Globalization;
using System.Text;

namespace RuntimeLens.Exporters;

/// <summary>
/// High-performance CSV exporter for diagnostic traces with async stream writing.
/// </summary>
public sealed class CsvExportProvider : IExportProvider
{
    public string Name => "CSV";

    public async ValueTask ExportAsync(IEnumerable<TraceSnapshot> snapshots, Stream outputStream, CancellationToken cancellationToken = default)
    {
        if (outputStream is null) return;

        var sb = new StringBuilder();
        sb.AppendLine("TraceId,SpanId,ParentSpanId,OperationName,Category,StartTimestampUtc,DurationMs,MemoryAllocatedBytes,Gen0,Gen1,Gen2,ThreadId,ExceptionType,ExceptionMessage");

        foreach (var s in snapshots)
        {
            var exType = s.Exception?.Type ?? string.Empty;
            var exMsg = s.Exception?.Message ?? string.Empty;
            var line = $"{Escape(s.TraceId)},{Escape(s.SpanId)},{Escape(s.ParentSpanId)},{Escape(s.OperationName)},{Escape(s.Category)},{s.StartTimestampUtc:O},{s.DurationMs.ToString("F2", CultureInfo.InvariantCulture)},{s.MemoryAllocatedBytes},{s.Gen0Collections},{s.Gen1Collections},{s.Gen2Collections},{s.ThreadId},{Escape(exType)},{Escape(exMsg)}";
            sb.AppendLine(line);

            if (sb.Length > 65536)
            {
                var bytes = Encoding.UTF8.GetBytes(sb.ToString());
#if NETCOREAPP2_1_OR_GREATER || NETSTANDARD2_1_OR_GREATER
                await outputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
#else
                await outputStream.WriteAsync(bytes, 0, bytes.Length, cancellationToken).ConfigureAwait(false);
#endif
                sb.Clear();
            }
        }

        if (sb.Length > 0)
        {
            var bytes = Encoding.UTF8.GetBytes(sb.ToString());
#if NETCOREAPP2_1_OR_GREATER || NETSTANDARD2_1_OR_GREATER
            await outputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
#else
            await outputStream.WriteAsync(bytes, 0, bytes.Length, cancellationToken).ConfigureAwait(false);
#endif
        }

        await outputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string Escape(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        if (input.Contains(',') || input.Contains('"') || input.Contains('\n') || input.Contains('\r'))
        {
            return $"\"{input.Replace("\"", "\"\"")}\"";
        }
        return input;
    }
}
