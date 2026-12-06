# RuntimeLens

[![NuGet Version](https://img.shields.io/nuget/v/RuntimeLens.svg)](https://www.nuget.org/packages/RuntimeLens)
[![License](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

**RuntimeLens** is a high-performance runtime diagnostics and observability platform for .NET applications. It helps developers understand application behavior, track execution bottlenecks, inspect memory allocations, analyze GC spikes, and troubleshoot production issues — all with zero application downtime and minimal configuration.

<p align="center">
  <img src="docs/assets/dashboard-overview.png" alt="RuntimeLens Embedded Web Dashboard" width="100%" />
</p>

---

## Why RuntimeLens?

| Feature | Description |
|---|---|
| ⚡ **Near-Zero Overhead** | Built on `System.Threading.Channels`, `Span<T>`, `ValueTask`, and `ArrayPool` for minimal runtime footprint. |
| 💾 **Persistent Storage** | Choose between in-memory ring-buffer (`InMemory`) or persistent JSON file storage (`File`) that survives application restarts. |
| 🎯 **Declarative Profiling** | Profile controller actions with `[ProfileMethod]` attribute — no boilerplate code required. |
| 📊 **Embedded Dashboard** | Self-contained web UI with zero CDN dependencies, dark/light themes, and server-driven localization (TR/EN). |
| 🚨 **Smart Alerts** | Automated detection for slow requests, memory spikes, and GC collection spikes with deduplicated parent-child alert counting. |
| 🧹 **Noise Filtering** | 3-tier automatic filter excluding Chrome DevTools, favicons, Hot Reload, BrowserLink, and source map requests. |
| 🌳 **Call Tree & Flame Graph** | Interactive execution hierarchy with thread info, tags, and metadata display. |
| 🔍 **Global Search** | Instant trace searching by operation, trace ID, category, tags, or exception messages. |
| 📤 **Multi-Format Export** | Non-blocking JSON and 14-column aligned CSV trace exports. |
| 🛡️ **NativeAOT & Trimming** | Full trimming-friendly APIs with `System.Text.Json` source generation support. |
| 🔌 **Plugin Architecture** | Extensible `IPlugin` lifecycle hooks for custom trace processing pipelines. |
| 🔑 **Scoped Authentication** | Optional Basic Auth that applies exclusively to dashboard endpoints. |

---

## NuGet Packages

| Package | Description | Target Frameworks |
|---|---|---|
| [`RuntimeLens`](https://www.nuget.org/packages/RuntimeLens/) | Core telemetry engine, storage providers, analysis rules, and export providers. | `netstandard2.0`, `net8.0`, `net9.0`, `net10.0` |
| [`RuntimeLens.Abstractions`](https://www.nuget.org/packages/RuntimeLens.Abstractions/) | Shared interfaces (`IRuntimeLens`, `ISpanScope`, `IStorageProvider`, `IPlugin`) and data models. | `netstandard2.0`, `net8.0`, `net9.0`, `net10.0` |
| [`RuntimeLens.AspNetCore`](https://www.nuget.org/packages/RuntimeLens.AspNetCore/) | ASP.NET Core middleware, DI extensions, `[ProfileMethod]` action filter, and `DiagnosticSource` listener. | `net8.0`, `net9.0`, `net10.0` |
| [`RuntimeLens.Dashboard`](https://www.nuget.org/packages/RuntimeLens.Dashboard/) | Embedded web dashboard UI, REST API endpoints, localization, and Basic Auth middleware. | `net8.0`, `net9.0`, `net10.0` |

---

## Quick Start

### Installation

```bash
# Core Telemetry & ASP.NET Core Integration
dotnet add package RuntimeLens.AspNetCore

# Embedded Web Dashboard
dotnet add package RuntimeLens.Dashboard
```

### Minimal API Setup (`Program.cs`)

```csharp
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.Dashboard.Extensions;
using RuntimeLens.Options;

var builder = WebApplication.CreateBuilder(args);

// 1. Register RuntimeLens core telemetry & storage
builder.Services.AddRuntimeLens(options =>
{
    options.EnableDashboard = true;
    options.EnableSqlTracking = true;
    options.EnableHttpTracking = true;
    options.EnableMemoryTracking = true;
    options.EnableGcTracking = true;

    // Storage: InMemory (default) or File (survives restarts)
    options.Storage.Mode = StorageMode.File;
    options.Storage.FilePath = "runtimelens-traces.json";
    options.Storage.MaxSnapshotsInMemory = 5000;

    options.Sampling.Rate = 1.0;                   // 100% sampling
    options.Filters.SlowRequestThresholdMs = 500;   // Slow request alert threshold
    options.Filters.TrackDashboardRequests = false;  // Exclude self-profiling
    options.Filters.IgnoreNamespace("Microsoft");    // Exclude framework namespaces
});

// 2. Register RuntimeLens Dashboard UI
builder.Services.AddRuntimeLensDashboard(options =>
{
    options.RoutePrefix = "/runtimelens";   // Dashboard URL path
    options.DefaultLanguage = "en";         // "tr" for Turkish, "en" for English
    options.DefaultTheme = "dark";          // "dark" or "light"
    options.UseUtcTimestamp = true;          // UTC or local browser time

    // Scoped Basic Authentication (applies ONLY to /runtimelens endpoints)
    options.Authentication.Enabled = false;
    options.Authentication.Username = "admin";
    options.Authentication.Password = "SecretPassword123!";
});

var app = builder.Build();

app.UseRouting();
app.UseRuntimeLens();              // Enable telemetry middleware
app.UseRuntimeLensDashboard();     // Enable dashboard endpoints

app.MapGet("/api/order/{id}", async (int id, IRuntimeLens runtimeLens) =>
{
    using var scope = runtimeLens.StartScope("ProcessOrder", "BusinessLogic");
    scope.AddTag("order.id", id.ToString());

    await Task.Delay(50); // Simulate work
    return Results.Ok(new { OrderId = id, Status = "Processed" });
});

app.Run();
```

After starting the application, navigate to **`http://localhost:5000/runtimelens`** to open the dashboard.

---

## Declarative Method Profiling

Decorate controller actions or services with `[ProfileMethod]` to automatically profile execution time, memory allocations, and exceptions:

```csharp
using Microsoft.AspNetCore.Mvc;
using RuntimeLens.AspNetCore.Filters;

[ApiController]
[Route("api/[controller]")]
public class OrdersController : ControllerBase
{
    [HttpGet("{id}")]
    [ProfileMethod("GetOrderById", "API")]
    public IActionResult GetOrder(int id)
    {
        return Ok(new { Id = id, Amount = 250.00 });
    }
}
```

---

## Manual Profiling & Custom Tags

Add manual spans, custom key-value tags, and metrics anywhere in your codebase:

```csharp
public class PaymentService
{
    private readonly IRuntimeLens _runtimeLens;

    public PaymentService(IRuntimeLens runtimeLens)
    {
        _runtimeLens = runtimeLens;
    }

    public async Task ProcessPaymentAsync(string orderId, decimal amount)
    {
        using var scope = _runtimeLens.StartScope("ProcessPayment", "PaymentGateway");

        // Tags are rendered as interactive badges in the dashboard
        scope.AddTag("payment.order_id", orderId);
        scope.AddTag("payment.amount", amount.ToString("C"));
        scope.AddTag("gateway.provider", "Stripe");

        // Record custom metrics
        scope.RecordMetric("payment_amount", (double)amount, "USD");

        try
        {
            await Task.Delay(100); // Simulate API call
        }
        catch (Exception ex)
        {
            _runtimeLens.TrackException(ex);
            throw;
        }
    }
}
```

---

## Automatic Noise Filtering

RuntimeLens includes a built-in 3-tier noise filter (`NoiseFilter`) that automatically excludes irrelevant requests from trace collection:

| Tier | Filtered Patterns |
|---|---|
| **Chrome/Edge DevTools** | `/.well-known/`, `com.chrome.devtools`, `chrome-extension://`, `moz-extension://` |
| **Favicons & Browser Icons** | `/favicon`, `*.ico`, `apple-touch-icon`, `android-chrome` |
| **Hot Reload & Dev Tools** | `/getScriptTag`, `/browserLink`, `/vs/browserlink`, `/aspnetcore-browser-refresh` |
| **Source Maps** | `*.map`, `*.css.map`, `*.js.map` |

> Noise filtering is applied at the middleware level (incoming HTTP), the `DiagnosticSource` listener (outgoing HTTP), and the file storage provider (persistence load).

---

## Diagnostic Alert Rules

RuntimeLens ships with three built-in diagnostic alert rules that evaluate every captured trace:

| Rule ID | Rule Name | Trigger Condition | Severity |
|---|---|---|---|
| `RL001` | Slow Request Detection | `DurationMs > 500ms` (configurable) | ⚠️ Warning / 🔴 Critical (>1500ms) |
| `RL002` | High Memory Allocation | `MemoryAllocatedBytes > 10 MB` | ⚠️ Warning |
| `RL003` | High GC Trigger Rate | `Gen2 > 0` or `Gen1 > 2` per span | ⚠️ Warning / 🔴 Critical (Gen2) |

Alerts are automatically **deduplicated by TraceId + RuleName** to prevent parent-child span double counting.

---

## Configuration Reference

### `RuntimeLensOptions`

| Property | Type | Default | Description |
|---|---|---|---|
| `EnableDashboard` | `bool` | `true` | Enables/disables dashboard integration. |
| `EnableSqlTracking` | `bool` | `true` | Tracks SQL queries via `DiagnosticListener`. |
| `EnableHttpTracking` | `bool` | `true` | Tracks outgoing `HttpClient` calls via `DiagnosticListener`. |
| `EnableRedisTracking` | `bool` | `true` | Tracks Redis commands via `DiagnosticListener`. |
| `EnableMemoryTracking` | `bool` | `true` | Tracks byte allocations per span via `GC.GetAllocatedBytesForCurrentThread()`. |
| `EnableGcTracking` | `bool` | `true` | Tracks Gen 0/1/2 collection counts per span. |

### `SamplingOptions`

| Property | Type | Default | Description |
|---|---|---|---|
| `Rate` | `double` | `1.0` | Sampling probability (`1.0` = 100%, `0.1` = 10%). |

### `StorageOptions`

| Property | Type | Default | Description |
|---|---|---|---|
| `Mode` | `StorageMode` | `InMemory` | `InMemory` (fast, transient) or `File` (persistent, survives restarts). |
| `FilePath` | `string` | `"runtimelens-traces.json"` | JSON file path for persistent storage. |
| `MaxSnapshotsInMemory` | `int` | `5000` | Maximum trace snapshots retained. |
| `AutoFlushIntervalMs` | `int` | `3000` | Auto-flush interval for file storage (ms). |

### `FilterOptions`

| Property | Type | Default | Description |
|---|---|---|---|
| `SlowRequestThresholdMs` | `double` | `500.0` | Threshold for slow request alerts and filters. |
| `TrackDashboardRequests` | `bool` | `false` | If `false`, RuntimeLens dashboard requests are excluded from traces. |
| `DashboardRoutePrefix` | `string` | `"/runtimelens"` | Route prefix for identifying self-profiling calls. |
| `IgnoreNamespace(ns)` | `method` | — | Excludes operations matching a namespace prefix. |
| `IgnorePath(path)` | `method` | — | Excludes HTTP requests matching a path prefix. |

### `DashboardOptions`

| Property | Type | Default | Description |
|---|---|---|---|
| `RoutePrefix` | `string` | `"/runtimelens"` | HTTP route prefix for the dashboard UI & APIs. |
| `DefaultLanguage` | `string` | `"en"` | Server-rendered UI language (`"tr"` or `"en"`). |
| `DefaultTheme` | `string` | `"dark"` | Initial theme (`"dark"` or `"light"`). |
| `UseUtcTimestamp` | `bool` | `true` | Format timestamps in UTC (`true`) or local browser time (`false`). |

### `DashboardAuthenticationOptions`

| Property | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `false` | Enables Basic Authentication for dashboard routes only. |
| `Username` | `string` | `"admin"` | Basic Auth username. |
| `Password` | `string` | `"password"` | Basic Auth password. |

---

## Plugin Extensibility

Implement the `IPlugin` interface to hook into the trace processing lifecycle:

```csharp
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;

public class SlackAlertPlugin : IPlugin
{
    public string Name => "SlackAlertPlugin";

    public ValueTask InitializeAsync(IRuntimeLens runtimeLens, CancellationToken ct = default)
    {
        // Setup logic
        return ValueTask.CompletedTask;
    }

    public async ValueTask OnTraceCapturedAsync(TraceSnapshot snapshot, CancellationToken ct = default)
    {
        if (snapshot.DurationMs > 2000)
        {
            // Send Slack notification for very slow requests
            await SendSlackMessageAsync($"⚠️ Slow request: {snapshot.OperationName} ({snapshot.DurationMs:F0}ms)");
        }
    }
}
```

---

## Dashboard Features

The embedded, zero-CDN, fully responsive dashboard delivers an enterprise-grade observability experience across desktop, tablet, and mobile viewports:

- **Executive KPI Bento** — Total traces, average latency with **P50 / P95 / P99** percentiles, error rate %, active alerts, and memory allocation summary
- **Live Request Latency Timeline** — Interactive zero-dependency SVG chart with slow-threshold reference line, hover tooltips, and click-to-inspect drilldown
- **Slowest Endpoints & Runtime Health** — Ranked slowest operations plus live `.NET` GC Heap, Working Set, ThreadPool count, Gen 0/1/2 totals, and process uptime
- **Trace Explorer (Table + Mobile Cards)** — Server-side paginated API (`10–100` per page) with dynamic category pills, `Slow Only` & `Errors Only` toggles, sort field/direction, and adaptive card view on mobile screens
- **Side-by-Side Trace Comparison** — Select any two traces to compare latency, memory, GC, and exception deltas powered by `SnapshotComparer`
- **Trace Detail Inspector** — Overview metadata, recursive Call Tree with self/total time, multi-level interactive Flame Graph, copyable Tags & custom Metrics table, and Exception/Log viewer
- **Alert Center** — Deduplicated alerts with severity indicators, direct `Inspect Trace →` navigation across all pages, and one-click clear
- **Live Theme & Localization** — Instant Dark/Light theme and EN/TR language switching persisted in browser storage, plus keyboard shortcuts (`/`, `R`, `T`, `Esc`)
- **JSON & CSV Export** — One-click streaming download of captured traces

---

## REST API Endpoints

All endpoints are relative to the configured `RoutePrefix` (default: `/runtimelens`):

| Endpoint | Method | Description |
|---|---|---|
| `/{prefix}` | `GET` | Serves the embedded responsive dashboard HTML UI. |
| `/{prefix}/api/overview` | `GET` | Returns overview KPIs, P50/P95/P99 latency percentiles, error rate, category breakdown, top slow endpoints, timeline data, and live .NET runtime health. |
| `/{prefix}/api/traces` | `GET` | Paginated trace query with search, category, slow-only, errors-only, and sorting filters. |
| `/{prefix}/api/traces/{id}` | `GET` | Retrieves a single trace snapshot by `TraceId` or `SpanId`. |
| `/{prefix}/api/compare` | `GET` | Compares two trace snapshots (`?baseId=...&targetId=...`) using `SnapshotComparer`. |
| `/{prefix}/api/alerts` | `GET` | Returns active diagnostic alerts with severity and trace correlation. |
| `/{prefix}/api/alerts/clear` | `POST` | Clears all active diagnostic alerts. |
| `/{prefix}/api/clear` | `POST` | Clears all stored traces and active diagnostic alerts. |
| `/{prefix}/api/export/json` | `GET` | Downloads captured traces as a JSON attachment. |
| `/{prefix}/api/export/csv` | `GET` | Downloads captured traces as a 14-column CSV attachment. |

### Trace Query Parameters

| Parameter | Type | Default | Description |
|---|---|---|---|
| `query` | `string` | `""` | Search filter (operation name, trace ID, category, tags, exceptions). |
| `category` | `string` | `""` | Exact category filter (e.g., `HTTP`, `SQL`, `Database`, `API`). |
| `page` | `int` | `1` | Page number. |
| `pageSize` | `int` | `25` | Items per page (5–100). |
| `onlySlow` | `bool` | `false` | Filter only operations exceeding `SlowRequestThresholdMs`. |
| `onlyErrors` | `bool` | `false` | Filter only traces with captured exceptions. |
| `sortBy` | `string` | `"Date"` | Sort field: `Date`, `Duration`, or `Memory`. |
| `sortDesc` | `bool` | `true` | Sort descending (`true`) or ascending (`false`). |

---

## License

This project is licensed under the **MIT License**.