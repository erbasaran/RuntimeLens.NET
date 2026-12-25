# RuntimeLens.AspNetCore

**Zero-config ASP.NET Core instrumentation, `ILogger` correlation, `DiagnosticSource` tracking, and optional multi-service telemetry ingestion for [RuntimeLens](https://github.com/erbasaran/RuntimeLens.NET).**

Install this package in ASP.NET Core Minimal API, MVC, or Web API projects to record every HTTP request with its logs, outbound calls, database queries, and messages, and to track runtime metrics. The same package receives the telemetry of other services through `MapRuntimeLensIngestion`.

## Installation

```bash
dotnet add package RuntimeLens.AspNetCore
dotnet add package RuntimeLens.Dashboard      # optional: embedded zero-CDN dashboard UI
dotnet add package RuntimeLens.Storage.SQLite # optional: daily-partitioned WAL SQLite persistence
```

**Supported Target Frameworks:** `net8.0`, `net9.0`, `net10.0`, `net11.0`

## Quick Start

```csharp
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.Dashboard.Extensions;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRuntimeLens(options =>
{
    options.ServiceName = "OrdersApi";
    options.Environment = builder.Environment.EnvironmentName;
    options.Sampling.Rate = 1.0;
    options.Retention.KeepForDays(30).MaxDiskSizeGb(2);
    options.Filters.IgnorePath("/health");
});

builder.Services.AddRuntimeLensDashboard();

var app = builder.Build();

app.UseRuntimeLens();
app.UseRuntimeLensDashboard();

app.MapGet("/orders", (ILogger<Program> logger) =>
{
    logger.LogInformation("Listing active orders"); // Automatically correlated to the active TraceId
    return Results.Ok();
});

app.Run();
```

## What `AddRuntimeLens()` + `UseRuntimeLens()` Automatically Capture

- **HTTP Request Middleware (`RuntimeLensMiddleware`)**: Route templates, HTTP methods, status codes, durations, per-request memory/GC deltas, masked headers/query strings, and unhandled exceptions.
- **Structured Logging (`RuntimeLensLoggerProvider`)**: Captures `ILogger` logs across all services and correlates them automatically to the active W3C `TraceId` and `SpanId`.
- **Dependencies**: outbound `HttpClient` and gRPC calls, SQL Server, PostgreSQL, MySQL, Oracle, MongoDB, Elasticsearch, RabbitMQ, MassTransit, Azure Service Bus, and more. Entity Framework Core, Redis, and Kafka have an integration package. See [Automatic instrumentation](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CONFIGURATION.md#automatic-instrumentation).
- **Method Profiling (`[ProfileMethod]`)**: Built-in MVC action filter for targeted controller action profiling.
- **Background Runtime & Alert Engine (`RuntimeLensBackgroundService`)**: Periodically collects CPU, managed heap, working set, GC Gen0/1/2, and ThreadPool queue metrics, evaluates alert rules, dispatches notifications, and runs retention sweeps.

## Optional Multi-Service Central Ingestion (`MapRuntimeLensIngestion`)

Turn an ASP.NET Core application into a collector for the telemetry of other services. They send it with `options.SendToCollector(endpoint, apiKey)`:

```csharp
using RuntimeLens.AspNetCore.Ingestion;

app.MapRuntimeLensIngestion(ingest =>
{
    ingest.RoutePath = "/runtimelens/ingest";         // default
    ingest.ApiKeyHeaderName = "X-RuntimeLens-ApiKey"; // default
    ingest.ApiKey = builder.Configuration["RuntimeLens:IngestApiKey"];
    ingest.MaxPayloadBytes = 4L * 1024 * 1024;        // 4 MB per batch
    // Optional ASP.NET Core authorization policy:
    // ingest.AuthorizationPolicy = "TelemetryIngestors";
});
```

- Authenticates remote services via constant-time SHA-256 API key validation (`401 Unauthorized` on mismatch) and bypasses dashboard interactive login automatically.
- Enforces payload size caps (`413 Payload Too Large`), stamps batch `ServiceName` / `Environment` / `InstanceId`, masks sensitive values, queues asynchronously, and responds with `202 Accepted`.
- Answers `503` with `Retry-After` when the queue is full, so that senders wait instead of losing telemetry. Repeated deliveries are stored once.

## Documentation & Source

- [GitHub Repository](https://github.com/erbasaran/RuntimeLens.NET)
- [Configuration Reference](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CONFIGURATION.md)
- [Central Collector & Docker Guide](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CENTRAL_COLLECTOR.md)
