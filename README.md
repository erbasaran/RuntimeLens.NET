# RuntimeLens

[![NuGet Version](https://img.shields.io/nuget/v/RuntimeLens.svg)](https://www.nuget.org/packages/RuntimeLens)
[![License](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

In-process APM, distributed tracing, structured logging, runtime metrics, multi-channel alerting, and a zero-CDN embedded observability dashboard for .NET applications — delivered as modular NuGet packages with zero external infrastructure required.

![RuntimeLens Dashboard Overview](docs/assets/dashboard-overview.png)

## Why RuntimeLens?

- **NuGet-first, in-process**: Install into any ASP.NET Core or .NET app and open `/runtimelens` — no Elasticsearch, Grafana, Seq, or Node.js required.
- **Zero-CDN embedded dashboard**: React + Apache ECharts SPA compiled and embedded inside `RuntimeLens.Dashboard` — works seamlessly on air-gapped and internal networks.
- **Full-stack telemetry**: Inbound HTTP requests, outbound `HttpClient`, Entity Framework Core SQL & transactions, StackExchange.Redis, structured `ILogger` logs correlated by `TraceId`, custom counters/gauges/histograms, and live CPU / Memory / GC / ThreadPool diagnostics.
- **Bounded & low-overhead**: Async bounded `Channel<T>` batch pipeline (`0.56 ns / 0 B` when disabled, `3.94 ns / 0 B` when sampled out), automatic sensitive-data masking, and fluent single-source-of-truth retention (`KeepForDays(365).MaxDiskSizeGb(50)`).
- **High-volume embedded SQLite**: Daily time-partitioned WAL-mode SQLite shards (`<name>.yyyy-MM-dd.db`), transparent GZip payload compression (~70–80% disk savings), pre-aggregated hourly rollups for sub-10ms 30d/365d views, and O(1) instant shard drops on retention/disk ceiling enforcement.
- **Interactive Dashboard & Custom Layouts**: Dark/light themes, 5 built-in languages (`EN`, `TR`, `DE`, `FR`, `AR` with RTL), Kibana-style time range picker (default `15m`, presets, relative, custom range), flexible auto-refresh (`Auto: Off` default + presets + custom minutes/hours), Trace Waterfall / Call Tree / Flame Graph, side-by-side Trace Compare, live drag-and-drop Custom Dashboards (15 widget types), and hardened **Public Read-Only Share Links**.
- **Built-in Users, Per-Service Access Control & Audit Trail**: On persistent storage (SQLite / JSONL) with authentication enabled, unlocks an interactive Login page protected by self-hosted unbranded **ALTCHA SHA-256 Proof-of-Work** + per-IP rate limiting, signed `HttpOnly` `SameSite=Strict` sessions, an irrevocable **Root Admin**, role-based users (`Viewer`, `Operator`, `Admin`), **service-scoped authorization** (*All Services* or *Selected Services* enforced server-side), **self-service Account Profile** (display name & password change), per-user `localStorage` workspace preferences, and a searchable **Audit Log**.
- **Multi-Channel Alert Notifications with Repeat Cooldown**: Configure multiple independent **Email (SMTP Explicit STARTTLS with responsive HTML template & preview)**, **Webhook / API** (custom headers/auth + 1-click official presets for **Standard JSON**, **Slack**, **Microsoft Teams Workflows Adaptive Card v1.5**, **Discord**), and **Telegram Bot** (`HTML` + `link_preview_options`, 4096-char safe truncation) channels with manageable global & per-channel **repeat cooldown** (anti-spam) and service filters.
- **Optional Central Collector & OpenTelemetry**: Run any ASP.NET Core host (or the optional 2-command Docker container) as a lightweight multi-service collector via `MapRuntimeLensIngestion`, or export via OTLP with `RuntimeLens.OpenTelemetry`.

## NuGet Packages

| Package | Target Frameworks | Role |
|---|---|---|
| [`RuntimeLens.Abstractions`](src/RuntimeLens.Abstractions/README.md) | `netstandard2.0`, `net8.0`, `net9.0`, `net10.0` | Contracts, telemetry models, user/notification models, ingestion batch DTOs |
| [`RuntimeLens`](src/RuntimeLens/README.md) | `netstandard2.0`, `net8.0`, `net9.0`, `net10.0` | Core engine, bounded async pipeline, masking, alerting, multi-channel notification dispatcher, InMemory & JSONL storage |
| [`RuntimeLens.AspNetCore`](src/RuntimeLens.AspNetCore/README.md) | `net8.0`, `net9.0`, `net10.0` | HTTP middleware, `ILogger` capture, `DiagnosticSource` collector, `[ProfileMethod]`, optional `/runtimelens/ingest` endpoint |
| [`RuntimeLens.Dashboard`](src/RuntimeLens.Dashboard/README.md) | `net8.0`, `net9.0`, `net10.0` | Embedded zero-CDN SPA & REST/SSE API, Login + ALTCHA, Users/Service-Scope/Audit, Profile, Custom & Public Dashboards |
| [`RuntimeLens.Storage.SQLite`](src/RuntimeLens.Storage.SQLite/README.md) | `netstandard2.0`, `net8.0`, `net9.0`, `net10.0` | Embedded WAL-mode SQLite store with daily partitions, GZip compression, hourly rollups, and persistent user/audit/config tables |
| [`RuntimeLens.Integrations.EntityFrameworkCore`](src/RuntimeLens.Integrations.EntityFrameworkCore/README.md) | `net8.0`, `net9.0`, `net10.0` | EF Core SQL command & transaction interceptors with SQL literal masking |
| [`RuntimeLens.Integrations.Redis`](src/RuntimeLens.Integrations.Redis/README.md) | `netstandard2.0`, `net8.0`, `net9.0`, `net10.0` | StackExchange.Redis instrumented wrapper with slow/timeout tracking |
| [`RuntimeLens.OpenTelemetry`](src/RuntimeLens.OpenTelemetry/README.md) | `netstandard2.0`, `net8.0`, `net9.0`, `net10.0` | OpenTelemetry `ActivitySource` bridging and optional OTLP trace/metric exporter |

## Quick Start (ASP.NET Core)

Install the packages:

```bash
dotnet add package RuntimeLens.AspNetCore
dotnet add package RuntimeLens.Dashboard
dotnet add package RuntimeLens.Storage.SQLite # optional, recommended for persistence & user management
```

Register RuntimeLens in `Program.cs`:

```csharp
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.Dashboard.Extensions;
using RuntimeLens.Storage.SQLite;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRuntimeLens(options =>
{
    options.ServiceName = "OrdersApi";
    options.Environment = builder.Environment.EnvironmentName;
    // Keep up to 30 days or 2 GB on disk (whichever comes first)
    options.Retention.KeepForDays(30).MaxDiskSizeGb(2);
});

// Optional: embedded daily-partitioned WAL SQLite persistence (default is InMemory)
builder.Services.AddRuntimeLensSqliteStorage("data/runtimelens.db");

builder.Services.AddRuntimeLensDashboard(dashboard =>
{
    dashboard.RoutePrefix = "/runtimelens";
    dashboard.DefaultLanguage = "en"; // en, tr, de, fr, ar
    dashboard.DefaultTheme = "dark";  // dark, light
    dashboard.DefaultTimeRange = "15m";

    // On SQLite/JSONL this activates Login + ALTCHA + Root Admin + Users/Service-Scope + Audit Log + Profile
    dashboard.Authentication.Enabled = true;
    dashboard.Authentication.Username = "admin";
    dashboard.Authentication.Password = builder.Configuration["RuntimeLens:Password"]!;
    dashboard.Authentication.SessionSigningKey = builder.Configuration["RuntimeLens:SessionKey"];
});

var app = builder.Build();

app.UseRuntimeLens();
app.UseRuntimeLensDashboard();

app.MapGet("/orders", (ILogger<Program> logger) =>
{
    logger.LogInformation("Orders endpoint handled");
    return Results.Ok(new { status = "ok" });
});

app.Run();
```

Open `https://localhost:<port>/runtimelens` to inspect traces, structured logs, metrics, runtime health, alerts, and dashboards.

## Key Production Features

### 1. Users, Service-Scoped Access Control & Self-Service Profile
When **both** persistent storage (SQLite or JSONL) and `Authentication.Enabled = true` are active:
- **Interactive Login**: Self-hosted, zero-CDN, unbranded ALTCHA SHA-256 Proof-of-Work challenge + per-IP rate limiting (`LoginRateLimitPerMinute`, `AltchaRateLimitPerMinute`) + HMAC-SHA256 signed `HttpOnly` `SameSite=Strict` session cookies.
- **Roles & Root Protection**: First admin is seeded as an immutable **Root Admin** (cannot be deleted, deactivated, demoted, or restricted). Additional accounts use practical roles: `Viewer` (read-only), `Operator` (+ alert ack & JSON/CSV export), and `Admin` (full management).
- **Per-Service Authorization**: Grant each user access to **All Services** or restrict them to **Selected Services** — enforced strictly server-side across overview, traces, trace inspector, compare, logs, SSE stream, APM, dependencies, metrics, exceptions, alerts, widget queries, and exports.
- **Self-Service Profile & Per-User Preferences**: Every logged-in user can update their display name and password from the sidebar profile card (`PUT /api/auth/profile`), while language, theme, auto-refresh interval, and sidebar state persist per account in `localStorage`.
- **Audit Log**: Records sign-ins, failed logins, logouts, profile edits, user/dashboard/public-share/notification-channel changes, exports, and telemetry clears.

> When running on `InMemory` storage or with `Authentication.Enabled = false`, user management and audit endpoints remain inactive automatically.

### 2. Multi-Channel Alert Notifications & Repeat Cooldown
Configure multiple independent channels of any type live in **Alerts → Notification Channels** (persisted in SQLite/JSONL, with secret redaction, test-send, and delivery history) or in code:
- **Email (SMTP)**: Responsive enterprise HTML + plain-text email template with live HTML preview, Explicit STARTTLS (Port `587`), and multiple recipients.
- **Webhook / API**: `POST`/`PUT`/`PATCH`, `None`/`Bearer`/`Basic`/`ApiKeyHeader` authentication, custom headers, and 1-click official payload presets for **Standard JSON**, **Slack**, **Microsoft Teams Workflows (Adaptive Card v1.5)**, and **Discord**.
- **Telegram Bot**: Official Bot API `HTML` formatting with modern `link_preview_options`, automatic 4096-character safe truncation, multi-chat delivery, silent mode, and forum topic (`message_thread_id`) support.
- **Repeat Cooldown (Anti-Spam)**: Global default (`DefaultCooldownMinutes`, default `15 min`, `0` = off) + optional per-channel override + per-channel `ServiceFilter` suppress duplicate notifications for the same firing rule & service until the cooldown elapses (while `Resolved` transitions notify immediately).

### 3. Custom Dashboards & Hardened Public Read-Only Sharing
- Build custom layouts with 15 widget types and live FLIP drag-and-drop card reordering (plus JSON export/import).
- Optionally publish read-only public status links (`/runtimelens/public/{token}`) secured with 192-bit tokens, expiration, strict CSP / `X-Frame-Options` / `no-referrer` / `noindex` headers, dedicated per-IP rate limiting, response caching, and automatic stripping of sensitive log/trace/exception widgets.

### 4. Lightweight Central Log & Trace Collector (Library or 2-Command Docker)
Any ASP.NET Core host running RuntimeLens can accept `TelemetryIngestBatch` payloads from multiple .NET services over HTTPS:

```csharp
app.MapRuntimeLensIngestion(ingest =>
{
    ingest.RoutePath = "/runtimelens/ingest";
    ingest.ApiKey = builder.Configuration["RuntimeLens:IngestApiKey"];
});
```

Or launch the ready-to-run standalone Docker collector (backed by persistent SQLite WAL storage):

```bash
cp .env.example .env          # set admin password, session key, and ingest API key
docker compose up -d --build  # collector + dashboard at http://localhost:5080/runtimelens
```

> **Sizing guidance**: Ideal for single apps (in-process) and small-to-medium internal fleets (2–20 services) where zero operational overhead matters. For cluster-wide multi-terabyte log aggregation or SIEM workloads, pair RuntimeLens with `RuntimeLens.OpenTelemetry` to export via OTLP to Seq, Elasticsearch, Loki, or Grafana Tempo.

## Optional Integrations

### Entity Framework Core

```csharp
builder.Services.AddRuntimeLensEntityFrameworkCore(opt => opt.SlowQueryThresholdMs = 300);

builder.Services.AddDbContext<AppDbContext>((sp, options) =>
    options.UseSqlServer(connectionString).AddRuntimeLensInterceptors(sp));
```

### StackExchange.Redis

```csharp
builder.Services.AddRuntimeLensRedis(opt => opt.SlowCommandThresholdMs = 100);
// Inject RuntimeLensRedisClient or call database.WithRuntimeLens(runtimeLens)
```

### OpenTelemetry & OTLP Export

```csharp
builder.Services.AddRuntimeLensOpenTelemetry(otel =>
{
    otel.EnableOtlpExporter = true;
    otel.OtlpEndpoint = "http://localhost:4317";
});
```

## Documentation

- [Configuration Reference](docs/CONFIGURATION.md) — storage providers, high-volume SQLite, retention, auth/ALTCHA/service-scoped users, masking, alerting, and multi-channel notifications
- [Central Log & Trace Collector Guide](docs/CENTRAL_COLLECTOR.md) — Docker quickstart, manual collector host, client batch forwarding, and sizing checklist
- [Benchmarks](docs/BENCHMARKS.md) — BenchmarkDotNet latency and allocation measurements

## License

MIT — see [LICENSE](LICENSE).
