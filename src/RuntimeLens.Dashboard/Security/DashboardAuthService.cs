using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Dashboard.Options;
using RuntimeLens.Security;

namespace RuntimeLens.Dashboard.Security;

/// <summary>
/// Manages persistent dashboard users, automatic Root Admin seeding, PBKDF2 authentication,
/// HMAC-SHA256 signed HttpOnly sessions, ALTCHA PoW verification, auth rate limiting, and user audit logging.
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

        [JsonPropertyName("iat")]
        public long IssuedAtUnix { get; set; }

        [JsonPropertyName("exp")]
        public long ExpiresAtUnix { get; set; }
    }

    private readonly DashboardOptions _options;
    private readonly IRuntimeLensUserStore? _userStore;
    private readonly byte[] _sessionKey;
    private readonly SemaphoreSlim _seedGate = new(1, 1);
    private volatile bool _rootSeeded;

    public AltchaService Altcha { get; }
    public DashboardRateLimiter LoginRateLimiter { get; }
    public DashboardRateLimiter AltchaRateLimiter { get; }

    /// <summary>
    /// True ONLY when persistent storage (<see cref="IRuntimeLensUserStore"/>) is active
    /// AND <see cref="DashboardAuthenticationOptions.Enabled"/> is true.
    /// </summary>
    public bool IsUserManagementActive => _options.Authentication.Enabled && _userStore != null;

    public IRuntimeLensUserStore? UserStore => _userStore;

    public DashboardAuthService(
        IOptions<DashboardOptions> options,
        IRuntimeLensStore? store = null,
        IRuntimeLens? engine = null)
    {
        _options = options?.Value ?? new DashboardOptions();
        var resolvedStore = store ?? (engine as RuntimeLensEngine)?.Store;
        _userStore = resolvedStore as IRuntimeLensUserStore;

        byte[] masterKey;
        if (!string.IsNullOrWhiteSpace(_options.Authentication.SessionSigningKey))
        {
            masterKey = SHA256.HashData(Encoding.UTF8.GetBytes(_options.Authentication.SessionSigningKey!));
        }
        else
        {
            masterKey = RandomNumberGenerator.GetBytes(32);
        }

        _sessionKey = DeriveSubKey(masterKey, "runtimelens-session-v1");
        var altchaKey = DeriveSubKey(masterKey, "runtimelens-altcha-v1");

        Altcha = new AltchaService(altchaKey, _options.Authentication.AltchaMaxNumber);
        LoginRateLimiter = new DashboardRateLimiter(_options.Authentication.LoginRateLimitPerMinute);
        AltchaRateLimiter = new DashboardRateLimiter(_options.Authentication.AltchaRateLimitPerMinute);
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

                _rootSeeded = true;
                return;
            }

            var rootUsername = string.IsNullOrWhiteSpace(_options.Authentication.Username)
                ? "admin"
                : _options.Authentication.Username.Trim();
            var rootPassword = string.IsNullOrEmpty(_options.Authentication.Password)
                ? "password"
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

        if (!PasswordHasher.VerifyPassword(password, user.PasswordHash, user.PasswordSalt))
        {
            return null;
        }

        user.LastLoginAtUtc = DateTime.UtcNow;
        await _userStore.SaveUserAsync(user, cancellationToken).ConfigureAwait(false);
        return user;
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
            IssuedAtUnix = now.ToUnixTimeSeconds(),
            ExpiresAtUnix = expires.ToUnixTimeSeconds()
        };

        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var signatureBytes = HMACSHA256.HashData(_sessionKey, payloadBytes);
        var token = $"{Base64UrlEncode(payloadBytes)}.{Base64UrlEncode(signatureBytes)}";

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

        if (!context.Request.Cookies.TryGetValue(SessionCookieName, out var token) || string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var dotIndex = token.IndexOf('.');
        if (dotIndex <= 0 || dotIndex >= token.Length - 1)
        {
            return null;
        }

        byte[] payloadBytes;
        byte[] providedSig;
        try
        {
            payloadBytes = Base64UrlDecode(token.Substring(0, dotIndex));
            providedSig = Base64UrlDecode(token.Substring(dotIndex + 1));
        }
        catch (FormatException)
        {
            return null;
        }

        var expectedSig = HMACSHA256.HashData(_sessionKey, payloadBytes);
        if (providedSig.Length != expectedSig.Length || !CryptographicOperations.FixedTimeEquals(expectedSig, providedSig))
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
                Username = username,
                Role = role,
                Action = action,
                Target = target ?? string.Empty,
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

    private CookieOptions BuildCookieOptions(HttpContext context, DateTimeOffset? expires)
    {
        var routePrefix = (_options.RoutePrefix ?? "/runtimelens").TrimEnd('/');
        return new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps,
            IsEssential = true,
            Path = string.IsNullOrEmpty(routePrefix) ? "/" : routePrefix,
            Expires = expires
        };
    }

    private static byte[] DeriveSubKey(byte[] masterKey, string purpose)
    {
        return HMACSHA256.HashData(masterKey, Encoding.UTF8.GetBytes(purpose));
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }

        return Convert.FromBase64String(padded);
    }

    public void Dispose()
    {
        _seedGate.Dispose();
    }
}
