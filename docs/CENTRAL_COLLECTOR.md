# Using RuntimeLens as a Central Log & Trace Collector

RuntimeLens is built first and foremost as an **in-process NuGet library** — you never need a separate collector to use it.

However, if you run multiple .NET services and want a single lightweight place to browse their logs, traces, metrics, runtime health, and alerts **without deploying Elasticsearch, Seq, Loki, or Grafana**, you can enable RuntimeLens's built-in ingestion endpoint (`MapRuntimeLensIngestion`) on an ASP.NET Core host backed by `RuntimeLens.Storage.SQLite`.

## When Is This a Good Fit?

| Scenario | Recommendation |
|---|---|
| Single ASP.NET Core app or worker | Use RuntimeLens **in-process** (no collector needed). |
| Small-to-medium internal fleet (2–20 services, on-prem / air-gapped / intranet) | **RuntimeLens Central Collector** with SQLite. Zero extra infrastructure. |
| Several collector instances, or telemetry in an existing database server | **RuntimeLens Central Collector** with `RuntimeLens.Storage.PostgreSql`, `.SqlServer`, or `.Oracle`. |
| Multi-terabyte cluster-wide log aggregation, full-text search, or SIEM compliance | Keep RuntimeLens in-process for local/dev diagnostics and use **`RuntimeLens.OpenTelemetry`** to export via OTLP to Seq, Elasticsearch, OpenSearch, Loki, or Grafana Tempo. |

---

## 0. Quick Start with Docker (2 Commands)

Launch a ready-to-run standalone RuntimeLens Central Collector container backed by persistent SQLite WAL storage — complete with embedded Dashboard, interactive Login + ALTCHA security check, Root Admin, service-scoped users, self-service Profile, Audit Log, multi-channel Alert Notifications, and `/runtimelens/ingest`:

```bash
cp .env.example .env          # Set RUNTIMELENS_ADMIN_PASSWORD and RUNTIMELENS_INGEST_API_KEY
docker compose up -d --build  # Starts persistent collector on http://localhost:5080
```

The collector does not start without these two values, or with well-known ones such as `changeme`. The log names the setting to correct. The image is built and runs with .NET 11; services that send telemetry can use any supported version.

- **Dashboard**: `http://localhost:5080/runtimelens`
- **Ingestion endpoint**: `POST http://localhost:5080/runtimelens/ingest` (`X-RuntimeLens-ApiKey: <your-key>`)
- **Health probe**: `GET http://localhost:5080/healthz`. The answer is `200` with `"status": "healthy"`, or `"degraded"` while telemetry cannot be stored, for example because the disk is full.
- **Persistent storage**: Docker volume `runtimelens_data` mounted to `/data` (keeps telemetry, users, service permissions, audit log, dashboards, notification channels, and the keys of the session cookies across restarts and updates).
- **Dashboard languages**: `RUNTIMELENS_LANGUAGES=tr,en` in `.env`. A single language hides the menu; all are offered by default.
- **Host source**: [samples/CentralCollector/Program.cs](../samples/CentralCollector/Program.cs), [Dockerfile](../Dockerfile), [docker-compose.yml](../docker-compose.yml).

> For production networks, place a TLS reverse proxy (Nginx, Traefik, or Caddy) in front of the container and set `RUNTIMELENS_TRUSTED_PROXIES` to its address or network, for example `172.16.0.0/12`. The headers `X-Forwarded-For` and `X-Forwarded-Proto` of any other sender are ignored. Otherwise all users would share the sign-in rate limit of the proxy, or anyone could avoid it with an invented address.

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
- Deserializes `TelemetryIngestBatch` using source-generated `System.Text.Json` (`400 Bad Request` on invalid JSON). Kinds, severities, and metric types may be numbers or names, such as `"kind": "Server"`.
- Stamps batch-level `ServiceName`, `Environment`, and `InstanceId` onto items that do not specify their own.
- Runs `SensitiveDataMasker` over ingested traces and logs before writing them asynchronously into storage.
- Returns `202 Accepted` once the batch is in the bounded pipeline. If the queue is full, the request waits up to 5 seconds for room and is then answered with `503` and `Retry-After`, so senders repeat it and nothing is lost.
- Accepts bodies compressed with `Content-Encoding: gzip`. `MaxPayloadBytes` also limits the decompressed size.

---

## 2. Connect the Services

One line in each service is enough. `SendToCollector` works with every package that records telemetry, from ASP.NET Core to worker services:

```csharp
builder.Services.AddRuntimeLens(options =>
{
    options.ServiceName = "OrdersApi";
    options.SendToCollector("https://observability.internal/runtimelens/ingest", builder.Configuration["RuntimeLens:IngestApiKey"]!);
});
```

Traces that pass through several services are joined automatically: the collector shows them as one trace and draws the connections between the services on the **Topology** map.

### What Happens When the Collector Is Slow or Unavailable

| Situation | Behavior |
|---|---|
| Collector stopped, restarting, or overloaded | The service keeps its telemetry in memory and repeats the delivery with increasing pauses of up to 15 seconds. Requests of the service are not affected. |
| Outage longer than the buffer | The oldest batches are dropped first. The buffer holds `Collector.MaxQueuedBatches` × `Pipeline.BatchSize` items (200 × 128 = 25,600 by default). |
| All services deliver their backlog at once | The collector answers with `503` and `Retry-After` when its queue is full instead of discarding telemetry. The services try again. |
| Delivery repeated after a lost response | Records are stored under their own id, so nothing is counted twice in the trace and log lists. |

### Other Senders

Anything that can send JSON can post a `TelemetryIngestBatch` (from `RuntimeLens.Abstractions`, `netstandard2.0` or later). Use this for applications that do not run RuntimeLens itself:

```csharp
using System.Net.Http.Json;
using RuntimeLens.Abstractions.Models;

var batch = new TelemetryIngestBatch
{
    ServiceName = "NightlyImport",
    Environment = "Production",
    InstanceId = Environment.MachineName,
    Logs = { new LogRecord { Severity = LogSeverity.Information, Category = "Import", Message = "Imported 1,240 rows" } }
};

using var request = new HttpRequestMessage(HttpMethod.Post, "https://observability.internal/runtimelens/ingest") { Content = JsonContent.Create(batch) };
request.Headers.Add("X-RuntimeLens-ApiKey", apiKey);
using var response = await httpClient.SendAsync(request);
response.EnsureSuccessStatusCode(); // 202 Accepted
```

`Traces`, `Metrics`, and `RuntimeSnapshots` can be part of the same batch. Bodies may be compressed with `Content-Encoding: gzip`.

---

## 3. Multi-Service Filtering & Per-Team Access Control

Once multiple services report to the collector host:

1. Open `/runtimelens` and sign in as the Root Admin.
2. Open **Topology** to see all services with their databases, caches, and queues, including traffic, latency, and error rate of each connection. Use the filter bar at the top to focus on a **Service**, **Environment**, or **Instance**.
3. Under **Users & Audit**, create accounts for individual teams (`Viewer` / `Operator` / `Admin`) and restrict each user either to **All Services** or to **Selected Services** (e.g., `OrdersApi`, `InventoryApi`) — enforced strictly server-side across every API and export.
4. Under **Alerts → Notification Channels**, add service-filtered Email, Webhook (Slack / MS Teams Workflows / Discord), or Telegram alert channels with manageable repeat cooldowns.
5. In **Log Explorer**, click any `TraceId` badge to inspect the correlated distributed trace waterfall and call tree.

---

## 4. Production Security & Sizing Checklist

- **Always use HTTPS** between client services and the collector host so API keys and telemetry payloads remain encrypted in transit.
- **Load secrets from environment variables or a secret store**, never hardcode `ApiKey`, `Password`, or `SessionSigningKey` in source control. A `SessionSigningKey` needs at least 32 random characters: whoever knows it can sign in as any user.
- **Name your reverse proxy** in `RUNTIMELENS_TRUSTED_PROXIES`, so that rate limits and the audit log see the addresses of the clients.
- **Monitor `/healthz`** and alert on `"degraded"`. It stays at `200`, because restarting the container would discard the telemetry that waits in memory.
- **Keep users signed in after updates**: the container stores its session keys next to the telemetry in `/data/keys`. With several collector instances, set the same `SessionSigningKey` for all of them.
- **Keep SQLite on local SSD storage**: Avoid placing `.db` / `-wal` shards on network shares (SMB/NFS), where SQLite WAL locking is unreliable.
- **Configure time & disk caps**: Use `options.Retention.KeepForDays(...).MaxDiskSizeGb(...)` (or `options.UseHighVolumePreset(365, 50)`); expired days are removed by deleting a file.
- **Check the capacity**: [Benchmarks](BENCHMARKS.md) shows how much telemetry one SQLite collector stores per second.
