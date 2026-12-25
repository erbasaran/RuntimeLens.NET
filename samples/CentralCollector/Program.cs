using System.Globalization;
using CentralCollector;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using RuntimeLens;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.AspNetCore.Extensions;
using RuntimeLens.AspNetCore.Ingestion;
using RuntimeLens.Dashboard.Extensions;
using RuntimeLens.Storage.SQLite;

// Built-in zero-dependency container health probe: `dotnet CentralCollector.dll --healthcheck`
if (args.Contains("--healthcheck", StringComparer.OrdinalIgnoreCase))
{
    var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")?.Split(';').FirstOrDefault()?.Trim();
    var targetPort = string.IsNullOrWhiteSpace(port) ? "8080" : port;
    using var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    try
    {
        using var resp = await hc.GetAsync($"http://127.0.0.1:{targetPort}/healthz").ConfigureAwait(false);
        return resp.IsSuccessStatusCode ? 0 : 1;
    }
    catch
    {
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration.GetSection("RuntimeLens");

static string GetStr(IConfiguration section, string key, string fallback)
{
    var val = section[key];
    return string.IsNullOrWhiteSpace(val) ? fallback : val.Trim();
}

static bool GetBool(IConfiguration section, string key, bool fallback)
    => bool.TryParse(section[key], out var b) ? b : fallback;

static int GetInt(IConfiguration section, string key, int fallback)
    => int.TryParse(section[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : fallback;

static double GetDouble(IConfiguration section, string key, double fallback)
    => double.TryParse(section[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : fallback;

static AlertSeverity GetSeverity(IConfiguration section, string key, AlertSeverity fallback)
    => Enum.TryParse<AlertSeverity>(section[key], ignoreCase: true, out var s) ? s : fallback;

var serviceName = GetStr(cfg, "ServiceName", "RuntimeLens-Hub");
var dataPath = GetStr(cfg, "DataPath", "data/runtimelens.db");
var dashboardPrefix = GetStr(cfg, "DashboardPrefix", "/runtimelens");
var languages = GetStr(cfg, "Languages", string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries); // Empty: all languages
var defaultLanguage = cfg["DefaultLanguage"];
var defaultTheme = GetStr(cfg, "DefaultTheme", "dark");
var defaultTimeRange = GetStr(cfg, "DefaultTimeRange", "15m");

var authEnabled = GetBool(cfg, "AuthEnabled", true);
var adminUsername = GetStr(cfg, "AdminUsername", "admin");
var adminPassword = GetStr(cfg, "AdminPassword", string.Empty);
var sessionSigningKey = cfg["SessionSigningKey"];
var requireAltcha = GetBool(cfg, "RequireAltcha", true);
var sessionTimeoutHours = Math.Clamp(GetInt(cfg, "SessionTimeoutHours", 12), 1, 720);
var loginRateLimit = Math.Clamp(GetInt(cfg, "LoginRateLimitPerMinute", 15), 3, 600);
var altchaRateLimit = Math.Clamp(GetInt(cfg, "AltchaRateLimitPerMinute", 30), 5, 600);

var ingestRoute = GetStr(cfg, "IngestRoute", "/runtimelens/ingest");
var ingestApiKey = GetStr(cfg, "IngestApiKey", string.Empty);
var ingestMaxPayloadMb = Math.Clamp(GetInt(cfg, "IngestMaxPayloadMb", 4), 1, 32);

var retentionDays = Math.Max(0, GetInt(cfg, "RetentionDays", 30));
var maxDiskGb = Math.Max(0.0, GetDouble(cfg, "MaxDiskGb", 5.0));
var queueCapacity = Math.Clamp(GetInt(cfg, "QueueCapacity", 25_000), 1000, 500_000);
var batchSize = Math.Clamp(GetInt(cfg, "BatchSize", 256), 32, 4096);
var publicDashboardsEnabled = GetBool(cfg, "PublicDashboardsEnabled", true);

var trustedProxies = GetStr(cfg, "TrustedProxies", string.Empty);

// appsettings.Development.json has sample credentials for a first look. Everywhere else the operator has to choose them.
if (!builder.Environment.IsDevelopment())
{
    var problems = CollectorSecurity.FindProblems(authEnabled, adminPassword, sessionSigningKey, ingestApiKey);
    if (problems.Count > 0)
    {
        Console.Error.WriteLine("RuntimeLens Central Collector cannot start:" + string.Concat(problems.Select(p => Environment.NewLine + "  - " + p)));
        return 1;
    }
}

builder.Services.Configure<ForwardedHeadersOptions>(opts => CollectorSecurity.TrustProxies(opts, trustedProxies));

builder.Services.AddRuntimeLens(options =>
{
    options.ServiceName = serviceName;
    options.Environment = builder.Environment.EnvironmentName;
    options.EnableDashboard = true;
    options.EnableRuntimeMetrics = true;

    options.Pipeline.QueueCapacity = queueCapacity;
    options.Pipeline.BatchSize = batchSize;
    options.Pipeline.FlushIntervalMs = 500;

    if (retentionDays > 0)
        options.Retention.KeepForDays(retentionDays);
    else
        options.Retention.UnlimitedTime();

    if (maxDiskGb > 0)
        options.Retention.MaxDiskSizeGb(maxDiskGb);
    else
        options.Retention.UnlimitedDisk();

    options.Filters.IgnorePath("/healthz");

    // Optional initial notification channel defaults (also editable live from Dashboard -> Alerts -> Notification Channels)
    var smtp = cfg.GetSection("Smtp");
    options.Alerting.Notifications.Email.Enabled = GetBool(smtp, "Enabled", false);
    options.Alerting.Notifications.Email.Host = GetStr(smtp, "Host", string.Empty);
    options.Alerting.Notifications.Email.Port = GetInt(smtp, "Port", 587);
    options.Alerting.Notifications.Email.UseSsl = GetBool(smtp, "UseSsl", true);
    options.Alerting.Notifications.Email.Username = GetStr(smtp, "Username", string.Empty);
    options.Alerting.Notifications.Email.Password = smtp["Password"] ?? string.Empty;
    options.Alerting.Notifications.Email.FromAddress = GetStr(smtp, "FromAddress", string.Empty);
    options.Alerting.Notifications.Email.FromName = GetStr(smtp, "FromName", "RuntimeLens Alerts");
    options.Alerting.Notifications.Email.Recipients = GetStr(smtp, "Recipients", string.Empty);
    options.Alerting.Notifications.Email.SubjectPrefix = GetStr(smtp, "SubjectPrefix", "[RuntimeLens]");
    options.Alerting.Notifications.Email.DashboardBaseUrl = GetStr(smtp, "DashboardBaseUrl", string.Empty);
    options.Alerting.Notifications.Email.MinimumSeverity = GetSeverity(smtp, "MinimumSeverity", AlertSeverity.Warning);

    var webhook = cfg.GetSection("Webhook");
    options.Alerting.Notifications.Webhook.Enabled = GetBool(webhook, "Enabled", false);
    options.Alerting.Notifications.Webhook.Url = GetStr(webhook, "Url", string.Empty);
    options.Alerting.Notifications.Webhook.HttpMethod = GetStr(webhook, "HttpMethod", "POST");
    options.Alerting.Notifications.Webhook.AuthType = GetStr(webhook, "AuthType", "None");
    options.Alerting.Notifications.Webhook.AuthHeaderName = GetStr(webhook, "AuthHeaderName", "X-API-Key");
    options.Alerting.Notifications.Webhook.AuthToken = webhook["AuthToken"] ?? string.Empty;
    options.Alerting.Notifications.Webhook.TimeoutSeconds = GetInt(webhook, "TimeoutSeconds", 10);
    options.Alerting.Notifications.Webhook.MinimumSeverity = GetSeverity(webhook, "MinimumSeverity", AlertSeverity.Warning);

    var telegram = cfg.GetSection("Telegram");
    options.Alerting.Notifications.Telegram.Enabled = GetBool(telegram, "Enabled", false);
    options.Alerting.Notifications.Telegram.BotToken = telegram["BotToken"] ?? string.Empty;
    options.Alerting.Notifications.Telegram.ChatId = GetStr(telegram, "ChatId", string.Empty);
    options.Alerting.Notifications.Telegram.DisableNotification = GetBool(telegram, "DisableNotification", false);
    options.Alerting.Notifications.Telegram.DashboardBaseUrl = GetStr(telegram, "DashboardBaseUrl", string.Empty);
    options.Alerting.Notifications.Telegram.MinimumSeverity = GetSeverity(telegram, "MinimumSeverity", AlertSeverity.Warning);
});

builder.Services.AddRuntimeLensSqliteStorage(sqlite =>
{
    sqlite.FilePath = dataPath;
    sqlite.EnableWalMode = true;
    sqlite.EnableTimePartitioning = true;
    sqlite.EnablePayloadCompression = true;
    sqlite.CacheSizeKb = 16_384;
    sqlite.MmapSizeBytes = 128L * 1024 * 1024;
    sqlite.MaxDiskBytes = null; // Inherit single source of truth from RetentionOptions
});

// Keys next to the telemetry survive a new container, so users stay signed in after an update.
if (authEnabled && string.IsNullOrWhiteSpace(sessionSigningKey))
{
    var dataDirectory = Path.GetDirectoryName(Path.GetFullPath(dataPath))!;
    builder.Services.AddDataProtection()
        .SetApplicationName("RuntimeLens.CentralCollector")
        .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "keys")));
}

builder.Services.AddRuntimeLensDashboard(dashboard =>
{
    dashboard.RoutePrefix = dashboardPrefix;
    dashboard.Languages = languages;
    dashboard.DefaultLanguage = defaultLanguage;
    dashboard.DefaultTheme = defaultTheme;
    dashboard.DefaultTimeRange = defaultTimeRange;
    dashboard.UseUtcTimestamp = true;

    dashboard.Authentication.Enabled = authEnabled;
    dashboard.Authentication.Username = adminUsername;
    dashboard.Authentication.Password = adminPassword;
    dashboard.Authentication.SessionTimeoutHours = sessionTimeoutHours;
    dashboard.Authentication.SessionSigningKey = sessionSigningKey;
    dashboard.Authentication.RequireAltcha = requireAltcha;
    dashboard.Authentication.LoginRateLimitPerMinute = loginRateLimit;
    dashboard.Authentication.AltchaRateLimitPerMinute = altchaRateLimit;

    dashboard.Access.AllowAnonymousInDevelopment = !authEnabled;
    dashboard.Access.AllowAnonymousInProduction = !authEnabled;
    dashboard.Access.RequireCsrfHeader = true;

    dashboard.PublicDashboards.Enabled = publicDashboardsEnabled;
});

var app = builder.Build();

app.UseForwardedHeaders();

if (!authEnabled)
{
    app.Logger.LogWarning("The dashboard is open to everyone who can reach this server because RuntimeLens__AuthEnabled is false.");
}

// A header that is still present was not accepted by the middleware above.
var untrustedProxyReported = 0;
app.Use((context, next) =>
{
    if (Volatile.Read(ref untrustedProxyReported) == 0
        && context.Request.Headers.ContainsKey("X-Forwarded-For")
        && !context.Request.Headers.ContainsKey("X-Original-For")
        && Interlocked.Exchange(ref untrustedProxyReported, 1) == 0)
    {
        app.Logger.LogWarning(
            "Forwarded headers from {RemoteIp} are ignored. If this is your reverse proxy, add its address or network to RuntimeLens__TrustedProxies.",
            context.Connection.RemoteIpAddress);
    }

    return next(context);
});

app.MapGet("/", () => Results.Redirect(dashboardPrefix));
// Tells whether the process works. A full disk is reported as "degraded" with status 200, because a restart would not help.
app.MapGet("/healthz", (IRuntimeLens engine) => Results.Ok(new
{
    status = (engine as RuntimeLensEngine)?.LastStorageError is null ? "healthy" : "degraded",
    service = serviceName,
    storage = "SQLite",
    utc = DateTime.UtcNow
}));

app.UseRuntimeLensDashboard();

app.MapRuntimeLensIngestion(ingest =>
{
    ingest.RoutePath = ingestRoute;
    ingest.ApiKeyHeaderName = "X-RuntimeLens-ApiKey";
    ingest.ApiKey = ingestApiKey;
    ingest.MaxPayloadBytes = ingestMaxPayloadMb * 1024L * 1024L;
});

app.Run();
return 0;

public partial class Program { }
