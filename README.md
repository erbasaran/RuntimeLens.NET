# RuntimeLens

[![NuGet Version](https://img.shields.io/nuget/v/RuntimeLens.svg)](https://www.nuget.org/packages/RuntimeLens)
[![License](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

Traces, logs, metrics, alerts, and a live topology map for .NET applications, delivered as NuGet packages. Add two lines to your application and open `/runtimelens`. There is no agent, no server, and no external service to run.

![RuntimeLens dashboard: requests, latency, error rate, and topology of a shop application](docs/assets/dashboard-overview.png)

## What You Get

- **Everything one request did.** HTTP requests, outbound calls, SQL, Redis, and messages in one trace, with the logs written along the way, as a waterfall, call tree, or flame graph.
- **A topology map without configuration.** Services, databases, caches, queues, and external APIs are found from the recorded calls. Colors show at a glance where errors or slow calls occur.
- **Safe to run in production.** Requests only put finished telemetry into a bounded queue. If storage cannot keep up, telemetry is dropped, never requests delayed. See [Performance](#performance).
- **Storage that fits your setup.** Memory, files, SQLite, PostgreSQL, SQL Server, or Oracle.
- **Sensitive data masked by default.** Passwords, tokens, cookies, SQL literals, connection strings, and card numbers never reach storage.
- **A complete dashboard.** Sign-in with roles and access per service, audit log, custom dashboards, public status links, alerts by email, webhook (Slack, Teams, Discord), and Telegram. Five languages, dark and light theme, no CDN: it works on isolated networks.

## Quick Start

```bash
dotnet add package RuntimeLens.AspNetCore
dotnet add package RuntimeLens.Dashboard
```

```csharp
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.Dashboard.Extensions;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRuntimeLens();
builder.Services.AddRuntimeLensDashboard();

var app = builder.Build();

app.UseRuntimeLens();
app.UseRuntimeLensDashboard();

app.MapGet("/orders", (ILogger<Program> logger) =>
{
    logger.LogInformation("Orders listed"); // appears inside the trace of the request
    return Results.Ok();
});

app.Run();
```

Start the application and open `/runtimelens`. In development the dashboard needs no sign-in, and telemetry is kept in memory.

**For production**, keep the telemetry on disk and protect the dashboard:

```bash
dotnet add package RuntimeLens.Storage.SQLite
```

```csharp
using RuntimeLens.Storage.SQLite;

builder.Services.AddRuntimeLens(options =>
{
    options.ServiceName = "OrdersApi";
    options.Retention.KeepForDays(30).MaxDiskSizeGb(2); // whichever is reached first
    options.Filters.IgnorePath("/health");
});

builder.Services.AddRuntimeLensSqliteStorage("data/runtimelens.db");

builder.Services.AddRuntimeLensDashboard(dashboard =>
{
    dashboard.Authentication.Enabled = true;
    dashboard.Authentication.Username = "admin";
    dashboard.Authentication.Password = builder.Configuration["RuntimeLens:Password"]!;
});
```

## Topology

![Topology map with services, databases, a cache, and a message queue](docs/assets/topology.png)

The map is built from recorded calls, so it always shows the real architecture. Every node and connection carries its request rate, latency, and error rate, and leads to the matching traces with one click. Combine several services in one map with a [central collector](#several-services-one-dashboard).

## Traces

![Trace of a failed checkout: the waterfall leads from the request through three services to the slow bank API](docs/assets/trace.png)

One view shows what a request did in every service it reached, what each step cost, and which logs were written along the way. The failed step is marked, so the cause of a slow or broken request is found without searching through log files.

## What Is Recorded

| Area | Recorded automatically | Needs one more line |
|---|---|---|
| HTTP | ASP.NET Core, `HttpClient`, gRPC client | |
| Databases | SQL Server, PostgreSQL, MySQL, MariaDB, Oracle | Entity Framework Core, SQLite, and other ADO.NET providers |
| NoSQL and search | MongoDB, Cosmos DB, Cassandra, Couchbase, Elasticsearch, OpenSearch | |
| Cache | | Redis |
| Messaging | RabbitMQ, MassTransit, NServiceBus, Wolverine, Rebus, KafkaFlow, Azure Service Bus, Event Hubs, NATS | Kafka (Confluent.Kafka), other brokers |
| Runtime | CPU, memory, garbage collection, thread pool | Custom counters, gauges, and histograms |

The libraries of the first column publish diagnostics themselves, some of them only in recent versions. Details and the additional lines are listed in the [configuration reference](docs/CONFIGURATION.md#automatic-instrumentation).

## Which Packages Do I Need?

Start with **`RuntimeLens.AspNetCore`** and **`RuntimeLens.Dashboard`**. The other packages are optional and answer two different questions.

**What should be monitored?** Only for libraries that publish no complete diagnostics themselves:

| Package | Records |
|---|---|
| [`RuntimeLens.Integrations.EntityFrameworkCore`](src/RuntimeLens.Integrations.EntityFrameworkCore/README.md) | Queries and transactions that **your application** runs through EF Core, for any database |
| [`RuntimeLens.Integrations.Redis`](src/RuntimeLens.Integrations.Redis/README.md) | Commands of StackExchange.Redis |
| [`RuntimeLens.Integrations.Kafka`](src/RuntimeLens.Integrations.Kafka/README.md) | Messages of Confluent.Kafka |

RabbitMQ, MongoDB, Elasticsearch, and the others in the table above have no package because they need none: their clients already publish what RuntimeLens records.

**Where should RuntimeLens store its own telemetry?** Choose at most one. Memory and JSON files are built in:

| Package | Choose it for |
|---|---|
| [`RuntimeLens.Storage.SQLite`](src/RuntimeLens.Storage.SQLite/README.md) | One instance or a central collector, without a database server |
| [`RuntimeLens.Storage.PostgreSql`](src/RuntimeLens.Storage.PostgreSql/README.md) | Several instances sharing one PostgreSQL database |
| [`RuntimeLens.Storage.SqlServer`](src/RuntimeLens.Storage.SqlServer/README.md) | Several instances sharing one SQL Server or Azure SQL database |
| [`RuntimeLens.Storage.Oracle`](src/RuntimeLens.Storage.Oracle/README.md) | Several instances sharing one Oracle database (preview) |

The two choices are independent. An application that uses EF Core with SQL Server can keep its telemetry in SQLite, and storing telemetry in PostgreSQL does not require PostgreSQL in the application. Each database has its own package so that you only install the driver you use.

| Other packages | Role |
|---|---|
| [`RuntimeLens`](src/RuntimeLens/README.md) | Core engine; enough for workers and console applications |
| [`RuntimeLens.Abstractions`](src/RuntimeLens.Abstractions/README.md) | Contracts for class libraries and plugins, without dependencies |
| [`RuntimeLens.OpenTelemetry`](src/RuntimeLens.OpenTelemetry/README.md) | Export through OTLP to Grafana Tempo, Jaeger, Seq, Elastic, and others |

All packages support .NET 8, 9, 10, and 11. The core, SQLite, Redis, Kafka, and OpenTelemetry packages also support .NET Standard 2.0.

## Performance

| Load | Latency without RuntimeLens (P50 / P95) | With RuntimeLens and SQLite (P50 / P95) | Dropped telemetry |
|---|---:|---:|---:|
| 1,000 requests/s | 0.33 / 0.42 ms | 0.26 / 0.43 ms | 0% |
| 5,000 requests/s | 0.08 / 0.10 ms | 0.10 / 0.15 ms | 0% |
| 10,000 requests/s | 0.08 / 0.10 ms | 0.09 / 0.15 ms | 0% in 4 s, 9% in 40 s |
| Full speed | 0.95 / 1.18 ms at 64,400 requests/s | 1.02 / 1.19 ms at 58,600 requests/s | 88% |

Measured on a laptop with four cores, where the load generator runs as well; one trace and one log entry per request, no failed requests. Recording costs about 19 µs of CPU time per request, and 10 µs with 10% sampling; writing to SQLite comes on top, in the background. [Benchmarks](docs/BENCHMARKS.md) contains P99, memory, sustained load, storage speed, and the commands to repeat everything.

## Several Services, One Dashboard

Any application with RuntimeLens can receive the telemetry of others. The senders need one line:

```csharp
options.SendToCollector("https://observability.internal/runtimelens/ingest", apiKey);
```

A ready-to-run collector is included as a Docker image definition:

```bash
cp .env.example .env          # set the admin password and the API key (required)
docker compose up -d --build  # http://localhost:5080/runtimelens
```

If the collector is unavailable, services keep working and send the waiting telemetry later. See the [central collector guide](docs/CENTRAL_COLLECTOR.md).

> **When to use something else:** RuntimeLens is made for single applications and fleets of up to a few dozen services. For log volumes of many terabytes or compliance archives, export through [`RuntimeLens.OpenTelemetry`](src/RuntimeLens.OpenTelemetry/README.md) to a platform built for that.

## Dashboard

- **Charts**: comparison with the previous period, zoom by dragging, large view, and CSV export. The layout uses the full width of large monitors.
- **Access**: with persistent storage and sign-in enabled, you manage users with the roles Viewer, Operator, and Admin, limit them to selected services, and follow every change in the audit log. A self-hosted proof-of-work check and rate limits protect the sign-in page.
- **Languages**: English, Turkish, German, French, and Arabic (right to left). Offer all, some, or one of them:

  ```csharp
  dashboard.Languages = ["tr", "en"]; // the first one is the default; a single language hides the menu
  ```

- **Alerts**: rules for latency, error rate, CPU, memory, garbage collection, thread pool, and slow SQL or Redis. Notifications by email, webhook, and Telegram, with a repeat interval against alert floods.
- **Custom dashboards**: 15 widget types, arranged by drag and drop, shared inside the team or as a public read-only link without sensitive data.

## Upgrading from 2.0

Applications need no code changes. After the update:

- Users sign in once more, because sessions now end when a password changes. `SessionSigningKey` has become optional.
- Outside the `Development` environment, the dashboard stays locked until `Authentication.Password` is set to a password of your own.
- **Security fix:** on servers with Turkish or Azerbaijani culture, some secrets written in capital letters, such as `API_KEY: …` or `APIKEY=…`, were stored unmasked. Update these servers first, and replace secrets that may appear in older telemetry.
- Existing SQLite files keep working. New daily files use a layout that stays fast as they grow: with 200,000 spans in one file, writing is about ten times faster.
- Outbound `HttpClient` calls have their own category. Existing data is converted, so the filter also shows older calls.
- The garbage collection alert fires from three full collections per interval instead of one.

## Documentation

- [Configuration reference](docs/CONFIGURATION.md): all options, storage providers, retention, access, masking, alerts
- [Central collector guide](docs/CENTRAL_COLLECTOR.md): Docker, own host, behavior during outages, sizing
- [Benchmarks](docs/BENCHMARKS.md): overhead per request, behavior under high traffic, storage throughput
- Samples: [minimal API](samples/MinimalApiSample), [ASP.NET Core](samples/AspNetCoreSample), [central collector](samples/CentralCollector)

## License

MIT, see [LICENSE](LICENSE).
