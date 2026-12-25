using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Dashboard.Security;
using RuntimeLens.Security;

namespace RuntimeLens.Dashboard.Middleware;

// Sign-in, profile, user management, and audit endpoints.
public sealed partial class RuntimeLensDashboardMiddleware
{
    private sealed class LoginRequest
    {
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string? Altcha { get; set; }
    }

    private sealed class CreateUserRequest
    {
        public string Username { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string Role { get; set; } = nameof(DashboardUserRole.Viewer);
        public bool? AllServicesAccess { get; set; }
        public List<string>? AllowedServices { get; set; }
    }

    private sealed class UpdateUserRequest
    {
        public string? DisplayName { get; set; }
        public string? Password { get; set; }
        public string? Role { get; set; }
        public bool? IsActive { get; set; }
        public bool? AllServicesAccess { get; set; }
        public List<string>? AllowedServices { get; set; }
    }

    private sealed class UpdateProfileRequest
    {
        public string? DisplayName { get; set; }
        public string? CurrentPassword { get; set; }
        public string? NewPassword { get; set; }
    }

    private async Task HandleAuthAltchaApiAsync(HttpContext context)
    {
        if (!_authService.IsUserManagementActive)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var clientKey = "altcha:" + (context.Connection.RemoteIpAddress?.ToString() ?? "local");
        if (!_authService.AltchaRateLimiter.Allow(clientKey))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers["Retry-After"] = "60";
            await WriteJsonAsync(context, new { error = "Too many verification requests. Please try again shortly.", code = "RATE_LIMITED" }).ConfigureAwait(false);
            return;
        }

        ApplyDefensiveHeaders(context);
        var challenge = _authService.Altcha.CreateChallenge();
        await WriteJsonAsync(context, challenge).ConfigureAwait(false);
    }

    private async Task HandleAuthLoginApiAsync(HttpContext context)
    {
        if (!_authService.IsUserManagementActive)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        ApplyDefensiveHeaders(context);

        var clientKey = "login:" + (context.Connection.RemoteIpAddress?.ToString() ?? "local");
        if (!_authService.LoginRateLimiter.Allow(clientKey))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers["Retry-After"] = "60";
            await _authService.RecordAuditAsync(context, "LoginFailed", "login", "Rate limit exceeded", success: false, usernameOverride: "anonymous").ConfigureAwait(false);
            await WriteJsonAsync(context, new { error = "Too many login attempts. Please wait a minute and try again.", code = "RATE_LIMITED" }).ConfigureAwait(false);
            return;
        }

        LoginRequest? req;
        try
        {
            req = await ReadJsonAsync<LoginRequest>(context).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid login request payload.").ConfigureAwait(false);
            return;
        }

        var username = req?.Username?.Trim() ?? string.Empty;
        var password = req?.Password ?? string.Empty;

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = "Username and password are required.", code = "MISSING_CREDENTIALS" }).ConfigureAwait(false);
            return;
        }

        if (_options.Authentication.RequireAltcha && !_authService.Altcha.VerifyPayload(req?.Altcha))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await _authService.RecordAuditAsync(context, "LoginFailed", username, "Security verification challenge failed", success: false, usernameOverride: username).ConfigureAwait(false);
            await WriteJsonAsync(context, new { error = "Security verification failed. Please retry.", code = "ALTCHA_INVALID" }).ConfigureAwait(false);
            return;
        }

        var user = await _authService.AuthenticateCredentialsAsync(username, password, context.RequestAborted).ConfigureAwait(false);
        if (user is null && _authService.IsLocked)
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "The dashboard has no password yet. Set DashboardOptions.Authentication.Password on the server.", "PASSWORD_NOT_CONFIGURED").ConfigureAwait(false);
            return;
        }

        if (user is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await _authService.RecordAuditAsync(context, "LoginFailed", username, "Invalid credentials or disabled account", success: false, usernameOverride: username).ConfigureAwait(false);
            await WriteJsonAsync(context, new { error = "Invalid username or password.", code = "INVALID_CREDENTIALS" }).ConfigureAwait(false);
            return;
        }

        _authService.SetSessionCookie(context, user);
        DashboardAuthService.AttachPrincipal(context, user, authenticationType: "RuntimeLensSession");
        await _authService.RecordAuditAsync(
            context,
            "LoginSuccess",
            user.Username,
            "Interactive dashboard sign-in",
            success: true,
            usernameOverride: user.Username,
            roleOverride: user.Role.ToString()).ConfigureAwait(false);

        await WriteJsonAsync(context, new
        {
            authenticated = true,
            user = MapUserDto(user)
        }).ConfigureAwait(false);
    }

    private async Task HandleAuthLogoutApiAsync(HttpContext context)
    {
        if (!_authService.IsUserManagementActive)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (context.User?.Identity?.IsAuthenticated == true)
        {
            await _authService.RecordAuditAsync(context, "Logout", context.User.Identity.Name ?? string.Empty, "Signed out of dashboard").ConfigureAwait(false);
        }

        _authService.ClearSessionCookie(context);
        ApplyDefensiveHeaders(context);
        await WriteJsonAsync(context, new { loggedOut = true }).ConfigureAwait(false);
    }

    private async Task HandleAuthMeApiAsync(HttpContext context)
    {
        ApplyDefensiveHeaders(context);
        var isAuthenticated = context.User?.Identity?.IsAuthenticated == true;
        var currentUser = isAuthenticated && _authService.IsUserManagementActive
            ? BuildCurrentUserPayload(context.User!)
            : null;

        await WriteJsonAsync(context, new
        {
            authenticated = isAuthenticated,
            userManagementEnabled = _authService.IsUserManagementActive,
            altchaRequired = _authService.IsUserManagementActive && _options.Authentication.RequireAltcha,
            user = currentUser
        }).ConfigureAwait(false);
    }

    private async Task HandleUpdateProfileApiAsync(HttpContext context)
    {
        if (!_authService.IsUserManagementActive || _authService.UserStore is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "User profile management requires persistent storage and enabled authentication.").ConfigureAwait(false);
            return;
        }

        var userId = DashboardAuthService.GetUserId(context.User);
        if (string.IsNullOrWhiteSpace(userId))
        {
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "Authentication required.").ConfigureAwait(false);
            return;
        }

        UpdateProfileRequest? req;
        try
        {
            req = await ReadJsonAsync<UpdateProfileRequest>(context).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid profile update payload.").ConfigureAwait(false);
            return;
        }

        await _authService.EnsureRootUserSeededAsync(context.RequestAborted).ConfigureAwait(false);
        await _authService.ChangeUsersAsync(() => UpdateProfileAsync(context, _authService.UserStore, userId, req ?? new UpdateProfileRequest()), context.RequestAborted).ConfigureAwait(false);
    }

    private async Task UpdateProfileAsync(HttpContext context, IRuntimeLensUserStore store, string userId, UpdateProfileRequest req)
    {
        var user = await store.GetUserByIdAsync(userId, context.RequestAborted).ConfigureAwait(false);
        if (user is null || !user.IsActive)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "User account not found.").ConfigureAwait(false);
            return;
        }

        var changes = new List<string>();

        if (req.DisplayName != null)
        {
            var dn = req.DisplayName.Trim();
            if (dn.Length == 0)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Display name cannot be empty.").ConfigureAwait(false);
                return;
            }
            if (dn.Length > 80) dn = dn.Substring(0, 80);
            if (!string.Equals(user.DisplayName, dn, StringComparison.Ordinal))
            {
                user.DisplayName = dn;
                changes.Add("displayName");
            }
        }

        if (!string.IsNullOrEmpty(req.NewPassword))
        {
            if (string.IsNullOrEmpty(req.CurrentPassword) ||
                !PasswordHasher.VerifyPassword(req.CurrentPassword!, user.PasswordHash, user.PasswordSalt))
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Current password is incorrect.", "WRONG_PASSWORD").ConfigureAwait(false);
                return;
            }

            if (req.NewPassword!.Length < 8 || req.NewPassword.Length > 128)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "New password must be between 8 and 128 characters.").ConfigureAwait(false);
                return;
            }

            var (hash, salt) = PasswordHasher.HashPassword(req.NewPassword);
            user.PasswordHash = hash;
            user.PasswordSalt = salt;
            changes.Add("passwordChanged");
        }

        if (changes.Count > 0)
        {
            user.UpdatedAtUtc = DateTime.UtcNow;
            await store.SaveUserAsync(user, context.RequestAborted).ConfigureAwait(false);

            // Refresh session cookie & principal so updated DisplayName takes effect immediately
            if (context.Request.Cookies.ContainsKey(DashboardAuthService.SessionCookieName))
            {
                _authService.SetSessionCookie(context, user);
            }
            DashboardAuthService.AttachPrincipal(context, user, context.User?.Identity?.AuthenticationType ?? "RuntimeLensSession");

            await _authService.RecordAuditAsync(
                context,
                "ProfileUpdated",
                user.Username,
                string.Join(", ", changes)).ConfigureAwait(false);
        }

        ApplyDefensiveHeaders(context);
        await WriteJsonAsync(context, new
        {
            updated = changes.Count > 0,
            user = MapUserDto(user)
        }).ConfigureAwait(false);
    }

    private async Task HandleGetUsersApiAsync(HttpContext context)
    {
        if (!_authService.IsUserManagementActive || _authService.UserStore is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "User management requires persistent storage and enabled authentication.").ConfigureAwait(false);
            return;
        }

        await _authService.EnsureRootUserSeededAsync(context.RequestAborted).ConfigureAwait(false);
        var users = await _authService.UserStore.GetUsersAsync(context.RequestAborted).ConfigureAwait(false);
        var dtos = users
            .Where(u => MayManage(context, u) || string.Equals(u.Id, DashboardAuthService.GetUserId(context.User), StringComparison.Ordinal))
            .OrderByDescending(u => u.IsRoot)
            .ThenBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .Select(MapUserDto)
            .ToList();

        await WriteJsonAsync(context, dtos).ConfigureAwait(false);
    }

    private async Task HandleCreateUserApiAsync(HttpContext context)
    {
        if (!_authService.IsUserManagementActive || _authService.UserStore is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "User management requires persistent storage and enabled authentication.").ConfigureAwait(false);
            return;
        }

        CreateUserRequest? req;
        try
        {
            req = await ReadJsonAsync<CreateUserRequest>(context).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid user payload.").ConfigureAwait(false);
            return;
        }

        var username = req?.Username?.Trim() ?? string.Empty;
        var password = req?.Password ?? string.Empty;
        var displayName = string.IsNullOrWhiteSpace(req?.DisplayName) ? username : req!.DisplayName.Trim();

        if (!UsernamePattern.IsMatch(username))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Username must be 3–40 characters (letters, digits, '.', '_', '-').").ConfigureAwait(false);
            return;
        }

        if (displayName.Length > 80)
        {
            displayName = displayName.Substring(0, 80);
        }

        if (password.Length < 8 || password.Length > 128)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Password must be between 8 and 128 characters.").ConfigureAwait(false);
            return;
        }

        if (!Enum.TryParse<DashboardUserRole>(req?.Role, ignoreCase: true, out var role))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid role. Allowed values: Viewer, Operator, Admin.").ConfigureAwait(false);
            return;
        }

        var allServicesAccess = req?.AllServicesAccess ?? true;
        var allowedServices = allServicesAccess
            ? new List<string>()
            : (req?.AllowedServices ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();

        if (!allServicesAccess && allowedServices.Count == 0)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Select at least one service or grant access to all services.").ConfigureAwait(false);
            return;
        }

        if (!await EnsureMayGrantAsync(context, allServicesAccess, allowedServices).ConfigureAwait(false)) return;

        var (hash, salt) = PasswordHasher.HashPassword(password);
        var newUser = new DashboardUser
        {
            Id = "usr_" + Guid.NewGuid().ToString("N"),
            Username = username,
            DisplayName = displayName,
            PasswordHash = hash,
            PasswordSalt = salt,
            Role = role,
            IsRoot = false,
            IsActive = true,
            AllServicesAccess = allServicesAccess,
            AllowedServices = allowedServices,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };

        await _authService.EnsureRootUserSeededAsync(context.RequestAborted).ConfigureAwait(false);
        var isCreated = false;
        await _authService.ChangeUsersAsync(async () =>
        {
            if (await _authService.UserStore.GetUserByUsernameAsync(username, context.RequestAborted).ConfigureAwait(false) != null) return;
            await _authService.UserStore.SaveUserAsync(newUser, context.RequestAborted).ConfigureAwait(false);
            isCreated = true;
        }, context.RequestAborted).ConfigureAwait(false);
        if (!isCreated)
        {
            await WriteErrorAsync(context, StatusCodes.Status409Conflict, $"Username '{username}' already exists.").ConfigureAwait(false);
            return;
        }

        var scopeDetail = newUser.AllServicesAccess
            ? "AllServices"
            : $"Services=[{string.Join(", ", newUser.AllowedServices)}]";
        await _authService.RecordAuditAsync(context, "UserCreated", newUser.Username, $"Role={newUser.Role}, Scope={scopeDetail}").ConfigureAwait(false);

        context.Response.StatusCode = StatusCodes.Status201Created;
        await WriteJsonAsync(context, MapUserDto(newUser)).ConfigureAwait(false);
    }

    private async Task HandleUpdateUserApiAsync(HttpContext context, string userId)
    {
        if (!_authService.IsUserManagementActive || _authService.UserStore is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "User management requires persistent storage and enabled authentication.").ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(userId))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "User ID is required.").ConfigureAwait(false);
            return;
        }

        UpdateUserRequest? req;
        try
        {
            req = await ReadJsonAsync<UpdateUserRequest>(context).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid user update payload.").ConfigureAwait(false);
            return;
        }

        await _authService.EnsureRootUserSeededAsync(context.RequestAborted).ConfigureAwait(false);
        await _authService.ChangeUsersAsync(() => UpdateUserAsync(context, _authService.UserStore, userId, req ?? new UpdateUserRequest()), context.RequestAborted).ConfigureAwait(false);
    }

    private async Task UpdateUserAsync(HttpContext context, IRuntimeLensUserStore store, string userId, UpdateUserRequest req)
    {
        var target = await store.GetUserByIdAsync(userId, context.RequestAborted).ConfigureAwait(false);
        if (target is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "User not found.").ConfigureAwait(false);
            return;
        }

        var actingUserId = DashboardAuthService.GetUserId(context.User);
        var actingIsRoot = DashboardAuthService.IsRootPrincipal(context.User);

        // Protect Root user from edits by non-root Admins, and prevent demoting/disabling Root
        if (target.IsRoot)
        {
            if (!actingIsRoot && !string.Equals(actingUserId, target.Id, StringComparison.Ordinal))
            {
                await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Only the root administrator can modify the root account.").ConfigureAwait(false);
                return;
            }

            if (req.IsActive.HasValue && !req.IsActive.Value)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "The root administrator account cannot be deactivated.").ConfigureAwait(false);
                return;
            }

            if (!string.IsNullOrWhiteSpace(req.Role) &&
                (!Enum.TryParse<DashboardUserRole>(req.Role, ignoreCase: true, out var requestedRootRole) || requestedRootRole != DashboardUserRole.Admin))
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "The root administrator role must remain Admin.").ConfigureAwait(false);
                return;
            }

            if (req.AllServicesAccess.HasValue && !req.AllServicesAccess.Value)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "The root administrator must retain access to all services.").ConfigureAwait(false);
                return;
            }
        }

        var isSelf = string.Equals(actingUserId, target.Id, StringComparison.Ordinal);
        if (!isSelf && !MayManage(context, target))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "This account has access to services that are not permitted for your account.", "SERVICE_NOT_PERMITTED").ConfigureAwait(false);
            return;
        }

        if (isSelf && req.IsActive.HasValue && !req.IsActive.Value)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "You cannot deactivate your own account.").ConfigureAwait(false);
            return;
        }

        var changes = new List<string>();

        if (!string.IsNullOrWhiteSpace(req.DisplayName))
        {
            var dn = req.DisplayName.Trim();
            if (dn.Length > 80) dn = dn.Substring(0, 80);
            if (!string.Equals(target.DisplayName, dn, StringComparison.Ordinal))
            {
                target.DisplayName = dn;
                changes.Add("displayName");
            }
        }

        if (!string.IsNullOrWhiteSpace(req.Role))
        {
            if (!Enum.TryParse<DashboardUserRole>(req.Role, ignoreCase: true, out var newRole))
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid role. Allowed values: Viewer, Operator, Admin.").ConfigureAwait(false);
                return;
            }

            if (isSelf && newRole != DashboardUserRole.Admin)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "You cannot demote your own Admin role.").ConfigureAwait(false);
                return;
            }

            if (target.Role != newRole)
            {
                target.Role = newRole;
                changes.Add($"role={newRole}");
            }
        }

        if (req.IsActive.HasValue && target.IsActive != req.IsActive.Value)
        {
            target.IsActive = req.IsActive.Value;
            changes.Add(target.IsActive ? "activated" : "deactivated");
        }

        if (!target.IsRoot && (req.AllServicesAccess.HasValue || req.AllowedServices != null))
        {
            var nextAllServices = req.AllServicesAccess ?? target.AllServicesAccess;
            var nextAllowed = nextAllServices
                ? new List<string>()
                : (req.AllowedServices ?? target.AllowedServices ?? new List<string>())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                    .ToList();

            if (!nextAllServices && nextAllowed.Count == 0)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Select at least one service or grant access to all services.").ConfigureAwait(false);
                return;
            }

            var currentAllowed = target.AllowedServices ?? new List<string>();
            if (target.AllServicesAccess != nextAllServices || !currentAllowed.SequenceEqual(nextAllowed, StringComparer.OrdinalIgnoreCase))
            {
                if (!await EnsureMayGrantAsync(context, nextAllServices, nextAllowed).ConfigureAwait(false)) return;
                target.AllServicesAccess = nextAllServices;
                target.AllowedServices = nextAllowed;
                changes.Add(nextAllServices ? "scope=AllServices" : $"scope=[{string.Join(",", nextAllowed)}]");
            }
        }

        if (!string.IsNullOrEmpty(req.Password))
        {
            if (req.Password.Length < 8 || req.Password.Length > 128)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Password must be between 8 and 128 characters.").ConfigureAwait(false);
                return;
            }

            var (hash, salt) = PasswordHasher.HashPassword(req.Password);
            target.PasswordHash = hash;
            target.PasswordSalt = salt;
            changes.Add("passwordReset");
        }

        target.UpdatedAtUtc = DateTime.UtcNow;
        await store.SaveUserAsync(target, context.RequestAborted).ConfigureAwait(false);
        await _authService.RecordAuditAsync(
            context,
            "UserUpdated",
            target.Username,
            changes.Count > 0 ? string.Join(", ", changes) : "No fields changed").ConfigureAwait(false);

        await WriteJsonAsync(context, MapUserDto(target)).ConfigureAwait(false);
    }

    private async Task HandleDeleteUserApiAsync(HttpContext context, string userId)
    {
        if (!_authService.IsUserManagementActive || _authService.UserStore is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "User management requires persistent storage and enabled authentication.").ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(userId))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "User ID is required.").ConfigureAwait(false);
            return;
        }

        await _authService.EnsureRootUserSeededAsync(context.RequestAborted).ConfigureAwait(false);
        var target = await _authService.UserStore.GetUserByIdAsync(userId, context.RequestAborted).ConfigureAwait(false);
        if (target is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "User not found.").ConfigureAwait(false);
            return;
        }

        if (target.IsRoot)
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "The root administrator account cannot be deleted.").ConfigureAwait(false);
            return;
        }

        var actingUserId = DashboardAuthService.GetUserId(context.User);
        if (string.Equals(actingUserId, target.Id, StringComparison.Ordinal))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "You cannot delete your own account.").ConfigureAwait(false);
            return;
        }

        if (!MayManage(context, target))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "This account has access to services that are not permitted for your account.", "SERVICE_NOT_PERMITTED").ConfigureAwait(false);
            return;
        }

        // A sign-in that is being recorded at the same time would otherwise bring the account back.
        var deleted = false;
        await _authService.ChangeUsersAsync(async () => deleted = await _authService.UserStore.DeleteUserAsync(userId, context.RequestAborted).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        if (!deleted)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { deleted = false }).ConfigureAwait(false);
            return;
        }

        await _authService.RecordAuditAsync(context, "UserDeleted", target.Username, $"Deleted user ({target.Role})").ConfigureAwait(false);
        await WriteJsonAsync(context, new { deleted = true, id = userId }).ConfigureAwait(false);
    }

    private async Task HandleGetAuditApiAsync(HttpContext context)
    {
        if (!_authService.IsUserManagementActive || _authService.UserStore is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "Audit log requires persistent storage and enabled authentication.").ConfigureAwait(false);
            return;
        }

        var (fromUtc, toUtc, _, _, _) = ParseGlobalFilters(context);
        var q = context.Request.Query;
        var opts = new AuditQueryOptions
        {
            Query = q["query"].ToString(),
            Username = q["username"].ToString(),
            Action = q["action"].ToString(),
            FromUtc = fromUtc,
            ToUtc = toUtc,
            Page = int.TryParse(q["page"], out var pg) ? pg : 1,
            PageSize = int.TryParse(q["pageSize"], out var ps) ? ps : 50
        };

        var result = await _authService.UserStore.QueryAuditEntriesAsync(opts, context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, result).ConfigureAwait(false);
    }

    /// <summary>Administrators with access to certain services manage only accounts that have access to nothing else.</summary>
    private static bool MayManage(HttpContext context, DashboardUser user)
        => DashboardAuthService.GetAllowedServices(context.User) is not { } own ||
           (!user.IsRoot && !user.AllServicesAccess && (user.AllowedServices ?? []).All(own.Contains));

    /// <summary>Nobody can give away access that they do not have. Answers with 403 and returns false otherwise.</summary>
    private static async Task<bool> EnsureMayGrantAsync(HttpContext context, bool allServices, IReadOnlyCollection<string> services)
    {
        if (DashboardAuthService.GetAllowedServices(context.User) is not { } own || (!allServices && services.All(own.Contains))) return true;
        await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "You can only grant access to services that are permitted for your account.", "SERVICE_NOT_PERMITTED").ConfigureAwait(false);
        return false;
    }

    private static object MapUserDto(DashboardUser user) => new
    {
        id = user.Id,
        username = user.Username,
        displayName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName,
        role = user.Role.ToString(),
        isRoot = user.IsRoot,
        isActive = user.IsActive,
        allServicesAccess = user.IsRoot || user.AllServicesAccess,
        allowedServices = (user.IsRoot || user.AllServicesAccess) ? new List<string>() : (user.AllowedServices ?? new List<string>()),
        createdAtUtc = user.CreatedAtUtc,
        updatedAtUtc = user.UpdatedAtUtc,
        lastLoginAtUtc = user.LastLoginAtUtc
    };

    private static object BuildCurrentUserPayload(ClaimsPrincipal principal)
    {
        var allowed = DashboardAuthService.GetAllowedServices(principal);
        return new
        {
            id = DashboardAuthService.GetUserId(principal),
            username = principal.Identity?.Name ?? string.Empty,
            displayName = principal.FindFirst(DashboardAuthService.DisplayNameClaimType)?.Value ?? principal.Identity?.Name ?? string.Empty,
            role = DashboardAuthService.GetUserRole(principal).ToString(),
            isRoot = DashboardAuthService.IsRootPrincipal(principal),
            allServicesAccess = allowed is null,
            allowedServices = allowed is null ? new List<string>() : allowed.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList()
        };
    }
}
