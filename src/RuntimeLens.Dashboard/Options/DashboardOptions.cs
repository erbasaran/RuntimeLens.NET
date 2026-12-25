namespace RuntimeLens.Dashboard.Options;

/// <summary>
/// Dashboard authentication, signed session, and self-hosted ALTCHA verification options.
/// </summary>
public sealed class DashboardAuthenticationOptions
{
    public bool Enabled { get; set; } = false;
    public string Username { get; set; } = "admin";
    public string Password { get; set; } = "password";

    /// <summary>
    /// Lifetime in hours of signed HttpOnly dashboard login sessions when persistent user management is active. Default: 12 hours.
    /// </summary>
    public int SessionTimeoutHours { get; set; } = 12;

    /// <summary>
    /// Optional secret key used to sign session cookies and ALTCHA Proof-of-Work challenges.
    /// When omitted, sessions are protected with ASP.NET Core Data Protection and stay valid across restarts as long as its keys are kept.
    /// Configure a key (at least 32 characters) when several servers without shared Data Protection keys serve the dashboard.
    /// </summary>
    public string? SessionSigningKey { get; set; }

    /// <summary>
    /// Requires self-hosted ALTCHA SHA-256 Proof-of-Work verification on the interactive login form (default: true).
    /// </summary>
    public bool RequireAltcha { get; set; } = true;

    /// <summary>
    /// Maximum search ceiling for ALTCHA SHA-256 Proof-of-Work difficulty.
    /// Clamped between 5,000 and 1,000,000. Default: 85,000.
    /// </summary>
    public int AltchaMaxNumber { get; set; } = 85_000;

    /// <summary>
    /// Per-IP requests-per-minute rate limit for POST /api/auth/login attempts. Default: 15.
    /// </summary>
    public int LoginRateLimitPerMinute { get; set; } = 15;

    /// <summary>
    /// Per-IP requests-per-minute rate limit for GET /api/auth/altcha challenge requests. Default: 30.
    /// </summary>
    public int AltchaRateLimitPerMinute { get; set; } = 30;
}

/// <summary>
/// Enterprise access control, ASP.NET Core authorization policy, RBAC roles, CSRF, and rate-limit options.
/// </summary>
public sealed class DashboardAccessOptions
{
    /// <summary>
    /// Allows anonymous access to the dashboard in Development environment (default: true).
    /// </summary>
    public bool AllowAnonymousInDevelopment { get; set; } = true;

    /// <summary>
    /// Allows anonymous access in non-Development environments (default: false for production safety).
    /// </summary>
    public bool AllowAnonymousInProduction { get; set; } = false;

    /// <summary>
    /// Optional ASP.NET Core Authorization Policy name evaluated via IAuthorizationService.
    /// </summary>
    public string? AuthorizationPolicy { get; set; }

    /// <summary>
    /// Roles permitted read-only access (Overview, Logs, Traces, Metrics, Dashboards, Alerts).
    /// </summary>
    public HashSet<string> ViewerRoles { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Roles permitted operational actions (acknowledging alerts, exporting data).
    /// </summary>
    public HashSet<string> OperatorRoles { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Roles permitted administrative actions (creating/editing/deleting dashboards, clearing telemetry).
    /// </summary>
    public HashSet<string> AdminRoles { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Requires the custom X-RuntimeLens-CSRF header on mutating POST/PUT/DELETE dashboard API calls (default: true).
    /// </summary>
    public bool RequireCsrfHeader { get; set; } = true;

    /// <summary>
    /// Per-client requests-per-minute ceiling for expensive dashboard endpoints (exports, clears, queries). Default: 180.
    /// </summary>
    public int RateLimitRequestsPerMinute { get; set; } = 180;
}

/// <summary>
/// Security and performance controls for read-only public dashboard sharing links.
/// </summary>
public sealed class PublicDashboardOptions
{
    /// <summary>
    /// Master switch permitting individual dashboards to be published via unguessable read-only share tokens. Default: true.
    /// Set to false to disable all public dashboard routes globally.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Strict per-IP requests-per-minute limit for unauthenticated public dashboard routes. Default: 60.
    /// </summary>
    public int RateLimitRequestsPerMinute { get; set; } = 60;

    /// <summary>
    /// Server-side micro-cache TTL in seconds for public widget responses to absorb traffic spikes and prevent DoS.
    /// Clamped between 5 and 300 seconds. Default: 15s.
    /// </summary>
    public int CacheDurationSeconds { get; set; } = 15;

    /// <summary>
    /// Hard server-side upper ceiling on time windows selectable on any public dashboard (e.g. "1h", "6h", "24h", "7d").
    /// Default: "7d".
    /// </summary>
    public string MaxAllowedTimeRange { get; set; } = "7d";

    /// <summary>
    /// When false (default), public dashboard responses send X-Frame-Options: DENY and CSP frame-ancestors 'none'.
    /// </summary>
    public bool AllowIframeEmbedding { get; set; } = false;
}

/// <summary>
/// RuntimeLens Dashboard configuration options.
/// </summary>
public sealed class DashboardOptions
{
    public string RoutePrefix { get; set; } = "/runtimelens";

    /// <summary>
    /// Languages offered to users, in the order of the menu: <c>en</c>, <c>tr</c>, <c>de</c>, <c>fr</c>, and <c>ar</c>. All of them are
    /// offered when nothing is set. With a single language, the dashboard uses it and hides the language menu.
    /// </summary>
    /// <example><code>dashboard.Languages = ["tr", "en"];</code></example>
    public IList<string> Languages { get; set; } = new List<string>();

    /// <summary>
    /// Language shown until a user selects another one. By default, and when it is not part of <see cref="Languages"/>, the first
    /// offered language is used.
    /// </summary>
    public string? DefaultLanguage { get; set; }

    /// <summary>
    /// Initial default theme for the dashboard UI ("dark" or "light"). Defaults to "dark".
    /// </summary>
    public string DefaultTheme { get; set; } = "dark";

    /// <summary>
    /// Default time window applied when opening the dashboard (e.g. "5m", "15m", "30m", "1h", "6h", "24h", "7d", "all").
    /// Defaults to "15m" (last 15 minutes).
    /// </summary>
    public string DefaultTimeRange { get; set; } = "15m";

    /// <summary>
    /// If true (default), trace timestamps in the UI are formatted in UTC time. If false, timestamps use local browser time.
    /// </summary>
    public bool UseUtcTimestamp { get; set; } = true;

    public DashboardAuthenticationOptions Authentication { get; } = new();
    public DashboardAccessOptions Access { get; } = new();
    public PublicDashboardOptions PublicDashboards { get; } = new();
}
