using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Tracing;

namespace RuntimeLens.OpenTelemetry;

/// <summary>
/// Options controlling optional OpenTelemetry bridging and OTLP export for RuntimeLens.
/// </summary>
public sealed class RuntimeLensOpenTelemetryOptions
{
    /// <summary>
    /// Enables OTLP exporting of OpenTelemetry traces and metrics to an external collector. Default: false (opt-in).
    /// </summary>
    public bool EnableOtlpExporter { get; set; } = false;

    /// <summary>
    /// Target OTLP collector endpoint URI (e.g. "http://localhost:4317").
    /// </summary>
    public string OtlpEndpoint { get; set; } = "http://localhost:4317";

    /// <summary>
    /// Bridges external OpenTelemetry Activity spans into RuntimeLens storage for unified dashboard inspection. Default: true.
    /// </summary>
    public bool BridgeExternalActivitiesToRuntimeLens { get; set; } = true;

    /// <summary>
    /// Skips OpenTelemetry HTTP/SQL/Redis activities already captured by RuntimeLens native collectors to prevent duplicates. Default: true.
    /// </summary>
    public bool AvoidDuplicateInstrumentation { get; set; } = true;

    /// <summary>
    /// Additional OpenTelemetry resource attributes attached to exported telemetry.
    /// </summary>
    public Dictionary<string, object> ResourceAttributes { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// OpenTelemetry <see cref="BaseProcessor{T}"/> that bridges external <see cref="Activity"/> spans into RuntimeLens
/// while preventing feedback loops and duplicate HTTP/SQL/Redis spans.
/// </summary>
public sealed class RuntimeLensActivityProcessor : BaseProcessor<Activity>
{
    private readonly IRuntimeLens _engine;
    private readonly RuntimeLensOpenTelemetryOptions _options;

    private static readonly HashSet<string> NativeDuplicateSources = new(StringComparer.OrdinalIgnoreCase)
    {
        RuntimeLensActivityContext.ActivitySourceName,
        "Microsoft.AspNetCore",
        "System.Net.Http",
        "Microsoft.Data.SqlClient",
        "System.Data.SqlClient",
        "Microsoft.EntityFrameworkCore",
        "StackExchange.Redis"
    };

    public RuntimeLensActivityProcessor(IRuntimeLens engine, RuntimeLensOpenTelemetryOptions? options = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _options = options ?? new RuntimeLensOpenTelemetryOptions();
    }

    public override void OnEnd(Activity data)
    {
        if (data is null || !_options.BridgeExternalActivitiesToRuntimeLens)
            return;

        // Always skip RuntimeLens's own ActivitySource to prevent infinite recursion
        if (string.Equals(data.Source.Name, RuntimeLensActivityContext.ActivitySourceName, StringComparison.OrdinalIgnoreCase))
            return;

        // Prevent duplicate spans when RuntimeLens native HTTP/SQL/Redis instrumentation is also enabled
        if (_options.AvoidDuplicateInstrumentation && NativeDuplicateSources.Contains(data.Source.Name))
            return;

        try
        {
            var snapshot = new TraceSnapshot
            {
                TraceId = data.TraceId.ToString(),
                SpanId = data.SpanId.ToString(),
                ParentSpanId = data.ParentSpanId != default ? data.ParentSpanId.ToString() : string.Empty,
                OperationName = string.IsNullOrWhiteSpace(data.DisplayName) ? data.OperationName : data.DisplayName,
                Category = string.IsNullOrWhiteSpace(data.Source.Name) ? "OpenTelemetry" : data.Source.Name,
                StartTimestampUtc = data.StartTimeUtc,
                DurationMs = Math.Max(0.0, data.Duration.TotalMilliseconds),
                ThreadId = Environment.CurrentManagedThreadId
            };

            snapshot.CallTree = new CallTreeNode
            {
                Id = snapshot.SpanId,
                OperationName = snapshot.OperationName,
                Component = snapshot.Category,
                StartTimestampUtc = snapshot.StartTimestampUtc,
                DurationMs = snapshot.DurationMs
            };

            foreach (var tag in data.TagObjects)
            {
                if (!string.IsNullOrEmpty(tag.Key) && tag.Value != null)
                {
                    var strVal = tag.Value.ToString() ?? string.Empty;
                    snapshot.Tags.Add(new DiagnosticTag(tag.Key, strVal));
                }
            }

            foreach (var bag in data.Baggage)
            {
                if (!string.IsNullOrEmpty(bag.Key) && bag.Value != null)
                {
                    snapshot.Baggage[bag.Key] = bag.Value;
                }
            }

            if (data.Status == ActivityStatusCode.Error)
            {
                snapshot.Exception = new DiagnosticExceptionInfo
                {
                    Type = "OpenTelemetryError",
                    Message = string.IsNullOrWhiteSpace(data.StatusDescription) ? "Activity ended with Error status." : data.StatusDescription!
                };
            }

            _engine.CaptureSnapshot(snapshot);
        }
        catch
        {
            // Never disrupt OpenTelemetry pipeline on bridge error
        }
    }
}

public static class RuntimeLensOpenTelemetryExtensions
{
    /// <summary>
    /// Attaches RuntimeLens ActivitySource and duplicate-safe ActivityProcessor to an OpenTelemetry <see cref="TracerProviderBuilder"/>.
    /// </summary>
    public static TracerProviderBuilder AddRuntimeLensInstrumentation(
        this TracerProviderBuilder builder,
        IRuntimeLens engine,
        RuntimeLensOpenTelemetryOptions? options = null)
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (engine is null) throw new ArgumentNullException(nameof(engine));

        builder.AddSource(RuntimeLensActivityContext.ActivitySourceName);
        builder.AddProcessor(new RuntimeLensActivityProcessor(engine, options));
        return builder;
    }

    /// <summary>
    /// Registers optional OpenTelemetry tracing and metrics integration with RuntimeLens resource attributes and optional OTLP export.
    /// </summary>
    public static IServiceCollection AddRuntimeLensOpenTelemetry(
        this IServiceCollection services,
        Action<RuntimeLensOpenTelemetryOptions>? configure = null)
    {
        if (services is null) throw new ArgumentNullException(nameof(services));

        var otelOptions = new RuntimeLensOpenTelemetryOptions();
        configure?.Invoke(otelOptions);

        services.AddOpenTelemetry()
            .ConfigureResource(resource =>
            {
                var attrs = new List<KeyValuePair<string, object>>
                {
                    new("telemetry.distro.name", "RuntimeLens"),
                    new("telemetry.distro.version", "2.0.0")
                };

                foreach (var kv in otelOptions.ResourceAttributes)
                {
                    attrs.Add(kv);
                }

                resource.AddAttributes(attrs);
            })
            .WithTracing(tracing =>
            {
                tracing.AddSource(RuntimeLensActivityContext.ActivitySourceName);
                tracing.AddProcessor(sp =>
                {
                    var lens = sp.GetRequiredService<IRuntimeLens>();
                    return new RuntimeLensActivityProcessor(lens, otelOptions);
                });

                if (otelOptions.EnableOtlpExporter && Uri.TryCreate(otelOptions.OtlpEndpoint, UriKind.Absolute, out var endpoint))
                {
                    tracing.AddOtlpExporter(o => o.Endpoint = endpoint);
                }
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(RuntimeLensActivityContext.ActivitySourceName);

                if (otelOptions.EnableOtlpExporter && Uri.TryCreate(otelOptions.OtlpEndpoint, UriKind.Absolute, out var endpoint))
                {
                    metrics.AddOtlpExporter(o => o.Endpoint = endpoint);
                }
            });

        return services;
    }
}
