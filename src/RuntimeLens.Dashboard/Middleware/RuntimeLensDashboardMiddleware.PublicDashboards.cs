using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Dashboard.Middleware;

// Read-only dashboards that are shared through a secret link.
public sealed partial class RuntimeLensDashboardMiddleware
{
    private static readonly (string Code, TimeSpan Duration)[] PublicTimeRangeLadder =
    {
        ("5m", TimeSpan.FromMinutes(5)),
        ("15m", TimeSpan.FromMinutes(15)),
        ("30m", TimeSpan.FromMinutes(30)),
        ("1h", TimeSpan.FromHours(1)),
        ("3h", TimeSpan.FromHours(3)),
        ("6h", TimeSpan.FromHours(6)),
        ("12h", TimeSpan.FromHours(12)),
        ("24h", TimeSpan.FromHours(24)),
        ("7d", TimeSpan.FromDays(7))
    };

    private const int MaxPublicResults = 512;
    private const int MaxParallelPublicWidgets = 4;
    private static readonly TimeSpan PublicQueryTimeout = TimeSpan.FromSeconds(30);

    private sealed class PublicWidgetCacheEntry
    {
        public required Lazy<Task<WidgetQueryResult>> Result { get; init; }
        public required DateTime ExpiresAtUtc { get; init; }
    }

    private async Task HandlePublicDashboardPageAsync(HttpContext context, string rawToken)
    {
        if (!_options.PublicDashboards.Enabled)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (!CheckPublicRateLimit(context)) return;

        var token = Uri.UnescapeDataString(rawToken ?? string.Empty).Trim();
        ApplyPublicSecurityHeaders(context);

        if (!PublicTokenPattern.IsMatch(token))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Public dashboard not found or expired.", context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var dash = await FindActivePublicDashboardAsync(token, context.RequestAborted).ConfigureAwait(false);
        if (dash is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Public dashboard not found or expired.", context.RequestAborted).ConfigureAwait(false);
            return;
        }

        await WriteHtmlAsync(context, token, loginMode: false, currentUser: null).ConfigureAwait(false);
    }

    private async Task RoutePublicApiAsync(HttpContext context, string relativePath, string method)
    {
        if (!_options.PublicDashboards.Enabled)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!HttpMethods.IsGet(method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        ApplyPublicSecurityHeaders(context);
        if (!CheckPublicRateLimit(context)) return;

        const string prefix = "/api/public/dashboards/";
        if (!relativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var segments = relativePath.Substring(prefix.Length).Trim('/').Split('/');
        if (segments.Length == 0 || string.IsNullOrWhiteSpace(segments[0]))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var token = Uri.UnescapeDataString(segments[0]).Trim();
        if (!PublicTokenPattern.IsMatch(token))
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "Dashboard not found or link expired.").ConfigureAwait(false);
            return;
        }

        var dash = await FindActivePublicDashboardAsync(token, context.RequestAborted).ConfigureAwait(false);
        if (dash is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "Dashboard not found or link expired.").ConfigureAwait(false);
            return;
        }

        var maxRange = ClampPublicRangeCode(dash.PublicMaxTimeRange, _options.PublicDashboards.MaxAllowedTimeRange);
        var allowedRanges = GetAllowedPublicRanges(maxRange);

        // GET /api/public/dashboards/{token}
        if (segments.Length == 1)
        {
            var safeWidgets = dash.Widgets
                .Where(w => IsPublicSafeDataSource(w.DataSource))
                .Select(w => new
                {
                    id = w.Id,
                    title = w.Title,
                    description = w.Description,
                    type = w.Type.ToString(),
                    w = w.W,
                    h = w.H,
                    warningThreshold = w.WarningThreshold,
                    criticalThreshold = w.CriticalThreshold
                })
                .ToList();

            await WriteJsonAsync(context, new
            {
                name = dash.Name,
                description = dash.Description,
                updatedAtUtc = dash.UpdatedAtUtc,
                expiresAtUtc = dash.PublicExpiresAtUtc,
                allowTimeRangeSelection = dash.PublicAllowTimeRangeSelection,
                maxTimeRange = maxRange,
                defaultRange = allowedRanges.Contains("15m") ? "15m" : allowedRanges[^1],
                allowedRanges,
                cacheSeconds = Math.Max(5, Math.Min(300, _options.PublicDashboards.CacheDurationSeconds)),
                widgets = safeWidgets
            }).ConfigureAwait(false);
            return;
        }

        // GET /api/public/dashboards/{token}/widgets?range=15m             results of all widgets by their id
        // GET /api/public/dashboards/{token}/widgets/{widgetId}?range=15m  result of one widget
        if (segments.Length is 2 or 3 && segments[1].Equals("widgets", StringComparison.OrdinalIgnoreCase))
        {
            var widgetId = segments.Length == 3 ? Uri.UnescapeDataString(segments[2]).Trim() : null;
            var widgets = dash.Widgets
                .Where(w => IsPublicSafeDataSource(w.DataSource) && (widgetId is null || string.Equals(w.Id, widgetId, StringComparison.Ordinal)))
                .ToList();
            if (widgetId != null && widgets.Count == 0)
            {
                await WriteErrorAsync(context, StatusCodes.Status404NotFound, "Widget not available.").ConfigureAwait(false);
                return;
            }

            var requestedRange = context.Request.Query["range"].ToString().Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(requestedRange))
            {
                requestedRange = allowedRanges.Contains("15m") ? "15m" : allowedRanges[^1];
            }

            if (!dash.PublicAllowTimeRangeSelection && !requestedRange.Equals(allowedRanges.Contains("15m") ? "15m" : allowedRanges[^1], StringComparison.OrdinalIgnoreCase))
            {
                requestedRange = allowedRanges.Contains("15m") ? "15m" : allowedRanges[^1];
            }

            if (!allowedRanges.Contains(requestedRange))
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, $"Time range '{requestedRange}' exceeds allowed public dashboard window ({maxRange}).").ConfigureAwait(false);
                return;
            }

            if (widgetId != null)
            {
                await WriteJsonAsync(context, await GetPublicWidgetResultAsync(dash, widgets[0], requestedRange).WaitAsync(context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
                return;
            }

            // One widget that fails must not leave the whole page empty, so it is reported as missing.
            var results = new Dictionary<string, WidgetQueryResult?>(StringComparer.Ordinal);
            foreach (var group in widgets.Chunk(MaxParallelPublicWidgets))
            {
                var loaded = await Task.WhenAll(group.Select(w => TryGetPublicWidgetResultAsync(dash, w, requestedRange))).WaitAsync(context.RequestAborted).ConfigureAwait(false);
                for (var i = 0; i < group.Length; i++) results[group[i].Id] = loaded[i];
            }
            await WriteJsonAsync(context, new { range = requestedRange, results }).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status404NotFound;
    }

    private async Task<WidgetQueryResult?> TryGetPublicWidgetResultAsync(DashboardDefinition dashboard, DashboardWidgetDefinition widget, string range)
    {
        try
        {
            return await GetPublicWidgetResultAsync(dashboard, widget, range).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
#pragma warning disable CA1848, CA2254 // Failures are rare, so a cached delegate would not pay off.
            _logger.LogError(ex, "Widget {Widget} of the shared dashboard {Dashboard} could not be loaded.", widget.Id, dashboard.Id);
#pragma warning restore CA1848, CA2254
            return null;
        }
    }

    /// <summary>
    /// Returns a result from the cache or calculates it once for all viewers who are waiting for it. The calculation therefore does not
    /// stop when one of them leaves.
    /// </summary>
    private async Task<WidgetQueryResult> GetPublicWidgetResultAsync(DashboardDefinition dashboard, DashboardWidgetDefinition widget, string range)
    {
        var cacheKey = $"{dashboard.Id}|{widget.Id}|{range}";
        var nowUtc = DateTime.UtcNow;
        if (!_publicWidgetCache.TryGetValue(cacheKey, out var entry) || entry.ExpiresAtUtc <= nowUtc)
        {
            RemoveExpiredPublicResults(nowUtc);
            var created = new PublicWidgetCacheEntry
            {
                Result = new Lazy<Task<WidgetQueryResult>>(() => QueryPublicWidgetAsync(dashboard, widget, range)),
                ExpiresAtUtc = nowUtc.AddSeconds(Math.Clamp(_options.PublicDashboards.CacheDurationSeconds, 5, 300))
            };
            entry = _publicWidgetCache.AddOrUpdate(cacheKey, created, (_, existing) => existing.ExpiresAtUtc > nowUtc ? existing : created);
        }

        try
        {
            return await entry.Result.Value.ConfigureAwait(false);
        }
        catch
        {
            _publicWidgetCache.TryRemove(new KeyValuePair<string, PublicWidgetCacheEntry>(cacheKey, entry));
            throw;
        }
    }

    private async Task<WidgetQueryResult> QueryPublicWidgetAsync(DashboardDefinition dashboard, DashboardWidgetDefinition widget, string range)
    {
        using var timeout = new CancellationTokenSource(PublicQueryTimeout);
        var (fromUtc, toUtc) = ResolveRelativeRangeUtc(range, DateTime.UtcNow);
        var result = await _widgetEngine.ExecuteAsync(new WidgetQueryRequest
        {
            DataSource = widget.DataSource,
            WidgetType = widget.Type,
            MetricName = widget.MetricName,
            Category = widget.Category,
            Limit = Math.Min(25, Math.Max(1, widget.Limit)),
            FromUtc = fromUtc,
            ToUtc = toUtc
        }, timeout.Token, dashboard.PublicServices?.ToHashSet(StringComparer.OrdinalIgnoreCase)).ConfigureAwait(false);
        return SanitizePublicWidgetResult(result);
    }

    private void RemoveExpiredPublicResults(DateTime nowUtc)
    {
        if (_publicWidgetCache.Count <= MaxPublicResults) return;
        foreach (var entry in _publicWidgetCache)
        {
            if (entry.Value.ExpiresAtUtc <= nowUtc) _publicWidgetCache.TryRemove(entry);
        }
        if (_publicWidgetCache.Count > MaxPublicResults) _publicWidgetCache.Clear();
    }

    private bool CheckPublicRateLimit(HttpContext context)
    {
        var clientKey = "pub:" + (context.Connection.RemoteIpAddress?.ToString() ?? "local");
        if (_publicRateLimiter.Allow(clientKey)) return true;

        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers["Retry-After"] = "60";
        return false;
    }

    private void ApplyPublicSecurityHeaders(HttpContext context)
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";

        if (!_options.PublicDashboards.AllowIframeEmbedding)
        {
            context.Response.Headers["X-Frame-Options"] = "DENY";
        }
        context.Response.Headers["Content-Security-Policy"] = _options.PublicDashboards.AllowIframeEmbedding
            ? PageContentSecurityPolicy
            : PageContentSecurityPolicy + "; frame-ancestors 'none'";
    }

    private async Task<DashboardDefinition?> FindActivePublicDashboardAsync(string token, CancellationToken ct)
    {
        var all = await _store.GetDashboardsAsync(ct).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        DashboardDefinition? matched = null;

        // Constant-time scan across public dashboards to avoid timing side-channels
        for (var i = 0; i < all.Count; i++)
        {
            var d = all[i];
            if (!d.IsPublic || string.IsNullOrEmpty(d.PublicToken)) continue;
            var candidateHash = SHA256.HashData(Encoding.UTF8.GetBytes(d.PublicToken));
            if (CryptographicOperations.FixedTimeEquals(tokenHash, candidateHash))
            {
                matched = d;
            }
        }

        if (matched is null) return null;
        if (matched.PublicExpiresAtUtc.HasValue && matched.PublicExpiresAtUtc.Value <= now) return null;
        return matched;
    }

    internal static bool IsPublicSafeDataSource(WidgetDataSource source)
        => source switch
        {
            // Strictly block raw logs, raw traces, stack traces, internal SQL/Redis dependencies, and alert messages
            WidgetDataSource.RecentLogs => false,
            WidgetDataSource.RecentTraces => false,
            WidgetDataSource.ExceptionBreakdown => false,
            WidgetDataSource.ActiveAlerts => false,
            WidgetDataSource.DependencyBreakdown => false,
            _ => true
        };

    private static WidgetQueryResult SanitizePublicWidgetResult(WidgetQueryResult raw)
    {
        var clean = new WidgetQueryResult
        {
            DataSource = raw.DataSource,
            PrimaryValue = raw.PrimaryValue,
            SecondaryValue = raw.SecondaryValue,
            Unit = raw.Unit,
            Summary = raw.Summary,
            Columns = raw.Columns.Where(c => !IsSensitivePublicColumn(c)).ToList(),
            Points = new List<WidgetSeriesPoint>(raw.Points.Count),
            Rows = new List<Dictionary<string, string>>(raw.Rows.Count)
        };

        for (var i = 0; i < raw.Points.Count; i++)
        {
            var p = raw.Points[i];
            var safeMeta = new Dictionary<string, string>();
            // Preserve only non-identifying numeric heatmap bucket counts
            if (p.Metadata != null && p.Metadata.TryGetValue("slow", out var slowVal))
            {
                safeMeta["slow"] = slowVal;
            }
            if (p.Metadata != null && p.Metadata.TryGetValue("key", out var captionKey))
            {
                safeMeta["key"] = captionKey;
            }
            clean.Points.Add(new WidgetSeriesPoint
            {
                TimestampUtc = p.TimestampUtc,
                Label = p.Label,
                Value = p.Value,
                SecondaryValue = p.SecondaryValue,
                Category = p.Category,
                Metadata = safeMeta
            });
        }

        for (var i = 0; i < raw.Rows.Count; i++)
        {
            var srcRow = raw.Rows[i];
            var dstRow = new Dictionary<string, string>(srcRow.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in srcRow)
            {
                if (!IsSensitivePublicColumn(kv.Key))
                {
                    dstRow[kv.Key] = kv.Value;
                }
            }
            clean.Rows.Add(dstRow);
        }

        return clean;
    }

    private static bool IsSensitivePublicColumn(string colName)
        => colName.Equals("TraceId", StringComparison.OrdinalIgnoreCase) ||
           colName.Equals("SpanId", StringComparison.OrdinalIgnoreCase) ||
           colName.Equals("InstanceId", StringComparison.OrdinalIgnoreCase) ||
           colName.Equals("Message", StringComparison.OrdinalIgnoreCase) ||
           colName.Equals("Exception", StringComparison.OrdinalIgnoreCase);

    private static string GeneratePublicToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(24); // 192 bits of cryptographic entropy
        var b64Url = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return "pub_" + b64Url;
    }

    private static string ClampPublicRangeCode(string? requested, string serverCeiling)
    {
        var ceilingIdx = FindRangeIndex(serverCeiling, defaultIdx: PublicTimeRangeLadder.Length - 1);
        var reqIdx = FindRangeIndex(requested, defaultIdx: Math.Min(7, ceilingIdx)); // default 24h
        return PublicTimeRangeLadder[Math.Min(reqIdx, ceilingIdx)].Code;
    }

    private static List<string> GetAllowedPublicRanges(string maxRangeCode)
    {
        var maxIdx = FindRangeIndex(maxRangeCode, defaultIdx: 7);
        var list = new List<string>(maxIdx + 1);
        for (var i = 0; i <= maxIdx; i++)
        {
            list.Add(PublicTimeRangeLadder[i].Code);
        }
        return list;
    }

    private static int FindRangeIndex(string? code, int defaultIdx)
    {
        if (string.IsNullOrWhiteSpace(code)) return defaultIdx;
        var norm = code.Trim().ToLowerInvariant();
        for (var i = 0; i < PublicTimeRangeLadder.Length; i++)
        {
            if (PublicTimeRangeLadder[i].Code == norm) return i;
        }
        return defaultIdx;
    }

    private void InvalidatePublicDashboardCache(string dashboardId)
    {
        var prefix = dashboardId + "|";
        foreach (var key in _publicWidgetCache.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _publicWidgetCache.TryRemove(key, out _);
            }
        }
    }
}
