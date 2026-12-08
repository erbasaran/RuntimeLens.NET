# Using RuntimeLens as a Central Log & Trace Collector

RuntimeLens is built first and foremost as an **in-process NuGet library** — you never need a separate collector to use it.

However, if you run multiple .NET services and want a single lightweight place to browse their logs, traces, metrics, runtime health, and alerts **without deploying Elasticsearch, Seq, Loki, or Grafana**, you can enable RuntimeLens's built-in ingestion endpoint (`MapRuntimeLensIngestion`) on an ASP.NET Core host backed by `RuntimeLens.Storage.SQLite`.

## When Is This a Good Fit?

| Scenario | Recommendation |
|---|---|
| Single ASP.NET Core app or worker | Use RuntimeLens **in-process** (no collector needed). |
| Small-to-medium internal fleet (2–20 services, on-prem / air-gapped / intranet) | **RuntimeLens Central Collector** (`MapRuntimeLensIngestion` + daily-partitioned SQLite WAL + retention/disk budget). Zero extra infrastructure. |
| Multi-terabyte cluster-wide log aggregation, full-text search, or SIEM compliance | Keep RuntimeLens in-process for local/dev diagnostics and use **`RuntimeLens.OpenTelemetry`** to export via OTLP to Seq, Elasticsearch, OpenSearch, Loki, or Grafana Tempo. |

---

## 0. Quick Start with Docker (2 Commands)

Launch a ready-to-run standalone RuntimeLens Central Collector container backed by persistent SQLite WAL storage — complete with embedded Dashboard, interactive Login + ALTCHA security check, Root Admin, service-scoped users, self-service Profile, Audit Log, multi-channel Alert Notifications, and `/runtimelens/ingest`:

```bash
cp .env.example .env          # Set your admin password, session key, and ingest API key
docker compose up -d --build  # Starts persistent collector on http://localhost:5080
```

- **Dashboard**: `http://localhost:5080/runtimelens`
- **Ingestion endpoint**: `POST http://localhost:5080/runtimelens/ingest` (`X-RuntimeLens-ApiKey: <your-key>`)
- **Health probe**: `GET http://localhost:5080/healthz`
- **Persistent storage**: Docker volume `runtimelens_data` mounted to `/data` (persists daily SQLite shards, hourly rollups, users, service permissions, audit log, dashboards, and notification channels across restarts).
- **Host source**: [samples/CentralCollector/Program.cs](../samples/CentralCollector/Program.cs), [Dockerfile](../Dockerfile), [docker-compose.yml](../docker-compose.yml).

> For production networks, place a TLS reverse proxy (Nginx, Traefik, or Caddy) in front of the container; `ForwardedHeaders` (`X-Forwarded-For`, `X-Forwarded-Proto`) is already enabled.

---

## 1. Set Up the Collector Host Manually (Without Docker)

Create a small ASP.NET Core host (or reuse an existing internal ops app) and install:

```bash
dotnet add package RuntimeLens.AspNetCore
dotnet add package RuntimeLens.Dashboard
dotnet add package RuntimeLens.Storage.SQLite
```

Configure `Program.cs`:

```csharp
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.AspNetCore.Ingestion;
using RuntimeLens.Dashboard.Extensions;
using RuntimeLens.Storage.SQLite;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRuntimeLens(options =>
{
    options.ServiceName = "ObservabilityHub";
    options.Environment = builder.Environment.EnvironmentName;

    // Single source of truth: retain up to 30 days or 5 GB on disk (whichever comes first)
    options.Retention.KeepForDays(30).MaxDiskSizeGb(5);

    // Increase queue capacity for multi-service burst traffic
    options.Pipeline.QueueCapacity = 25_000;
    options.Pipeline.BatchSize = 256;
});

builder.Services.AddRuntimeLensSqliteStorage(sqlite =>
{
    sqlite.FilePath = "data/central-runtimelens.db";
    sqlite.EnableWalMode = true;
    sqlite.EnableTimePartitioning = true;
    sqlite.EnablePayloadCompression = true;
    sqlite.CacheSizeKb = 16384;                // 16 MB SQLite page cache
    sqlite.MmapSizeBytes = 128L * 1024 * 1024; // 128 MB memory-mapped reads
});

builder.Services.AddRuntimeLensDashboard(dashboard =>
{
    dashboard.RoutePrefix = "/runtimelens";
    dashboard.DefaultTimeRange = "15m";
    dashboard.Access.AllowAnonymousInProduction = false;

    // Persistent SQLite + Auth enables Login + ALTCHA + Root Admin + Per-Service Users + Audit Log + Profile
    dashboard.Authentication.Enabled = true;
    dashboard.Authentication.Username = builder.Configuration["RuntimeLens:DashboardUser"] ?? "admin";
    dashboard.Authentication.Password = builder.Configuration["RuntimeLens:DashboardPassword"]
        ?? throw new InvalidOperationException("RuntimeLens:DashboardPassword must be configured.");
    dashboard.Authentication.SessionSigningKey = builder.Configuration["RuntimeLens:SessionSigningKey"];
});

var app = builder.Build();

app.UseHttpsRedirection();
app.UseRuntimeLensDashboard();

// Expose the batch ingestion endpoint for remote services
app.MapRuntimeLensIngestion(ingest =>
{
    ingest.RoutePath = "/runtimelens/ingest";
    ingest.ApiKeyHeaderName = "X-RuntimeLens-ApiKey";
    ingest.ApiKey = builder.Configuration["RuntimeLens:IngestApiKey"]
        ?? throw new InvalidOperationException("RuntimeLens:IngestApiKey must be configured.");
    ingest.MaxPayloadBytes = 4L * 1024 * 1024; // 4 MB per batch
    // Optionally attach an ASP.NET Core Authorization Policy instead of or alongside the API key:
    // ingest.AuthorizationPolicy = "TelemetryIngestors";
});

app.Run();
```

### What `MapRuntimeLensIngestion` Does Automatically

- Validates `Content-Length <= MaxPayloadBytes` (`413 Payload Too Large` if exceeded).
- Verifies the API key header using SHA-256 constant-time comparison (`401 Unauthorized` on mismatch).
- Passes cleanly through dashboard authentication middleware so client services authenticate solely with `X-RuntimeLens-ApiKey` (or `ingest.AuthorizationPolicy`).
- Deserializes `TelemetryIngestBatch` using source-generated `System.Text.Json` (`400 Bad Request` on invalid JSON).
- Stamps batch-level `ServiceName`, `Environment`, and `InstanceId` onto items that do not specify their own.
- Runs `SensitiveDataMasker` over ingested traces and logs before writing them asynchronously into storage.
- Returns `202 Accepted` immediately once enqueued into the bounded pipeline.

---

## 2. Forward Logs & Telemetry from Client Services

Client applications only need `RuntimeLens.Abstractions` (`netstandard2.0`, `net8.0`, `net9.0`, `net10.0`) to construct a `TelemetryIngestBatch` and POST it over HTTPS using `HttpClient`.

> RuntimeLens does not impose a mandatory background shipping agent. Forward batches from an `ILoggerProvider`, a background worker, or an `IPlugin` implementation so you retain full control over batching, retries, and backpressure.

### Example: Forwarding Structured Logs in Batches

```csharp
using System.Net.Http.Json;
using RuntimeLens.Abstractions.Models;

public sealed class RuntimeLensBatchForwarder(HttpClient httpClient, string apiKey)
{
    public async Task SendLogsAsync(
        string serviceName,
        string environment,
        IEnumerable<LogRecord> logs,
        CancellationToken cancellationToken = default)
    {
        var batch = new TelemetryIngestBatch
        {
            ServiceName = serviceName,
            Environment = environment,
            InstanceId = Environment.MachineName,
            Logs = logs.ToList()
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "/runtimelens/ingest")
        {
            Content = JsonContent.Create(batch)
        };
        request.Headers.Add("X-RuntimeLens-ApiKey", apiKey);

        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode(); // 202 Accepted
    }
}
```

You can populate `batch.Traces`, `batch.Logs`, `batch.Metrics`, and `batch.RuntimeSnapshots` in the same request.

---

## 3. Multi-Service Filtering & Per-Team Access Control

Once multiple services report to the collector host:

1. Open `/runtimelens` and sign in as the Root Admin.
2. Use the top **Global Filter Bar** to filter by **Service**, **Environment**, or **Instance**, or view all services together.
3. Under **Users & Audit**, create accounts for individual teams (`Viewer` / `Operator` / `Admin`) and restrict each user either to **All Services** or to **Selected Services** (e.g., `OrdersApi`, `InventoryApi`) — enforced strictly server-side across every API and export.
4. Under **Alerts → Notification Channels**, add service-filtered Email, Webhook (Slack / MS Teams Workflows / Discord), or Telegram alert channels with manageable repeat cooldowns.
5. In **Log Explorer**, click any `TraceId` badge to inspect the correlated distributed trace waterfall and call tree.

---

## 4. Production Security & Sizing Checklist

- **Always use HTTPS** between client services and the collector host so API keys and telemetry payloads remain encrypted in transit.
- **Load secrets from environment variables or a secret store**, never hardcode `ApiKey`, `Password`, or `SessionSigningKey` in source control.
- **Keep SQLite on local SSD storage**: Avoid placing `.db` / `-wal` shards on network shares (SMB/NFS), where SQLite WAL locking is unreliable.
- **Configure time & disk caps**: Use `options.Retention.KeepForDays(...).MaxDiskSizeGb(...)` (or `options.UseHighVolumePreset(365, 50)`); daily shards drop in O(1) time once expired or above budget with zero `VACUUM` stalls.
