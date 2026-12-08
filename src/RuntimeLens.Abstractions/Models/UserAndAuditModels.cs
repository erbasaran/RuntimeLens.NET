namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Simple, practical access roles for RuntimeLens dashboard users.
/// The first admin account is always marked <see cref="DashboardUser.IsRoot"/> with irrevocable Admin privileges.
/// </summary>
public enum DashboardUserRole
{
    /// <summary>Read-only access to dashboards, traces, logs, metrics, and alerts.</summary>
    Viewer = 0,

    /// <summary>Viewer access plus operational actions (acknowledging alerts, exporting JSON/CSV).</summary>
    Operator = 1,

    /// <summary>Full administrative access (dashboards, public links, telemetry clear, users, audit log).</summary>
    Admin = 2
}

/// <summary>
/// Persistent dashboard user record stored only in durable storage providers (SQLite / JSONL).
/// Never stores plaintext passwords; stores PBKDF2-HMAC-SHA256 hash and per-user random salt.
/// </summary>
public sealed class DashboardUser
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Username { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string PasswordSalt { get; set; } = string.Empty;
    public DashboardUserRole Role { get; set; } = DashboardUserRole.Viewer;
    public bool IsRoot { get; set; }
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// When true (default, always true for Root), the user can access telemetry for all services.
    /// When false, access is restricted to services listed in <see cref="AllowedServices"/>.
    /// </summary>
    public bool AllServicesAccess { get; set; } = true;

    /// <summary>
    /// Explicit service allow-list enforced when <see cref="AllServicesAccess"/> is false.
    /// </summary>
    public List<string> AllowedServices { get; set; } = new();

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastLoginAtUtc { get; set; }
}

/// <summary>
/// Structured audit trail entry recording who performed what action inside RuntimeLens Dashboard.
/// </summary>
public sealed class DashboardAuditEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string Username { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public bool Success { get; set; } = true;
}

/// <summary>
/// Query and pagination parameters for inspecting the dashboard user audit trail.
/// </summary>
public sealed class AuditQueryOptions
{
    public string Query { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public DateTime? FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}
