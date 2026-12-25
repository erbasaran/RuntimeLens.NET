# Configuration Reference

Every option has a default that works in production; `builder.Services.AddRuntimeLens()` without any configuration is a valid setup. Options are set in C# delegates or bound from `appsettings.json`. Invalid values are rejected when the application starts.

| Section | Use it to |
|---|---|
| [Core options](#core-options-runtimelensoptions) | name the service, switch features on or off, sample, filter, size the pipeline |
| [Automatic instrumentation](#automatic-instrumentation) | see which client libraries are recorded and what the others need |
| [Storage providers](#storage-providers) | choose between memory, files, SQLite, PostgreSQL, SQL Server, and Oracle |
| [Data retention](#data-retention-retentionoptions) | limit telemetry by age and disk space |
| [Central collector](#sending-telemetry-to-a-central-collector) | combine several services in one dashboard and topology map |
| [Dashboard](#dashboard-options-dashboardoptions) | set the route, language, sign-in, and access rules |
| [Masking](#sensitive-data-masking-maskingoptions) | keep secrets out of the telemetry |
| [Alerting](#alerting--multi-channel-notifications-alertingoptions) | define thresholds and notification channels |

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
    options.EnableMessagingTracking = true; // RabbitMQ, Kafka, Azure Service Bus, MassTransit, ...
    options.EnableMemoryTracking = true;
    options.EnableGcTracking = true;

    // Head sampling (0.0 to 1.0; default 1.0 = 100%). Logs are kept independently of the sampling decision.
    options.Sampling.Rate = 1.0;

    // Lowest severity captured from ILogger, applied after the logging filters of the host (default: Trace)
    options.MinimumLogSeverity = LogSeverity.Information;

    // Noise filtering
    options.Filters.SlowRequestThresholdMs = 500;
    options.Filters.TrackDashboardRequests = false;
    options.Filters.IgnoreNamespace("Microsoft");
    options.Filters.IgnorePath("/health");
    options.Filters.IgnorePath("/metrics");

    // Bounded async pipeline (see below)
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

### How the pipeline behaves

Requests only put finished telemetry into a bounded queue. One background worker masks, aggregates, and stores it.

| Situation | Behavior |
|---|---|
| Normal traffic | Items are collected for up to `FlushIntervalMs` or until `BatchSize` items are waiting. A pause of 250 ms in the traffic ends the batch, so single requests show up at once. |
| Load peak | A backlog is written in larger batches of up to 32 × `BatchSize`, which storage handles several times faster. |
| Storage slower than the traffic for a long time | The queue fills up and `DropPolicy` discards telemetry. Requests are never delayed. The number of dropped items is shown in the dashboard under **Settings**. |
| Storage temporarily unavailable | The batch is repeated with increasing pauses while new items wait in the queue. |

For sustained high traffic, start with `options.UseHighVolumePreset(retentionDays: 30, maxDiskGb: 20)` and see [Benchmarks](BENCHMARKS.md) for the measured limits.

---

## Automatic Instrumentation

`AddRuntimeLens()` records the following libraries without further packages or code. They appear in traces, under **Dependencies**, and on the **Topology** map.

| Area | Recorded automatically | Needs one more line |
|---|---|---|
| HTTP | ASP.NET Core requests, `HttpClient`, gRPC client | – |
| Relational databases | SQL Server (Microsoft.Data.SqlClient, System.Data.SqlClient), PostgreSQL (Npgsql), MySQL and MariaDB (MySqlConnector, MySql.Data), Oracle (ODP.NET Core) | Entity Framework Core: `RuntimeLens.Integrations.EntityFrameworkCore` · providers without diagnostics such as SQLite: [`connection.WithRuntimeLens(...)`](#other-adonet-providers) |
| NoSQL and search | MongoDB, Cosmos DB, Cassandra, Couchbase, Elasticsearch, OpenSearch | – |
| Cache | – | Redis: `RuntimeLens.Integrations.Redis` |
| Messaging | RabbitMQ (client 7 or later), MassTransit, NServiceBus, Wolverine, Rebus, KafkaFlow, Azure Service Bus, Azure Event Hubs, NATS | Kafka (Confluent.Kafka): `RuntimeLens.Integrations.Kafka` · any other broker: [`StartConsumerScope(...)`](#other-message-brokers) |

Libraries are observed through the `ActivitySource` they publish themselves. Some only do so in recent versions, after a setting, or with an additional package of the vendor, for example MongoDB.Driver, Azure Cosmos DB, and the Cassandra driver.

```csharp
builder.Services.AddRuntimeLens(options =>
{
    options.Instrumentation.TrackActivitySource("MyCompany.Billing"); // your own ActivitySource; a trailing * matches any suffix
    options.Instrumentation.IgnoreActivitySource("NATS.Net");         // stop recording a built-in source
});
```

### Other ADO.NET providers

Wrap the connection. Everything executed through it, including Dapper, is recorded with masked SQL:

```csharp
using RuntimeLens.Data;

builder.Services.AddScoped<DbConnection>(sp =>
    new SqliteConnection(connectionString).WithRuntimeLens(sp.GetRequiredService<IRuntimeLens>()));
```

### Other message brokers

`StartConsumerScope` opens the entry span of a consumed message and continues the trace of its producer:

```csharp
using var scope = runtimeLens.StartConsumerScope("ibmmq", "ORDERS.IN", traceParent: message.GetStringProperty("traceparent"));
await handler.HandleAsync(message);
```

---

## Storage Providers

| Provider | Package | Choose it for |
|---|---|---|
| [In-memory](#1-in-memory-default) | included | development, short-lived containers |
| [JSON Lines](#2-json-lines-built-in-file-persistence) | included | small services, files that other tools read |
| [SQLite](#3-embedded-sqlite-runtimelensstoragesqlite--recommended-for-a-single-instance) | `RuntimeLens.Storage.SQLite` | one instance or a central collector, no database server |
| [PostgreSQL, SQL Server, Oracle](#4-database-servers-postgresql-sql-server-and-oracle) | `RuntimeLens.Storage.PostgreSql`, `.SqlServer`, `.Oracle` | several instances that share one store, existing backup and operations |

Everything except the in-memory store also keeps users, audit log, dashboards, and notification channels.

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

### 3. Embedded SQLite (`RuntimeLens.Storage.SQLite` — Recommended for a Single Instance)

One database file per day (`<name>.yyyy-MM-dd.db`), compressed payloads, and pre-aggregated rollups, so that dashboards over weeks or months never read individual spans. Expired days are removed by deleting a file:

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

### 4. Database Servers (PostgreSQL, SQL Server, and Oracle)

```csharp
builder.Services.AddRuntimeLensPostgreSqlStorage(builder.Configuration.GetConnectionString("Telemetry")!); // PostgreSQL 12 or later
builder.Services.AddRuntimeLensSqlServerStorage(builder.Configuration.GetConnectionString("Telemetry")!);  // SQL Server 2016 or later, Azure SQL
builder.Services.AddRuntimeLensOracleStorage(builder.Configuration.GetConnectionString("Telemetry")!);     // Oracle Database 12.2 or later
```

Register exactly one of them. The providers share these options:

```csharp
builder.Services.AddRuntimeLensPostgreSqlStorage(storage =>
{
    storage.ConnectionString = builder.Configuration.GetConnectionString("Telemetry")!;
    storage.Schema = "observability";        // default: the schema of the login
    storage.TablePrefix = "rl_";             // default
    storage.AutoCreateSchema = true;         // default; creates missing tables on first use
    storage.EnablePayloadCompression = true; // default
    storage.CommandTimeoutSeconds = 30;      // default
});
```

- **Restricted logins**: set `AutoCreateSchema = false` and deploy the script returned by `new PostgreSqlStorageProvider(options).GetSchemaScript()`. The other two providers have the same method.
- **Several instances** can share one database. Each row carries service, environment, and instance.
- **Telemetry database unavailable**: requests are not affected. Batches are repeated, then dropped when the queue is full.
- RuntimeLens never records its own queries, even if the application uses the same database server.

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

## Sending Telemetry to a Central Collector

```csharp
builder.Services.AddRuntimeLens(options =>
{
    options.ServiceName = "OrdersApi";
    options.SendToCollector("https://observability.internal/runtimelens/ingest", builder.Configuration["RuntimeLens:IngestApiKey"]!);

    options.Collector.Compress = true;         // default
    options.Collector.Timeout = TimeSpan.FromSeconds(15);  // default
    options.Collector.MaxQueuedBatches = 200;  // default; batches kept in memory while the collector is unavailable
});
```

The service keeps its local storage and dashboard and sends a masked copy of its telemetry from a separate worker. See the [Central Collector Guide](CENTRAL_COLLECTOR.md).

---

## Dashboard Options (`DashboardOptions`)

```csharp
builder.Services.AddRuntimeLensDashboard(dashboard =>
{
    dashboard.RoutePrefix = "/runtimelens";
    // dashboard.Languages = ["tr", "en"]; // optional, see "Languages" below
    dashboard.DefaultTheme = "dark";      // "dark" or "light"
    dashboard.DefaultTimeRange = "15m";   // "5m", "15m", "30m", "1h", "6h", "24h", "7d", "all"
    dashboard.UseUtcTimestamp = true;

    // Built-in Authentication:
    // - On InMemory storage: Classic Basic Auth (user management inactive)
    // - On persistent storage: Interactive Login + ALTCHA + Root Admin + Users/Roles/Service-Scope + Profile + Audit Log
    dashboard.Authentication.Enabled = true;
    dashboard.Authentication.Username = "admin"; // Seeded as immutable Root Admin on persistent storage
    dashboard.Authentication.Password = builder.Configuration["RuntimeLens:Password"]!;
    dashboard.Authentication.SessionTimeoutHours = 12;
    // Optional. Without a key, sessions are protected by ASP.NET Core Data Protection (see "Sessions" below).
    dashboard.Authentication.SessionSigningKey = builder.Configuration["RuntimeLens:SessionKey"];
    dashboard.Authentication.RequireAltcha = true;           // Self-hosted SHA-256 Proof-of-Work captcha (zero CDN, unbranded)
    dashboard.Authentication.AltchaMaxNumber = 85_000;
    dashboard.Authentication.LoginRateLimitPerMinute = 15;   // Per-IP limit of the sign-in page and of failed Basic sign-ins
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

### Password

`Authentication.Password` has no usable default outside the `Development` environment. Until you set one, nobody can sign in and the dashboard says why. The application itself is not affected.

### Languages

The dashboard is available in English (`en`), Turkish (`tr`), German (`de`), French (`fr`), and Arabic (`ar`, right to left). Without configuration users choose among all of them.

| Goal | Configuration |
|---|---|
| Offer some languages, in this order | `dashboard.Languages = ["tr", "en"];` |
| Use one language and hide the menu | `dashboard.Languages = ["tr"];` |
| Offer all, but start with a certain one | `dashboard.DefaultLanguage = "de";` |

- The first offered language is the default unless `DefaultLanguage` names another one of them.
- The setting applies to the sign-in page and to public dashboards as well. Users who had chosen a language that is no longer offered see the default.
- An unknown code stops the application at startup with a list of the valid ones.

From `appsettings.json`: `"RuntimeLens": { "Languages": ["tr", "en"] }` and

```csharp
dashboard.Languages = builder.Configuration.GetSection("RuntimeLens:Languages").Get<string[]>() ?? [];
```

### Sessions

Users stay signed in when the application restarts, as long as the key that protects the session cookies survives:

| Setup | What to do |
|---|---|
| One instance on a server | Nothing. ASP.NET Core Data Protection keeps its keys in the user profile of the service account. |
| Container | Set `SessionSigningKey`, or persist the Data Protection keys on a volume with `AddDataProtection().PersistKeysToFileSystem(...)`. |
| Several instances behind a load balancer | Set the same `SessionSigningKey` everywhere, or share the Data Protection key ring. |

Changing a password, deactivating a user, or changing their role takes effect immediately and ends the existing sessions of that password.

### Persistent User Management, Service Scope & Profile Behavior
- **Activation**: Automatically active only when persistent storage (`IRuntimeLensUserStore`, provided by JSON Lines, SQLite, PostgreSQL, SQL Server, and Oracle) **and** `Authentication.Enabled = true` are configured.
- **Roles**: `Viewer` (read-only), `Operator` (+ alert acknowledgement & JSON/CSV export), `Admin` (+ users, audit log, dashboards, public share links, notification channels, clear). The seeded `Root` admin is always active, always `Admin`, and always has access to all services.
- **Per-User Service Scope**: Non-root accounts can be granted **All Services** or restricted to **Selected Services** in **Users & Audit**. Restrictions are enforced server-side across all telemetry, trace inspector, compare, SSE log stream, widget queries, alerts, and exports (`403 Forbidden` on unauthorized service requests).
- **Administrators with selected services** manage only accounts and dashboards within their own services. Deleting telemetry, the audit log, and notification channels concern all services and require access to all of them.
- **Public dashboards** show only services that were permitted for the person who shared the dashboard.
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

- Masking runs on the background worker before anything is stored or sent to a collector, so it does not slow down requests.
- Expressions work the same with every server language. Each one may take up to one second per text; if it takes longer, the whole text is replaced, because it might contain a secret.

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
