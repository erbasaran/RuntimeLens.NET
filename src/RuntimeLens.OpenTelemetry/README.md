# RuntimeLens.OpenTelemetry

**OpenTelemetry interoperability for [RuntimeLens](https://github.com/erbasaran/RuntimeLens.NET) — bridge external `ActivitySource` spans into the embedded RuntimeLens Dashboard and optionally export traces & metrics via OTLP.**

Use this package to forward RuntimeLens telemetry through OTLP to OpenTelemetry Collector, Grafana Tempo, Jaeger, Seq, or Elastic APM, or to show all sources of an existing OpenTelemetry setup in RuntimeLens. Single additional sources do not need it: `options.Instrumentation.TrackActivitySource("MyCompany.Billing")` is part of the core package.

## Installation

```bash
dotnet add package RuntimeLens.OpenTelemetry
```

**Supported Target Frameworks:** `netstandard2.0`, `net8.0`, `net9.0`, `net10.0`, `net11.0`

## Key Capabilities

- **Inbound `Activity` bridging**: Captures custom and third-party OpenTelemetry `ActivitySource` spans directly into RuntimeLens storage so they render in the Trace Waterfall and Call Tree.
- **Smart duplicate suppression**: Automatically skips ASP.NET Core, `HttpClient`, SqlClient, and EF Core activities already profiled natively by RuntimeLens (and prevents feedback loops on RuntimeLens's own `ActivitySource`).
- **Opt-in OTLP export**: Forward traces and metrics to any OTLP/gRPC endpoint while keeping the embedded zero-CDN RuntimeLens Dashboard active locally.

## Quick Start

```csharp
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.OpenTelemetry;

builder.Services.AddRuntimeLens(options =>
{
    options.ServiceName = "CheckoutApi";
});

builder.Services.AddRuntimeLensOpenTelemetry(otel =>
{
    otel.BridgeExternalActivitiesToRuntimeLens = true;
    otel.AvoidDuplicateInstrumentation = true;

    // Optional: export traces & metrics via OTLP to an external collector
    otel.EnableOtlpExporter = true;
    otel.OtlpEndpoint = "http://localhost:4317";
    otel.ResourceAttributes["deployment.region"] = "eu-central-1";
});
```

Or attach directly to an existing `TracerProviderBuilder`:

```csharp
tracerProviderBuilder.AddRuntimeLensInstrumentation(runtimeLensEngine);
```

## Options (`RuntimeLensOpenTelemetryOptions`)

| Option | Default | Description |
|---|---|---|
| `EnableOtlpExporter` | `false` | Enables opt-in OTLP export for traces and metrics |
| `OtlpEndpoint` | `"http://localhost:4317"` | Target OTLP collector URI |
| `BridgeExternalActivitiesToRuntimeLens` | `true` | Persists external OpenTelemetry `Activity` spans into RuntimeLens |
| `AvoidDuplicateInstrumentation` | `true` | Skips HTTP, SqlClient, and EF Core sources already captured natively |
| `ResourceAttributes` | Empty | Extra OpenTelemetry resource attributes attached to exported telemetry |

## Documentation & Source

- [GitHub Repository](https://github.com/erbasaran/RuntimeLens.NET)
- [Configuration Reference](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CONFIGURATION.md)
- [Central Collector & Docker Guide](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CENTRAL_COLLECTOR.md)
