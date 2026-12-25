# RuntimeLens.Dashboard

**Zero-CDN embedded observability dashboard UI & REST/SSE API for ASP.NET Core — no Docker, Node.js, Grafana, or external internet required.**

All React, Tailwind CSS, Apache ECharts visualizations, and icons are compiled and embedded directly into this assembly. Mount `app.UseRuntimeLensDashboard()` and open `/runtimelens` to inspect live traces, structured logs, metrics, runtime health, alerts, custom dashboards, and users.

![RuntimeLens Dashboard Overview](https://raw.githubusercontent.com/erbasaran/RuntimeLens.NET/main/docs/assets/dashboard-overview.png)

## Installation

```bash
dotnet add package RuntimeLens.AspNetCore
dotnet add package RuntimeLens.Dashboard
dotnet add package RuntimeLens.Storage.SQLite # optional, enables persistent SQLite storage & full user management
```

**Supported Target Frameworks:** `net8.0`, `net9.0`, `net10.0`, `net11.0`

## What's Included

- **Complete Observability Workspace**:
  - **Overview & Runtime Health**: KPI cards (requests, latency P50/P95/P99, error rate, active alerts, GC heap, pipeline stats), latency timeline, span category breakdown, slowest/busiest endpoints, and live CPU / GC / ThreadPool health.
  - **Topology**: services, databases, caches, queues, and external APIs with request rate, latency, and error rate, found from the recorded calls without configuration.
  - **Trace Explorer & Inspector**: Fast paginated search, waterfall timeline with per-span memory column, call tree, flame graph, correlated logs, and side-by-side **Trace Compare**.
  - **Log Explorer**: Structured search, severity filters, real-time SSE log stream, clickable `TraceId` drill-down, and JSON/CSV export.
  - **APM, Dependencies, Metrics & Exceptions**: Endpoint latency/status distribution, SQL/Redis/outgoing HTTP breakdown, custom metric charts, and grouped stack traces.
  - **Custom Dashboards & Public Status Links**: 15 widget types, live FLIP drag-and-drop reordering, JSON import/export, and hardened **Public Read-Only Share Links** (192-bit tokens, expiration, CSP/anti-clickjacking/`no-referrer`/`noindex`, dedicated rate limit, micro-caching, and automatic stripping of sensitive widgets).
- **Multi-Channel Alert Notification Manager**: Manage multiple **Email (SMTP STARTTLS + live HTML preview)**, **Webhook / API** (1-click **Standard JSON**, **Slack**, **MS Teams Workflows Adaptive Card v1.5**, and **Discord** presets), and **Telegram Bot** channels live in the UI with global & per-channel **repeat cooldown (anti-spam)**, service filters, test delivery, and delivery log.
- **Persistent Users, Service-Scoped Access Control, Profile & Audit Trail**:
  - Automatically activates when paired with persistent storage (SQLite / JSONL) and `Authentication.Enabled = true` (remains completely inactive on `InMemory` storage or when auth is disabled).
  - Interactive Login page with self-hosted unbranded **ALTCHA SHA-256 Proof-of-Work**, per-IP rate limiting, and protected `HttpOnly` `SameSite=Strict` session cookies that end when the password changes.
  - Irrevocable **Root Admin** + `Viewer` / `Operator` / `Admin` roles + **per-user service authorization** (*All Services* or *Selected Services* enforced server-side across every telemetry API, SSE stream, and export).
  - **Self-service Account Profile** (sidebar footer card: edit display name & change password) + **per-user `localStorage` workspace preferences** (language, theme, auto-refresh interval, sidebar state).
  - Searchable **Audit Log** recording logins, profile edits, user/role/scope changes, dashboard/public-share edits, notification channel CRUD, exports, and clears.
- **Built-in Ergonomics & Resilience**: Dark & light themes, 5 languages (`en`, `tr`, `de`, `fr`, `ar` with RTL), all or only those you choose, Kibana-style time range picker (`15m` default + presets + relative + custom dates), flexible auto-refresh (`Auto: Off` default + presets + custom minutes/hours), and live `/api/health` connection tracking (`Connected` / `Live` / `Disconnected`) with offline banner.

## Quick Start

```csharp
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.Dashboard.Extensions;
using RuntimeLens.Storage.SQLite;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRuntimeLens(options =>
{
    options.ServiceName = "CatalogApi";
    options.Environment = builder.Environment.EnvironmentName;
    options.Retention.KeepForDays(30).MaxDiskSizeGb(2);
});

// Recommended: embedded SQLite unlocks durable storage + interactive Login, Users, Service Scope, Profile & Audit Log
builder.Services.AddRuntimeLensSqliteStorage("data/runtimelens.db");

builder.Services.AddRuntimeLensDashboard(dashboard =>
{
    dashboard.RoutePrefix = "/runtimelens";
    dashboard.Languages = ["en", "tr"];   // optional; without it all five languages are offered
    dashboard.DefaultTheme = "dark";      // "dark" or "light"
    dashboard.DefaultTimeRange = "15m";   // default time window
    dashboard.UseUtcTimestamp = true;

    dashboard.Authentication.Enabled = true;
    dashboard.Authentication.Username = "admin";
    dashboard.Authentication.Password = builder.Configuration["RuntimeLens:Password"]!;
    dashboard.Authentication.RequireAltcha = true;

    dashboard.Access.AllowAnonymousInDevelopment = true;
    dashboard.Access.AllowAnonymousInProduction = false;

    // Optional hardened read-only public status dashboards
    dashboard.PublicDashboards.Enabled = true;
});

var app = builder.Build();

app.UseRuntimeLens();
app.UseRuntimeLensDashboard();

app.Run();
```

Open `https://localhost:<port>/runtimelens` once your application starts.

### Languages

| Goal | Configuration |
|---|---|
| Let users choose any language | nothing |
| Offer some languages | `dashboard.Languages = ["tr", "en"];` |
| Use one language and hide the menu | `dashboard.Languages = ["tr"];` |

The first language is the default. Set `DefaultLanguage` to start with another one. An unknown code is reported at startup.

## Key Configuration (`DashboardOptions`)

| Option | Default | Description |
|---|---|---|
| `RoutePrefix` | `"/runtimelens"` | URL prefix for the embedded SPA and `/api/*` endpoints (auto-excluded from profiling) |
| `Languages` | all | Languages in the menu, in this order (`en`, `tr`, `de`, `fr`, `ar`). A single language hides the menu |
| `DefaultLanguage` | first of `Languages` | Language until a user selects another one |
| `DefaultTheme` | `"dark"` | Initial theme (`dark` or `light`) |
| `DefaultTimeRange` | `"15m"` | Initial time window (`5m`, `15m`, `30m`, `1h`, `6h`, `24h`, `7d`, `all`) |
| `UseUtcTimestamp` | `true` | Render timestamps in UTC (`true`) or browser local time (`false`) |
| `Authentication.Enabled` | `false` | Enables auth (Basic Auth on InMemory; Login + ALTCHA + Users/Service-Scope/Profile/Audit on SQLite/JSONL) |
| `Authentication.RequireAltcha` | `true` | Requires self-hosted unbranded ALTCHA SHA-256 Proof-of-Work on interactive sign-in |
| `Authentication.SessionTimeoutHours` | `12` | Signed session cookie lifetime (1–720 hours) |
| `Authentication.SessionSigningKey` | `null` | Optional key for containers and several instances. Without it, ASP.NET Core Data Protection protects the sessions |
| `Authentication.LoginRateLimitPerMinute` | `15` | Per-IP login rate limit (`429 Too Many Requests` on overflow) |
| `Access.AllowAnonymousInProduction` | `false` | Locks the dashboard outside Development unless auth, policy, or roles are configured |
| `Access.RequireCsrfHeader` | `true` | Enforces `X-RuntimeLens-CSRF` on POST/PUT/DELETE dashboard endpoints |
| `PublicDashboards.Enabled` | `true` | Enables hardened read-only public share tokens with strict CSP and sensitive-widget stripping |

## Documentation & Source

- [GitHub Repository](https://github.com/erbasaran/RuntimeLens.NET)
- [Configuration Reference](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CONFIGURATION.md)
- [Central Collector & Docker Guide](https://github.com/erbasaran/RuntimeLens.NET/blob/main/docs/CENTRAL_COLLECTOR.md)
