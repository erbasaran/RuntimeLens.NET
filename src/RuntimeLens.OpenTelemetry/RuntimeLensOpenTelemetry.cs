using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using RuntimeLens.Abstractions;
using RuntimeLens.Collectors;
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
/// OpenTelemetry <see cref="BaseProcessor{T}"/> that brings activities of additional sources into RuntimeLens. Activities that
/// the built-in collectors already record are skipped, so both pipelines can run side by side.
/// </summary>
public sealed class RuntimeLensActivityProcessor : BaseProcessor<Activity>
{
    private readonly RuntimeLensEngine? _engine;
    private readonly ActivitySpanConverter? _converter;
    private readonly RuntimeLensOpenTelemetryOptions _options;

    public RuntimeLensActivityProcessor(IRuntimeLens engine, RuntimeLensOpenTelemetryOptions? options = null)
    {
        if (engine is null) throw new ArgumentNullException(nameof(engine));
        _engine = engine as RuntimeLensEngine;
        _converter = _engine != null ? new ActivitySpanConverter(_engine) : null;
        _options = options ?? new RuntimeLensOpenTelemetryOptions();
    }

    public override void OnStart(Activity data)
    {
        try
        {
            if (data != null && ShouldBridge(data) && _engine!.CanCaptureDependency()) ActivityMarkers.Claim(data, this, _engine);
        }
        catch
        {
            // Never disrupt the OpenTelemetry pipeline
        }
    }

    public override void OnEnd(Activity data)
    {
        try
        {
            if (data != null && ActivityMarkers.IsOwnedBy(data, this)) _converter!.Capture(data);
        }
        catch
        {
            // Never disrupt the OpenTelemetry pipeline
        }
    }

    private bool ShouldBridge(Activity activity)
    {
        if (_engine is null || !_options.BridgeExternalActivitiesToRuntimeLens) return false;

        var source = activity.Source.Name;
        if (source.Equals(RuntimeLensActivityContext.ActivitySourceName, StringComparison.OrdinalIgnoreCase)) return false;
        return !_options.AvoidDuplicateInstrumentation || !IsRecordedNatively(source);
    }

    // Redis is not listed: a connection supports one profiler, so either OpenTelemetry or RuntimeLens records its commands.
    private static bool IsRecordedNatively(string source)
        => source is "System.Net.Http" or "Microsoft.EntityFrameworkCore" or "Microsoft.Data.SqlClient" or "System.Data.SqlClient" ||
           source.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase) ||
           source.StartsWith("OpenTelemetry.Instrumentation.AspNetCore", StringComparison.Ordinal) ||
           source.StartsWith("OpenTelemetry.Instrumentation.Http", StringComparison.Ordinal) ||
           source.StartsWith("OpenTelemetry.Instrumentation.SqlClient", StringComparison.Ordinal) ||
           source.StartsWith("OpenTelemetry.Instrumentation.EntityFrameworkCore", StringComparison.Ordinal);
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
                    new("telemetry.distro.version", typeof(RuntimeLensEngine).Assembly.GetName().Version?.ToString(3) ?? string.Empty)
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
