# RuntimeLens

**In-process APM, distributed tracing, structured logging, metrics, masking, and multi-channel alerting for .NET — zero external infrastructure required.**

`RuntimeLens` is the core telemetry engine powering the [RuntimeLens](https://github.com/erbasaran/RuntimeLens.NET) observability suite. Use it directly in worker services, console apps, and libraries, or pair it with `RuntimeLens.AspNetCore`, `RuntimeLens.Dashboard`, and `RuntimeLens.Storage.SQLite` for full-stack web observability with an embedded zero-CDN dashboard.

![RuntimeLens Dashboard Overview](https://raw.githubusercontent.com/erbasaran/RuntimeLens.NET/main/docs/assets/dashboard-overview.png)

## Installation

```bash
dotnet add package RuntimeLens
```

**Supported Target Frameworks:** `netstandard2.0`, `net8.0`, `net9.0`, `net10.0` · **AOT & Trimming Friendly**

> **Building an ASP.NET Core web app?** Install `RuntimeLens.AspNetCore` (which transitively references `RuntimeLens`), `RuntimeLens.Dashboard`, and optionally `RuntimeLens.Storage.SQLite`.

## What This Package Gives You

- **Ultra-low-overhead tracing**: W3C `Activity` correlation, call-tree capture, per-span memory & GC deltas, and head sampling (`0.56 ns / 0 B` disabled, `3.94 ns / 0 B` sampled out).
- **Non-blocking bounded pipeline**: Lock-free `Channel<T>` batching with configurable queue capacity, batch size, flush interval, and drop policy (`DropOldest`, `DropNewest`, `Wait`) so observability never stalls application threads.
- **Built-in storage & single-source-of-truth retention**:
  - `InMemoryStorageProvider` — zero-disk ring buffer for development and ephemeral services.
  - `JsonLinesStorageProvider` — source-generated append-only JSONL with rotation plus persistent user, audit, dashboard, and notification config storage.
  - Fluent retention API: `options.Retention.KeepForDays(30).MaxDiskSizeGb(2)`, `UnlimitedTime()`, `UnlimitedDisk()`, or `options.UseHighVolumePreset(365, 50)`.
- **Automatic sensitive data masking**: Redacts authorization headers, cookies, passwords, tokens, SQL string literals, connection strings, credit cards, and custom regex patterns via `SensitiveDataMasker`.
- **Alert engine & multi-channel notifications**: Built-in latency (P95/P99), error-rate, CPU, memory, slow SQL/Redis, and ThreadPool rules plus `AlertNotificationDispatcher` supporting **multiple independent Email (SMTP STARTTLS + responsive HTML template), Webhook / API (Slack, MS Teams Workflows Adaptive Card v1.5, Discord, custom JSON), and Telegram Bot (`link_preview_options`, 4096-char safe truncation)** channels with global & per-channel **repeat-alert cooldowns** and service filters.
- **Diagnostics utilities**: Flame graph builder, side-by-side `SnapshotComparer` trace diffing, and JSON / CSV exporters.

## Quick Start (Worker / Console App)

```csharp
using Microsoft.Extensions.Options;
using RuntimeLens;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;

var options = new RuntimeLensOptions
{
    ServiceName = "InvoiceWorker",
    Environment = "Production"
};

// Persist to rotating JSONL files with a 30-day / 1 GB retention budget
options.Storage.Provider = RuntimeLensStorageProvider.JsonLines;
options.Storage.FilePath = "data/invoice-worker.jsonl";
options.Retention.KeepForDays(30).MaxDiskSizeGb(1);

// Optional: configure alert notifications with 15-minute anti-spam repeat cooldown
options.Alerting.Notifications.DefaultCooldownMinutes = 15;
options.Alerting.Notifications.Channels.Add(new AlertNotificationChannel
{
    Id = "ops-telegram",
    Name = "Ops Telegram",
    Type = NotificationChannelType.Telegram,
    Enabled = true,
    MinimumSeverity = AlertSeverity.Warning,
    Telegram = new TelegramNotificationSettings
    {
        BotToken = Environment.GetEnvironmentVariable("RL_TG_TOKEN") ?? string.Empty,
        ChatId = "-1001234567890"
    }
});

options.Validate();

using var engine = new RuntimeLensEngine(Options.Create(options));

using (var scope = engine.StartScope("GenerateMonthlyInvoices", category: "Worker"))
{
    scope.AddTag("batch.size", "250");
    engine.Metrics.Counter("invoices.generated", "count").Increment(250);
    engine.RecordLog("Invoice batch completed.");
}
```

## Choosing RuntimeLens Packages

| Package | When to Install |
|---|---|
| `RuntimeLens.Abstractions` | Domain libraries, custom plugins, or remote services sending `TelemetryIngestBatch` payloads |
| **`RuntimeLens`** *(this package)* | Core engine for workers, console apps, or direct programmatic instrumentation |
| `RuntimeLens.AspNetCore` | ASP.NET Core HTTP profiling, `ILogger` correlation, `DiagnosticSource` SQL/HTTP capture, `/runtimelens/ingest` |
| `RuntimeLens.Dashboard` | Embedded zero-CDN React + ECharts dashboard UI, Login + ALTCHA, Users/Service-Scope, Profile, Audit Log |
| `RuntimeLens.Storage.SQLite` | Production daily-partitioned WAL SQLite storage with GZip compression & hourly rollups |
| `RuntimeLens.Integrations.EntityFrameworkCore` | EF Core SQL command & transaction interceptors with SQL literal masking |
| `RuntimeLens.Integrations.Redis` | `StackExchange.Redis` profiling wrapper with slow & timeout tracking |
| `RuntimeLens.OpenTelemetry` | External `ActivitySource` bridging and opt-in OTLP trace/metric export |

## Documentation & Source

- [GitHub Repository](https://github.com/erbasaran/RuntimeLens.NET)
- [Configuration Reference](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CONFIGURATION.md)
- [Central Collector & Docker Guide](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CENTRAL_COLLECTOR.md)
- [Benchmarks](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/BENCHMARKS.md)
