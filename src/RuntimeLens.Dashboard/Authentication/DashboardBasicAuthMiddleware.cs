using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using RuntimeLens.Dashboard.Options;

namespace RuntimeLens.Dashboard.Authentication;

public sealed class DashboardBasicAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly DashboardOptions _options;

    public DashboardBasicAuthMiddleware(RequestDelegate next, IOptions<DashboardOptions> options)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _options = options?.Value ?? new DashboardOptions();
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var routePrefix = _options.RoutePrefix.TrimEnd('/');

        // Only enforce authentication if enabled AND request targets dashboard route prefix
        if (!_options.Authentication.Enabled || !path.StartsWith(routePrefix, StringComparison.OrdinalIgnoreCase))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        if (context.Request.Headers.TryGetValue("Authorization", out var authHeader) &&
            AuthenticationHeaderValue.TryParse(authHeader, out var headerValue) &&
            "Basic".Equals(headerValue.Scheme, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(headerValue.Parameter))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(headerValue.Parameter));
                var credentials = decoded.Split(':', 2);
                if (credentials.Length == 2 &&
                    FixedTimeEquals(credentials[0], _options.Authentication.Username) &&
                    FixedTimeEquals(credentials[1], _options.Authentication.Password))
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }
            }
            catch (FormatException)
            {
                // Malformed Base64 credentials -> fall through to 401 Unauthorized
            }
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers["WWW-Authenticate"] = "Basic realm=\"RuntimeLens Dashboard\"";
        await context.Response.WriteAsync("Unauthorized").ConfigureAwait(false);
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left ?? string.Empty);
        var rightBytes = Encoding.UTF8.GetBytes(right ?? string.Empty);
        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}
