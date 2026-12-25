using System.Buffers;
using System.Globalization;
using System.Text;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Exporters;

/// <summary>
/// High-performance CSV exporter for diagnostic traces and structured logs using pooled byte buffers.
/// </summary>
public sealed class CsvExportProvider : IExportProvider
{
    private const int FlushCharThreshold = 32768;

    public string Name => "CSV";

    public async ValueTask ExportAsync(IEnumerable<TraceSnapshot> snapshots, Stream outputStream, CancellationToken cancellationToken = default)
    {
        if (outputStream is null) return;

        var sb = new StringBuilder(4096);
        sb.AppendLine("TraceId,SpanId,ParentSpanId,OperationName,Category,StartTimestampUtc,DurationMs,MemoryAllocatedBytes,Gen0,Gen1,Gen2,ThreadId,ExceptionType,ExceptionMessage,ServiceName,Environment,InstanceId,Kind,Endpoint,HttpStatusCode,DependencySystem,DependencyTarget");

        foreach (var s in snapshots)
        {
            var exType = s.Exception?.Type ?? string.Empty;
            var exMsg = s.Exception?.Message ?? string.Empty;
            sb.Append(Escape(s.TraceId)).Append(',')
              .Append(Escape(s.SpanId)).Append(',')
              .Append(Escape(s.ParentSpanId)).Append(',')
              .Append(Escape(s.OperationName)).Append(',')
              .Append(Escape(s.Category)).Append(',')
              .Append(s.StartTimestampUtc.ToString("O", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.DurationMs.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.MemoryAllocatedBytes).Append(',')
              .Append(s.Gen0Collections).Append(',')
              .Append(s.Gen1Collections).Append(',')
              .Append(s.Gen2Collections).Append(',')
              .Append(s.ThreadId).Append(',')
              .Append(Escape(exType)).Append(',')
              .Append(Escape(exMsg)).Append(',')
              .Append(Escape(s.ServiceName)).Append(',')
              .Append(Escape(s.Environment)).Append(',')
              .Append(Escape(s.InstanceId)).Append(',')
              .Append(s.Kind).Append(',')
              .Append(Escape(s.Endpoint)).Append(',')
              .Append(s.HttpStatusCode).Append(',')
              .Append(Escape(s.Dependency?.System ?? string.Empty)).Append(',')
              .AppendLine(Escape(s.Dependency?.Target ?? string.Empty));

            if (sb.Length >= FlushCharThreshold)
            {
                await WriteStringBuilderAsync(sb, outputStream, cancellationToken).ConfigureAwait(false);
                sb.Clear();
            }
        }

        if (sb.Length > 0)
        {
            await WriteStringBuilderAsync(sb, outputStream, cancellationToken).ConfigureAwait(false);
        }

        await outputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask ExportLogsAsync(IEnumerable<LogRecord> logs, Stream outputStream, CancellationToken cancellationToken = default)
    {
        if (outputStream is null) return;

        var sb = new StringBuilder(4096);
        sb.AppendLine("TimestampUtc,Severity,Category,ServiceName,Environment,InstanceId,TraceId,SpanId,Endpoint,Message,ExceptionType,ExceptionMessage");

        foreach (var log in logs)
        {
            sb.Append(log.TimestampUtc.ToString("O", CultureInfo.InvariantCulture)).Append(',')
              .Append(log.Severity).Append(',')
              .Append(Escape(log.Category)).Append(',')
              .Append(Escape(log.ServiceName)).Append(',')
              .Append(Escape(log.Environment)).Append(',')
              .Append(Escape(log.InstanceId)).Append(',')
              .Append(Escape(log.TraceId)).Append(',')
              .Append(Escape(log.SpanId)).Append(',')
              .Append(Escape(log.Endpoint)).Append(',')
              .Append(Escape(log.Message)).Append(',')
              .Append(Escape(log.Exception?.Type ?? string.Empty)).Append(',')
              .AppendLine(Escape(log.Exception?.Message ?? string.Empty));

            if (sb.Length >= FlushCharThreshold)
            {
                await WriteStringBuilderAsync(sb, outputStream, cancellationToken).ConfigureAwait(false);
                sb.Clear();
            }
        }

        if (sb.Length > 0)
        {
            await WriteStringBuilderAsync(sb, outputStream, cancellationToken).ConfigureAwait(false);
        }

        await outputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask WriteStringBuilderAsync(StringBuilder sb, Stream outputStream, CancellationToken cancellationToken)
    {
        var text = sb.ToString();
        var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        var buffer = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var written = Encoding.UTF8.GetBytes(text, 0, text.Length, buffer, 0);
#if NETCOREAPP2_1_OR_GREATER || NETSTANDARD2_1_OR_GREATER
            await outputStream.WriteAsync(buffer.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
#else
            await outputStream.WriteAsync(buffer, 0, written, cancellationToken).ConfigureAwait(false);
#endif
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string Escape(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;

        // Telemetry contains text from outside, which spreadsheet applications must not run as a formula.
        if (input[0] is '=' or '+' or '-' or '@' or '\t') input = "'" + input;
        if (input.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0)
        {
            return $"\"{input.Replace("\"", "\"\"")}\"";
        }
        return input;
    }
}
