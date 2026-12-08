using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Exporters;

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
    public long MaxPayloadBytes { get; set; } = 2L * 1024 * 1024; // 2 MB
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

            TelemetryIngestBatch? batch;
            try
            {
                batch = await JsonSerializer.DeserializeAsync(
                    context.Request.Body,
                    RuntimeLensJsonContext.Default.TelemetryIngestBatch,
                    context.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            if (batch is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            await engine.IngestBatchAsync(batch, context.RequestAborted).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status202Accepted;
        });

        if (!string.IsNullOrWhiteSpace(opts.AuthorizationPolicy))
        {
            route.RequireAuthorization(opts.AuthorizationPolicy);
        }

        return route;
    }

    private static bool FixedTimeHashEquals(string left, string right)
    {
        var leftHash = SHA256.HashData(Encoding.UTF8.GetBytes(left ?? string.Empty));
        var rightHash = SHA256.HashData(Encoding.UTF8.GetBytes(right ?? string.Empty));
        return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
    }
}
