# RuntimeLens

**In-process APM, distributed tracing, structured logging, metrics, masking, and multi-channel alerting for .NET — zero external infrastructure required.**

`RuntimeLens` is the core telemetry engine powering the [RuntimeLens](https://github.com/erbasaran/RuntimeLens.NET) observability suite. Use it directly in worker services and console applications. Web applications install `RuntimeLens.AspNetCore` and `RuntimeLens.Dashboard`, which bring this package along.

![RuntimeLens Dashboard Overview](https://raw.githubusercontent.com/erbasaran/RuntimeLens.NET/main/docs/assets/dashboard-overview.png)

## Installation

```bash
dotnet add package RuntimeLens
```

**Supported Target Frameworks:** `netstandard2.0`, `net8.0`, `net9.0`, `net10.0`, `net11.0` · **AOT & Trimming Friendly**

> **Building an ASP.NET Core web app?** Install `RuntimeLens.AspNetCore` (which transitively references `RuntimeLens`), `RuntimeLens.Dashboard`, and optionally `RuntimeLens.Storage.SQLite`.

## What This Package Gives You

- **Tracing with little overhead**: W3C trace context, nested operations, memory and GC deltas per span, and sampling. A span with two tags takes about 4 µs on the calling thread, a span that is not sampled 42 ns.
- **Automatic instrumentation**: `HttpClient`, SQL Server, PostgreSQL, MySQL, Oracle, MongoDB, Elasticsearch, RabbitMQ, MassTransit, Azure Service Bus, and more are recorded without further code.
- **Non-blocking bounded pipeline**: A bounded `Channel<T>` with configurable capacity, batch size, flush interval, and drop policy. Application threads only add to the queue.
- **Central collector**: `options.SendToCollector(endpoint, apiKey)` sends a masked copy of the telemetry to another application, compressed and with retries.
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

## Other RuntimeLens Packages

| Package | Install it to |
|---|---|
| `RuntimeLens.AspNetCore` | record requests, logs, and calls of an ASP.NET Core application, or receive telemetry of other services |
| `RuntimeLens.Dashboard` | get the dashboard at `/runtimelens` |
| `RuntimeLens.Integrations.EntityFrameworkCore`, `.Redis`, `.Kafka` | monitor libraries that publish no complete diagnostics themselves |
| `RuntimeLens.Storage.SQLite`, `.PostgreSql`, `.SqlServer`, `.Oracle` | keep the telemetry of RuntimeLens in a database; choose at most one |
| `RuntimeLens.OpenTelemetry` | export through OTLP |
| `RuntimeLens.Abstractions` | use the contracts in class libraries and plugins without further dependencies |

## Documentation & Source

- [GitHub Repository](https://github.com/erbasaran/RuntimeLens.NET)
- [Configuration Reference](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CONFIGURATION.md)
- [Central Collector & Docker Guide](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CENTRAL_COLLECTOR.md)
- [Benchmarks](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/BENCHMARKS.md)
