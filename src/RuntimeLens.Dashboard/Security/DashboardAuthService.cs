using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Dashboard.Options;
using RuntimeLens.Security;

namespace RuntimeLens.Dashboard.Security;

/// <summary>
/// Manages persistent dashboard users, automatic Root Admin seeding, PBKDF2 authentication,
/// protected HttpOnly sessions, ALTCHA PoW verification, auth rate limiting, and user audit logging.
/// Automatically activates ONLY when BOTH persistent storage (<see cref="IRuntimeLensUserStore"/>)
/// and <see cref="DashboardAuthenticationOptions.Enabled"/> are enabled.
/// </summary>
public sealed class DashboardAuthService : IDisposable
{
    public const string SessionCookieName = "RuntimeLens.Session";
    public const string UserIdClaimType = "runtimelens:uid";
    public const string IsRootClaimType = "runtimelens:root";
    public const string DisplayNameClaimType = "runtimelens:display_name";
    public const string AllServicesClaimType = "runtimelens:all_services";
    public const string AllowedServicesClaimType = "runtimelens:services";
    public const string RequireLoginItemKey = "RuntimeLens.RequireLogin";

    /// <summary>Holds <c>false</c> when the signed-in account may not administer the dashboard.</summary>
    internal const string IsAdministratorItemKey = "RuntimeLens.IsAdministrator";

    /// <summary>Default of <see cref="DashboardAuthenticationOptions.Password"/>. It is public and only accepted during development.</summary>
    internal const string DefaultPassword = "password";

    private const int MaxVerifiedCredentials = 1000;
    private static readonly TimeSpan VerifiedCredentialLifetime = TimeSpan.FromMinutes(5);

    /// <summary>Clients with Basic authentication sign in with every request, which should not write to the store every time.</summary>
    private static readonly TimeSpan LastLoginPrecision = TimeSpan.FromMinutes(1);

    private const string DummySalt = "AAAAAAAAAAAAAAAAAAAAAA==";
    private static readonly string DummyHash = PasswordHasher.HashPassword("runtimelens-timing-guard").HashBase64;

    private sealed class SessionTokenPayload
    {
        [JsonPropertyName("uid")]
        public string Uid { get; set; } = string.Empty;

        [JsonPropertyName("u")]
        public string Username { get; set; } = string.Empty;

        [JsonPropertyName("d")]
        public string DisplayName { get; set; } = string.Empty;

        [JsonPropertyName("r")]
        public string Role { get; set; } = nameof(DashboardUserRole.Viewer);

        [JsonPropertyName("root")]
        public bool IsRoot { get; set; }

        [JsonPropertyName("st")]
        public string Stamp { get; set; } = string.Empty;

        [JsonPropertyName("iat")]
        public long IssuedAtUnix { get; set; }

        [JsonPropertyName("exp")]
        public long ExpiresAtUnix { get; set; }
    }

    private readonly DashboardOptions _options;
    private readonly IRuntimeLensUserStore? _userStore;
    private readonly SessionTokenProtector _sessionTokens;
    private readonly SemaphoreSlim _seedGate = new(1, 1);
    private readonly SemaphoreSlim _userGate = new(1, 1);
    private readonly byte[] _credentialKey = RandomNumberGenerator.GetBytes(32);
    private readonly ConcurrentDictionary<string, DateTime> _verifiedCredentials = new(StringComparer.Ordinal);
    private readonly bool _isDevelopment;
    private readonly ILogger _logger;
    private volatile bool _rootSeeded;
    private volatile bool _isLocked;

    public AltchaService Altcha { get; }
    public DashboardRateLimiter LoginRateLimiter { get; }
    public DashboardRateLimiter AltchaRateLimiter { get; }

    /// <summary>Counts failed Basic authentication separately, so that a script with an old password does not block the login form.</summary>
    internal DashboardRateLimiter BasicFailureLimiter { get; }

    /// <summary>True when nobody can sign in, because the application runs in production and still uses the public default password.</summary>
    internal bool IsLocked => _isLocked;

    /// <summary>Whether the configured password is the public default although the application is not in development.</summary>
    internal static bool UsesDefaultPassword(DashboardAuthenticationOptions options, IHostEnvironment? environment)
        => environment?.IsDevelopment() == false && (string.IsNullOrEmpty(options.Password) || options.Password == DefaultPassword);

    /// <summary>
    /// True ONLY when persistent storage (<see cref="IRuntimeLensUserStore"/>) is active
    /// AND <see cref="DashboardAuthenticationOptions.Enabled"/> is true.
    /// </summary>
    public bool IsUserManagementActive => _options.Authentication.Enabled && _userStore != null;

    public IRuntimeLensUserStore? UserStore => _userStore;

    public DashboardAuthService(
        IOptions<DashboardOptions> options,
        IRuntimeLensStore? store = null,
        IRuntimeLens? engine = null,
        IDataProtectionProvider? dataProtection = null,
        IHostEnvironment? environment = null,
        ILogger<DashboardAuthService>? logger = null)
    {
        _options = options?.Value ?? new DashboardOptions();
        _isDevelopment = environment?.IsDevelopment() ?? true;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        var resolvedStore = store ?? (engine as RuntimeLensEngine)?.Store;
        _userStore = resolvedStore as IRuntimeLensUserStore;

        var configuredKey = string.IsNullOrWhiteSpace(_options.Authentication.SessionSigningKey)
            ? null
            : SHA256.HashData(Encoding.UTF8.GetBytes(_options.Authentication.SessionSigningKey));

        _sessionTokens = new SessionTokenProtector(configuredKey is null ? null : DeriveSubKey(configuredKey, "runtimelens-session-v1"), dataProtection);

        // Challenges live for minutes only, so their key may change with a restart.
        var altchaKey = DeriveSubKey(configuredKey ?? RandomNumberGenerator.GetBytes(32), "runtimelens-altcha-v1");

        Altcha = new AltchaService(altchaKey, _options.Authentication.AltchaMaxNumber);
        LoginRateLimiter = new DashboardRateLimiter(_options.Authentication.LoginRateLimitPerMinute);
        AltchaRateLimiter = new DashboardRateLimiter(_options.Authentication.AltchaRateLimitPerMinute);
        BasicFailureLimiter = new DashboardRateLimiter(_options.Authentication.LoginRateLimitPerMinute);
    }

    public async Task EnsureRootUserSeededAsync(CancellationToken cancellationToken = default)
    {
        if (!IsUserManagementActive || _userStore is null || _rootSeeded)
        {
            return;
        }

        await _seedGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_rootSeeded) return;

            var existingUsers = await _userStore.GetUsersAsync(cancellationToken).ConfigureAwait(false);
            var existingRoot = existingUsers.FirstOrDefault(u => u.IsRoot);
            if (existingRoot != null)
            {
                // Enforce root invariants even if database was manually altered
                if (existingRoot.Role != DashboardUserRole.Admin || !existingRoot.IsActive || !existingRoot.AllServicesAccess)
                {
                    existingRoot.Role = DashboardUserRole.Admin;
                    existingRoot.IsActive = true;
                    existingRoot.AllServicesAccess = true;
                    existingRoot.AllowedServices = new List<string>();
                    await _userStore.SaveUserAsync(existingRoot, cancellationToken).ConfigureAwait(false);
                }

                if (!_isDevelopment && PasswordHasher.VerifyPassword(DefaultPassword, existingRoot.PasswordHash, existingRoot.PasswordSalt))
                {
#pragma warning disable CA1848, CA2254 // Written once.
                    _logger.LogWarning("The RuntimeLens dashboard account {Username} still has the public default password. Change it on the profile page.", existingRoot.Username);
#pragma warning restore CA1848, CA2254
                }

                _rootSeeded = true;
                return;
            }

            var rootUsername = string.IsNullOrWhiteSpace(_options.Authentication.Username)
                ? "admin"
                : _options.Authentication.Username.Trim();
            var rootPassword = string.IsNullOrEmpty(_options.Authentication.Password)
                ? DefaultPassword
                : _options.Authentication.Password;

            var byName = existingUsers.FirstOrDefault(u => string.Equals(u.Username, rootUsername, StringComparison.OrdinalIgnoreCase));
            if (byName != null)
            {
                byName.IsRoot = true;
                byName.Role = DashboardUserRole.Admin;
                byName.IsActive = true;
                byName.AllServicesAccess = true;
                byName.AllowedServices = new List<string>();
                await _userStore.SaveUserAsync(byName, cancellationToken).ConfigureAwait(false);
                _rootSeeded = true;
                return;
            }

            if (!_isDevelopment && rootPassword == DefaultPassword)
            {
                // Everyone knows this password, so no account is created with it. Once a password is configured, the next start continues here.
                if (!_isLocked)
                {
#pragma warning disable CA1848, CA2254 // Written once.
                    _logger.LogError("Nobody can sign in to the RuntimeLens dashboard: set DashboardOptions.Authentication.Password to a password of your own. The default is only accepted in the Development environment.");
#pragma warning restore CA1848, CA2254
                }
                _isLocked = true;
                return;
            }

            var (hash, salt) = PasswordHasher.HashPassword(rootPassword);
            var rootUser = new DashboardUser
            {
                Id = "usr_root",
                Username = rootUsername,
                DisplayName = "Root Administrator",
                PasswordHash = hash,
                PasswordSalt = salt,
                Role = DashboardUserRole.Admin,
                IsRoot = true,
                IsActive = true,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            };

            await _userStore.SaveUserAsync(rootUser, cancellationToken).ConfigureAwait(false);
            _rootSeeded = true;
        }
        finally
        {
            _seedGate.Release();
        }
    }

    public async Task<DashboardUser?> AuthenticateCredentialsAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        if (!IsUserManagementActive || _userStore is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        await EnsureRootUserSeededAsync(cancellationToken).ConfigureAwait(false);

        var user = await _userStore.GetUserByUsernameAsync(username.Trim(), cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            // Run dummy PBKDF2 verification to reduce user-enumeration timing differences
            _ = PasswordHasher.VerifyPassword(password, DummyHash, DummySalt);
            return null;
        }

        if (!user.IsActive)
        {
            _ = PasswordHasher.VerifyPassword(password, DummyHash, DummySalt);
            return null;
        }

        if (!VerifyPassword(user, password))
        {
            return null;
        }

        return await RecordLoginAsync(user, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a change of a stored user. Users are saved as a whole, so two changes at the same time would undo each other.
    /// </summary>
    internal async Task ChangeUsersAsync(Func<Task> change, CancellationToken cancellationToken)
    {
        await _userGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await change().ConfigureAwait(false);
        }
        finally
        {
            _userGate.Release();
        }
    }

    private async Task<DashboardUser?> RecordLoginAsync(DashboardUser verified, CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow - verified.LastLoginAtUtc < LastLoginPrecision) return verified;

        // The account may have been changed or disabled while the password was being verified.
        DashboardUser? current = null;
        await ChangeUsersAsync(async () =>
        {
            current = await _userStore!.GetUserByIdAsync(verified.Id, cancellationToken).ConfigureAwait(false);
            if (current is null || !current.IsActive || !string.Equals(current.PasswordHash, verified.PasswordHash, StringComparison.Ordinal))
            {
                current = null;
                return;
            }

            current.LastLoginAtUtc = DateTime.UtcNow;
            await _userStore.SaveUserAsync(current, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return current;
    }

    /// <summary>
    /// Verifies a password. A correct one is remembered for a few minutes, because the slow hash would otherwise be calculated for every
    /// request of a Basic authentication client.
    /// </summary>
    private bool VerifyPassword(DashboardUser user, string password)
    {
        // The stored hash is part of the key, so a new password takes effect immediately. The password itself is not kept.
        var key = Convert.ToBase64String(HMACSHA256.HashData(_credentialKey, Encoding.UTF8.GetBytes($"{user.Id}\n{user.PasswordHash}\n{password}")));
        var now = DateTime.UtcNow;
        if (_verifiedCredentials.TryGetValue(key, out var expiresUtc) && expiresUtc > now) return true;
        if (!PasswordHasher.VerifyPassword(password, user.PasswordHash, user.PasswordSalt)) return false;

        if (_verifiedCredentials.Count >= MaxVerifiedCredentials) _verifiedCredentials.Clear();
        _verifiedCredentials[key] = now + VerifiedCredentialLifetime;
        return true;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Serializes fixed internal SessionTokenPayload DTO.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Serializes fixed internal SessionTokenPayload DTO.")]
    public void SetSessionCookie(HttpContext context, DashboardUser user)
    {
        var ttlHours = Math.Clamp(_options.Authentication.SessionTimeoutHours, 1, 720);
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddHours(ttlHours);

        var payload = new SessionTokenPayload
        {
            Uid = user.Id,
            Username = user.Username,
            DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName,
            Role = user.Role.ToString(),
            IsRoot = user.IsRoot,
            Stamp = _sessionTokens.CreatePasswordStamp(user.PasswordHash),
            IssuedAtUnix = now.ToUnixTimeSeconds(),
            ExpiresAtUnix = expires.ToUnixTimeSeconds()
        };

        var token = _sessionTokens.Protect(JsonSerializer.SerializeToUtf8Bytes(payload));

        context.Response.Cookies.Append(SessionCookieName, token, BuildCookieOptions(context, expires));
    }

    public void ClearSessionCookie(HttpContext context)
    {
        context.Response.Cookies.Delete(SessionCookieName, BuildCookieOptions(context, expires: null));
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Deserializes fixed internal SessionTokenPayload DTO.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Deserializes fixed internal SessionTokenPayload DTO.")]
    public async Task<DashboardUser?> ValidateSessionCookieAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        if (!IsUserManagementActive || _userStore is null)
        {
            return null;
        }

        if (!context.Request.Cookies.TryGetValue(SessionCookieName, out var token) ||
            string.IsNullOrWhiteSpace(token) ||
            !_sessionTokens.TryUnprotect(token, out var payloadBytes))
        {
            return null;
        }

        SessionTokenPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<SessionTokenPayload>(payloadBytes);
        }
        catch (JsonException)
        {
            return null;
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.Uid))
        {
            return null;
        }

        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (payload.ExpiresAtUnix <= nowUnix)
        {
            return null;
        }

        await EnsureRootUserSeededAsync(cancellationToken).ConfigureAwait(false);
        var liveUser = await _userStore.GetUserByIdAsync(payload.Uid, cancellationToken).ConfigureAwait(false);
        if (liveUser is null || !liveUser.IsActive)
        {
            return null;
        }

        // A changed password ends every session that was opened with the previous one.
        if (!string.Equals(payload.Stamp, _sessionTokens.CreatePasswordStamp(liveUser.PasswordHash), StringComparison.Ordinal))
        {
            return null;
        }

        AttachPrincipal(context, liveUser, authenticationType: "RuntimeLensSession");
        return liveUser;
    }

    public static void AttachPrincipal(HttpContext context, DashboardUser user, string authenticationType)
    {
        var allServices = user.IsRoot || user.AllServicesAccess;
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, user.Username),
            new(ClaimTypes.Role, user.Role.ToString()),
            new(UserIdClaimType, user.Id),
            new(IsRootClaimType, user.IsRoot ? "true" : "false"),
            new(DisplayNameClaimType, string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName),
            new(AllServicesClaimType, allServices ? "true" : "false")
        };

        if (!allServices && user.AllowedServices != null)
        {
            foreach (var svc in user.AllowedServices
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                claims.Add(new Claim(AllowedServicesClaimType, svc));
            }
        }

        var identity = new ClaimsIdentity(claims, authenticationType);
        context.User = new ClaimsPrincipal(identity);
    }

    public static bool HasAllServicesAccess(ClaimsPrincipal? principal)
    {
        if (principal is null || principal.Identity?.IsAuthenticated != true)
            return true;
        if (IsRootPrincipal(principal))
            return true;

        var claim = principal.FindFirst(AllServicesClaimType)?.Value;
        if (string.IsNullOrEmpty(claim))
            return true;

        return !string.Equals(claim, "false", StringComparison.OrdinalIgnoreCase);
    }

    public static HashSet<string>? GetAllowedServices(ClaimsPrincipal? principal)
    {
        if (HasAllServicesAccess(principal))
            return null;

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (principal != null)
        {
            foreach (var claim in principal.FindAll(AllowedServicesClaimType))
            {
                if (!string.IsNullOrWhiteSpace(claim.Value))
                {
                    set.Add(claim.Value.Trim());
                }
            }
        }
        return set;
    }

    public static bool IsServiceAllowed(ClaimsPrincipal? principal, string? serviceName)
    {
        var allowed = GetAllowedServices(principal);
        if (allowed is null)
            return true;
        return !string.IsNullOrWhiteSpace(serviceName) && allowed.Contains(serviceName!.Trim());
    }

    public static DashboardUserRole GetUserRole(ClaimsPrincipal? principal)
    {
        if (principal is null) return DashboardUserRole.Viewer;
        var isRoot = string.Equals(principal.FindFirst(IsRootClaimType)?.Value, "true", StringComparison.OrdinalIgnoreCase);
        if (isRoot) return DashboardUserRole.Admin;

        var roleValue = principal.FindFirst(ClaimTypes.Role)?.Value;
        return Enum.TryParse<DashboardUserRole>(roleValue, ignoreCase: true, out var parsed)
            ? parsed
            : DashboardUserRole.Viewer;
    }

    /// <summary>Whether the request may see and change what is reserved for administrators.</summary>
    internal static bool IsAdministrator(HttpContext context) => !(context.Items.TryGetValue(IsAdministratorItemKey, out var value) && value is false);

    public static bool IsRootPrincipal(ClaimsPrincipal? principal)
        => string.Equals(principal?.FindFirst(IsRootClaimType)?.Value, "true", StringComparison.OrdinalIgnoreCase);

    public static string GetUserId(ClaimsPrincipal? principal)
        => principal?.FindFirst(UserIdClaimType)?.Value ?? string.Empty;

    public async Task RecordAuditAsync(
        HttpContext context,
        string action,
        string target = "",
        string details = "",
        bool success = true,
        string? usernameOverride = null,
        string? roleOverride = null)
    {
        if (!IsUserManagementActive || _userStore is null)
        {
            return;
        }

        try
        {
            var username = !string.IsNullOrWhiteSpace(usernameOverride)
                ? usernameOverride!.Trim()
                : (context.User?.Identity?.Name ?? "anonymous");

            var role = !string.IsNullOrWhiteSpace(roleOverride)
                ? roleOverride!.Trim()
                : (context.User?.FindFirst(ClaimTypes.Role)?.Value ?? string.Empty);

            var entry = new DashboardAuditEntry
            {
                Id = Guid.NewGuid().ToString("N"),
                TimestampUtc = DateTime.UtcNow,
                Username = Truncate(username),
                Role = role,
                Action = action,
                Target = Truncate(target ?? string.Empty),
                Details = details ?? string.Empty,
                IpAddress = context.Connection.RemoteIpAddress?.ToString() ?? "local",
                Success = success
            };

            await _userStore.StoreAuditEntryAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Never allow audit storage failures to interrupt dashboard operations
        }
    }

    /// <summary>Names of failed sign-ins are chosen by the caller and can have any length.</summary>
    private static string Truncate(string value) => value.Length <= 200 ? value : value.Substring(0, 200);

    private CookieOptions BuildCookieOptions(HttpContext context, DateTimeOffset? expires)
    {
        var path = context.Request.PathBase.Value + (_options.RoutePrefix ?? "/runtimelens").TrimEnd('/');
        return new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps,
            IsEssential = true,
            Path = path.Length == 0 ? "/" : path,
            Expires = expires
        };
    }

    private static byte[] DeriveSubKey(byte[] masterKey, string purpose)
    {
        return HMACSHA256.HashData(masterKey, Encoding.UTF8.GetBytes(purpose));
    }

    public void Dispose()
    {
        _seedGate.Dispose();
        _userGate.Dispose();
    }
}
