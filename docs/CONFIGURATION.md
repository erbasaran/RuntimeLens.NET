# Configuration Reference

All RuntimeLens options can be configured via C# delegates or bound from `appsettings.json`. Call `options.Validate()` for fail-fast startup validation.

## Core Options (`RuntimeLensOptions`)

```csharp
builder.Services.AddRuntimeLens(options =>
{
    // Identity metadata attached to all traces, logs, metrics, and runtime snapshots
    options.ServiceName = "BillingApi";
    options.Environment = builder.Environment.EnvironmentName;
    options.InstanceId = Environment.MachineName;

    // Feature toggles (all true by default)
    options.EnableDashboard = true;
    options.EnableLogging = true;
    options.EnableTracing = true;
    options.EnableMetrics = true;
    options.EnableRuntimeMetrics = true;
    options.EnableAlerting = true;
    options.EnableSqlTracking = true;
    options.EnableHttpTracking = true;
    options.EnableRedisTracking = true;
    options.EnableMemoryTracking = true;
    options.EnableGcTracking = true;

    // Head sampling (0.0 to 1.0; default 1.0 = 100%)
    options.Sampling.Rate = 1.0;

    // Noise filtering
    options.Filters.SlowRequestThresholdMs = 500;
    options.Filters.TrackDashboardRequests = false;
    options.Filters.IgnoreNamespace("Microsoft");
    options.Filters.IgnorePath("/health");
    options.Filters.IgnorePath("/metrics");

    // Bounded async pipeline
    options.Pipeline.QueueCapacity = 10_000;
    options.Pipeline.BatchSize = 128;
    options.Pipeline.FlushIntervalMs = 1000;
    options.Pipeline.DropPolicy = QueueFullPolicy.DropOldest;

    // Runtime & payload guards
    options.Performance.RuntimeCollectionInterval = TimeSpan.FromSeconds(10);
    options.Performance.MaxMetricCardinality = 1000;
    options.Performance.MaxTagValueLength = 2048;
    options.Performance.MaxLogMessageLength = 8192;
});
```

---

## Storage Providers

### 1. In-Memory (Default)

Zero-disk ring buffer for development or ephemeral containers:

```csharp
builder.Services.AddRuntimeLens(options =>
{
    options.Storage.Provider = RuntimeLensStorageProvider.InMemory;
    options.Storage.MaxSnapshotsInMemory = 5000;
});
```

### 2. JSON Lines (Built-in File Persistence)

Append-only source-generated JSONL with automatic file rotation, plus persistent user/audit/notification sidecar files:

```csharp
builder.Services.AddRuntimeLens(options =>
{
    options.Storage.Provider = RuntimeLensStorageProvider.JsonLines;
    options.Storage.FilePath = "data/runtimelens.jsonl";
    options.Storage.EnableRotation = true;
    options.Storage.MaxFileSizeBytes = 25L * 1024 * 1024; // 25 MB
    options.Storage.MaxArchivedFiles = 5;
});
```

### 3. Embedded SQLite (`RuntimeLens.Storage.SQLite` — Recommended for Production & High Volume)

Daily time-partitioned WAL-mode SQLite shards (`<name>.yyyy-MM-dd.db`), transparent GZip payload compression (~70–80% disk savings), pre-aggregated hourly rollups for sub-10ms 30d/365d dashboards, and O(1) instant shard drops on expiration or disk budget enforcement:

```csharp
builder.Services.AddRuntimeLens(options =>
{
    // High-volume preset (tuned for ~1M req/day retained up to 365 days within a 50 GB cap)
    options.UseHighVolumePreset(retentionDays: 365, maxDiskGb: 50);
});

builder.Services.AddRuntimeLensSqliteStorage(sqlite =>
{
    sqlite.FilePath = "data/runtimelens.db";
    sqlite.EnableWalMode = true;
    sqlite.EnableTimePartitioning = true;      // Daily shards (runtimelens.yyyy-MM-dd.db)
    sqlite.EnablePayloadCompression = true;    // Transparent GZip compression (>= 384 bytes)
    sqlite.CacheSizeKb = 16384;                // 16 MB page cache
    sqlite.MmapSizeBytes = 128L * 1024 * 1024; // 128 MB memory-mapped reads
    // sqlite.MaxDiskBytes is null by default -> inherits options.Retention.MaxDiskBytes as single source of truth
});
```

---

## Data Retention (`RetentionOptions`)

`options.Retention` is the **single source of truth** across storage providers, following a **"whichever comes first"** rule with low-watermark hysteresis (`DiskLowWatermarkRatio = 0.85`):

```csharp
// Time + Disk ceiling (whichever comes first — recommended)
options.Retention
    .KeepForDays(365)
    .MaxDiskSizeGb(50);

// Size-only FIFO retention (no time limit, keep up to 5 GB)
options.Retention
    .UnlimitedTime()
    .MaxDiskSizeGb(5);

// Time-only retention (keep 30 days, no disk cap)
options.Retention
    .KeepForDays(30)
    .UnlimitedDisk();
```

Or configure per signal and optionally enable persistent row caps:

```csharp
options.Retention.Traces = TimeSpan.FromDays(14);
options.Retention.Logs = TimeSpan.FromDays(30);
options.Retention.MaxDiskSizeMb(512);
options.Retention.CleanupInterval = TimeSpan.FromMinutes(15);
// Optional explicit row ceilings (off by default on persistent providers):
// options.Retention.WithRowCaps(maxTraces: 500_000, maxLogs: 1_000_000, maxMetrics: 1_000_000);
```

---

## Dashboard Options (`DashboardOptions`)

```csharp
builder.Services.AddRuntimeLensDashboard(dashboard =>
{
    dashboard.RoutePrefix = "/runtimelens";
    dashboard.DefaultLanguage = "en";     // "en", "tr", "de", "fr", "ar" (RTL)
    dashboard.DefaultTheme = "dark";      // "dark" or "light"
    dashboard.DefaultTimeRange = "15m";   // "5m", "15m", "30m", "1h", "6h", "24h", "7d", "all"
    dashboard.UseUtcTimestamp = true;

    // Built-in Authentication:
    // - On InMemory storage: Classic Basic Auth (user management inactive)
    // - On SQLite / JSONL storage: Interactive Login + ALTCHA + Root Admin + Users/Roles/Service-Scope + Profile + Audit Log
    dashboard.Authentication.Enabled = true;
    dashboard.Authentication.Username = "admin"; // Seeded as immutable Root Admin on persistent storage
    dashboard.Authentication.Password = builder.Configuration["RuntimeLens:Password"]!;
    dashboard.Authentication.SessionTimeoutHours = 12;
    dashboard.Authentication.SessionSigningKey = builder.Configuration["RuntimeLens:SessionKey"]; // Optional; preserves sessions across restarts
    dashboard.Authentication.RequireAltcha = true;           // Self-hosted SHA-256 Proof-of-Work captcha (zero CDN, unbranded)
    dashboard.Authentication.AltchaMaxNumber = 85_000;
    dashboard.Authentication.LoginRateLimitPerMinute = 15;   // Per-IP login rate limit
    dashboard.Authentication.AltchaRateLimitPerMinute = 30;  // Per-IP challenge rate limit

    // Optional ASP.NET Core Authorization Policy & RBAC
    dashboard.Access.AllowAnonymousInDevelopment = true;
    dashboard.Access.AllowAnonymousInProduction = false;
    dashboard.Access.AuthorizationPolicy = "ObservabilityAccess";
    dashboard.Access.ViewerRoles.Add("Viewer");
    dashboard.Access.OperatorRoles.Add("SRE");
    dashboard.Access.AdminRoles.Add("Admin");

    // API hardening
    dashboard.Access.RequireCsrfHeader = true;
    dashboard.Access.RateLimitRequestsPerMinute = 180;

    // Hardened Public Read-Only Dashboard Sharing
    dashboard.PublicDashboards.Enabled = true;
    dashboard.PublicDashboards.RateLimitRequestsPerMinute = 60;
    dashboard.PublicDashboards.CacheDurationSeconds = 15;
    dashboard.PublicDashboards.MaxAllowedTimeRange = "7d";
    dashboard.PublicDashboards.AllowIframeEmbedding = false;
});
```

### Persistent User Management, Service Scope & Profile Behavior
- **Activation**: Automatically active only when persistent storage (`IRuntimeLensUserStore`, provided by SQLite and JSONL) **and** `Authentication.Enabled = true` are configured.
- **Roles**: `Viewer` (read-only), `Operator` (+ alert acknowledgement & JSON/CSV export), `Admin` (+ users, audit log, dashboards, public share links, notification channels, clear). The seeded `Root` admin is always active, always `Admin`, and always has access to all services.
- **Per-User Service Scope**: Non-root accounts can be granted **All Services** or restricted to **Selected Services** in **Users & Audit**. Restrictions are enforced server-side across all telemetry, trace inspector, compare, SSE log stream, widget queries, alerts, and exports (`403 Forbidden` on unauthorized service requests).
- **Self-Service Profile & Local Preferences**: Signed-in users can update their display name and password (`PUT /api/auth/profile`) from the sidebar footer profile card. Language, theme, auto-refresh interval, and sidebar state persist per account in `localStorage`.

---

## Sensitive Data Masking (`MaskingOptions`)

Enabled by default across HTTP headers, query strings, SQL literals, connection strings, log messages, and diagnostic tags:

```csharp
builder.Services.AddRuntimeLens(options =>
{
    options.Masking.Enabled = true;
    options.Masking.MaskSqlParameters = true;
    options.Masking.MaskConnectionStrings = true;
    options.Masking.MaskCreditCards = true;
    options.Masking.MaskEmails = false;
    options.Masking.Replacement = "***REDACTED***";
    options.Masking.SensitiveKeys.Add("x-internal-token");
    options.Masking.CustomPatterns.Add(@"SECRET-[A-Z0-9]{12}");
});
```

---

## Alerting & Multi-Channel Notifications (`AlertingOptions`)

RuntimeLens supports multiple independent **Email (SMTP)**, **Webhook / API**, and **Telegram Bot** channels with manageable repeat-notification cooldowns and optional per-channel service filters. Channels can be seeded in C# or managed live (with test sends, HTML preview, and delivery history) in **Dashboard → Alerts → Notification Channels**.

```csharp
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Analysis;

builder.Services.AddRuntimeLens(options =>
{
    options.Alerting.Enabled = true;
    options.Alerting.EvaluationInterval = TimeSpan.FromSeconds(15);
    options.Alerting.DefaultCooldown = TimeSpan.FromMinutes(1);
    options.Alerting.ErrorRateThresholdPercent = 5.0;
    options.Alerting.P95LatencyThresholdMs = 800;
    options.Alerting.CpuThresholdPercent = 85;
    options.Alerting.ProcessMemoryThresholdMb = 1024;
    options.Alerting.SlowSqlThresholdMs = 300;
    options.Alerting.SlowRedisThresholdMs = 100;

    // Global anti-spam repeat cooldown (minutes between duplicate notifications for the same alert & service; 0 = disabled)
    options.Alerting.Notifications.DefaultCooldownMinutes = 15;

    // Multi-channel configuration (add as many Email, Webhook, and Telegram channels as needed)
    options.Alerting.Notifications.Channels.Add(new AlertNotificationChannel
    {
        Id = "sre-email",
        Name = "SRE On-Call Email",
        Type = NotificationChannelType.Email,
        Enabled = true,
        MinimumSeverity = AlertSeverity.Warning,
        CooldownMinutes = null, // inherit DefaultCooldownMinutes (15m)
        Email = new EmailNotificationSettings
        {
            Host = "smtp.office365.com",
            Port = 587, // Explicit STARTTLS recommended (.NET SmtpClient does not use Implicit SSL on port 465)
            UseSsl = true,
            Username = "alerts@company.com",
            Password = builder.Configuration["RuntimeLens:SmtpPassword"]!,
            FromAddress = "alerts@company.com",
            FromName = "RuntimeLens Alerts",
            Recipients = "oncall@company.com, sre@company.com",
            SubjectPrefix = "[Prod]",
            DashboardBaseUrl = "https://obs.internal.company/runtimelens"
        }
    });

    options.Alerting.Notifications.Channels.Add(new AlertNotificationChannel
    {
        Id = "teams-critical",
        Name = "Critical Teams Workflow",
        Type = NotificationChannelType.Webhook,
        Enabled = true,
        MinimumSeverity = AlertSeverity.Critical,
        CooldownMinutes = 5, // custom 5-minute repeat cooldown
        ServiceFilter = new List<string> { "OrdersApi", "PaymentsApi" },
        Webhook = new WebhookNotificationSettings
        {
            Url = builder.Configuration["RuntimeLens:TeamsWorkflowUrl"]!,
            HttpMethod = "POST",
            AuthType = "None",
            TimeoutSeconds = 10
            // Leave CustomPayloadTemplate empty for standard JSON, or select Slack / MS Teams Workflows / Discord presets in Dashboard UI
        }
    });

    options.Alerting.Notifications.Channels.Add(new AlertNotificationChannel
    {
        Id = "ops-telegram",
        Name = "Ops Telegram Group",
        Type = NotificationChannelType.Telegram,
        Enabled = true,
        MinimumSeverity = AlertSeverity.Warning,
        Telegram = new TelegramNotificationSettings
        {
            BotToken = builder.Configuration["RuntimeLens:TelegramBotToken"]!,
            ChatId = "-1001234567890",
            MessageThreadId = null, // optional forum topic ID
            DisableNotification = false,
            DashboardBaseUrl = "https://obs.internal.company/runtimelens"
        }
    });
});

// Optional: register additional custom INotificationProvider implementations
builder.Services.AddSingleton<INotificationProvider>(
    new WebhookNotificationProvider("https://hooks.example.com/custom"));
```

> Legacy single-channel properties (`options.Alerting.Notifications.Email`, `.Webhook`, `.Telegram`) remain supported for backward compatibility and are automatically promoted into `Channels` if `Channels` is empty.
