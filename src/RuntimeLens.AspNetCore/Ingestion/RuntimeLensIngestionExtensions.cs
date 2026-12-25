using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Exporters;
using RuntimeLens.Options;

namespace RuntimeLens.AspNetCore.Ingestion;

/// <summary>
/// Options for the optional multi-instance telemetry ingestion endpoint hosted inside the user's ASP.NET Core app.
/// </summary>
public sealed class RuntimeLensIngestionOptions
{
    public string RoutePath { get; set; } = "/runtimelens/ingest";
    public string ApiKeyHeaderName { get; set; } = "X-RuntimeLens-ApiKey";
    public string? ApiKey { get; set; }
    public string? AuthorizationPolicy { get; set; }

    /// <summary>
    /// Largest accepted request body. Compressed batches may expand to at most ten times this size.
    /// </summary>
    public long MaxPayloadBytes { get; set; } = 2L * 1024 * 1024; // 2 MB

    internal const int MaxExpansionFactor = 10;
}

/// <summary>
/// Extension methods for optionally hosting a multi-instance telemetry ingestion endpoint inside
/// a user's existing ASP.NET Core application (never mandatory for single-app usage).
/// </summary>
public static class RuntimeLensIngestionExtensions
{
    public static IEndpointConventionBuilder MapRuntimeLensIngestion(
        this IEndpointRouteBuilder endpoints,
        Action<RuntimeLensIngestionOptions>? configure = null)
    {
        if (endpoints is null) throw new ArgumentNullException(nameof(endpoints));

        var opts = new RuntimeLensIngestionOptions();
        configure?.Invoke(opts);

        var route = endpoints.MapPost(opts.RoutePath, async (HttpContext context) =>
        {
            if (context.Request.ContentLength.HasValue && context.Request.ContentLength.Value > opts.MaxPayloadBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }

            if (!string.IsNullOrEmpty(opts.ApiKey))
            {
                if (!context.Request.Headers.TryGetValue(opts.ApiKeyHeaderName, out var providedKey) ||
                    !FixedTimeHashEquals(providedKey.ToString(), opts.ApiKey!))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
            }

            var engine = context.RequestServices.GetService<IRuntimeLens>() as RuntimeLensEngine;
            if (engine is null)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
            {
                bodySize.MaxRequestBodySize = opts.MaxPayloadBytes;
            }

            TelemetryIngestBatch? batch;
            try
            {
                // Chunked requests carry no length, so the limit is also enforced while reading.
                Stream body = new LimitedReadStream(context.Request.Body, opts.MaxPayloadBytes);
                if (context.Request.Headers.ContentEncoding.ToString().Equals("gzip", StringComparison.OrdinalIgnoreCase))
                {
                    body = new LimitedReadStream(new GZipStream(body, CompressionMode.Decompress), opts.MaxPayloadBytes * RuntimeLensIngestionOptions.MaxExpansionFactor);
                }

                await using (body.ConfigureAwait(false))
                {
                    batch = await JsonSerializer.DeserializeAsync(body, IngestJson.Batch, context.RequestAborted).ConfigureAwait(false);
                }
            }
            catch (PayloadTooLargeException)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            catch (BadHttpRequestException ex)
            {
                context.Response.StatusCode = ex.StatusCode;
                return;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            if (batch is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            IngestJson.RemoveMissingItems(batch);

            // Senders deliver their backlog at once after an outage. Letting them wait keeps the oldest telemetry from being dropped.
            if (!await engine.TryIngestBatchAsync(batch, MaxQueueWait, context.RequestAborted).ConfigureAwait(false))
            {
                context.Response.Headers.RetryAfter = "1";
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            context.Response.StatusCode = StatusCodes.Status202Accepted;
        });

        if (!string.IsNullOrWhiteSpace(opts.AuthorizationPolicy))
        {
            route.RequireAuthorization(opts.AuthorizationPolicy);
        }

        var filters = endpoints.ServiceProvider.GetService<IOptions<RuntimeLensOptions>>()?.Value.Filters;
        filters?.AddIngestionPath(opts.RoutePath);

        // Groups add a prefix and further conventions may add authorization, which is only known when the endpoint is built.
        var isReported = false;
        route.Finally(builder =>
        {
            if (builder is RouteEndpointBuilder { RoutePattern.RawText: { } pattern }) filters?.AddIngestionPath(pattern);

            if (isReported || !string.IsNullOrEmpty(opts.ApiKey) || builder.Metadata.OfType<IAuthorizeData>().Any()) return;
            isReported = true;
            ReportOpenEndpoint(endpoints.ServiceProvider, opts.RoutePath);
        });

        return route;
    }

    private static void ReportOpenEndpoint(IServiceProvider services, string path)
    {
        if (services.GetService<IHostEnvironment>()?.IsDevelopment() != false) return;
#pragma warning disable CA1848, CA2254 // Written once at startup.
        services.GetService<ILoggerFactory>()?.CreateLogger("RuntimeLens.Ingestion").LogWarning(
            "The telemetry ingestion endpoint {Path} accepts data from everyone who can reach it. Set RuntimeLensIngestionOptions.ApiKey or AuthorizationPolicy.", path);
#pragma warning restore CA1848, CA2254
    }

    /// <summary>Shorter than the request timeout of the senders.</summary>
    private static readonly TimeSpan MaxQueueWait = TimeSpan.FromSeconds(5);

    private sealed class PayloadTooLargeException : IOException
    {
    }

    private sealed class LimitedReadStream : Stream
    {
        private readonly Stream _inner;
        private long _remaining;

        public LimitedReadStream(Stream inner, long limit)
        {
            _inner = inner;
            _remaining = limit;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            _remaining -= read;
            return _remaining < 0 ? throw new PayloadTooLargeException() : read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            _remaining -= read;
            return _remaining < 0 ? throw new PayloadTooLargeException() : read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private static bool FixedTimeHashEquals(string left, string right)
    {
        var leftHash = SHA256.HashData(Encoding.UTF8.GetBytes(left ?? string.Empty));
        var rightHash = SHA256.HashData(Encoding.UTF8.GetBytes(right ?? string.Empty));
        return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
    }
}
