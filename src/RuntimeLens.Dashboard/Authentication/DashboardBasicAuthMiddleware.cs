using System.Net.Http.Headers;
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
            headerValue.Parameter != null)
        {
            var credentials = Encoding.UTF8.GetString(Convert.FromBase64String(headerValue.Parameter)).Split(':', 2);
            if (credentials.Length == 2 && credentials[0] == _options.Authentication.Username && credentials[1] == _options.Authentication.Password)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers["WWW-Authenticate"] = "Basic realm=\"RuntimeLens Dashboard\"";
        await context.Response.WriteAsync("Unauthorized").ConfigureAwait(false);
    }
}
