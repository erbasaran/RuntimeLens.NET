using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Options;
using RuntimeLens.Abstractions;
using RuntimeLens.Options;
using RuntimeLens.Utils;

namespace RuntimeLens.Collectors;

/// <summary>
/// Subscribes to DiagnosticListener sources to capture HTTP, SQL, and Redis telemetry automatically without code modifications.
/// </summary>
public sealed class DiagnosticSourceListener : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private readonly IRuntimeLens _engine;
    private readonly FilterOptions _filterOptions;
    private readonly List<IDisposable> _subscriptions = new();

    public DiagnosticSourceListener(IRuntimeLens engine, IOptions<RuntimeLensOptions>? options = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _filterOptions = options?.Value.Filters ?? new FilterOptions();
    }

    public void Subscribe()
    {
        _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
    }

    public void OnNext(DiagnosticListener value)
    {
        if (value.Name is "HttpHandlerDiagnosticListener" 
            or "SqlClientDiagnosticListener" 
            or "Microsoft.Data.SqlClient" 
            or "StackExchange.Redis")
        {
            _subscriptions.Add(value.Subscribe(this));
        }
    }

    public void OnNext(KeyValuePair<string, object?> pair)
    {
        try
        {
            var key = pair.Key;
            var value = pair.Value;
            if (value is null) return;

            // 1. Outgoing HTTP Client Requests
            if (key.Contains("HttpRequestOut.Stop"))
            {
                var request = GetProperty<object>(value, "Request");
                var response = GetProperty<object>(value, "Response");

                if (request != null)
                {
                    var method = GetProperty<object>(request, "Method")?.ToString() ?? "GET";
                    var url = GetProperty<object>(request, "RequestUri")?.ToString() ?? string.Empty;

                    // Exclude DevTools noise, favicons, HotReload, and RuntimeLens internal dashboard requests
                    if (IsIgnoredUrl(url)) return;

                    var statusCode = response != null ? (int)(GetProperty<object>(response, "StatusCode") ?? 200) : 200;

                    using var scope = _engine.StartScope($"HTTP {method} {url}", category: "HTTP");
                    scope.AddTag("http.client.method", method);
                    scope.AddTag("http.client.url", url);
                    scope.AddTag("http.client.status_code", statusCode.ToString());
                    _engine.RecordMetric("http.client.request", 1, "count");
                }
            }
            // 2. SqlClient Database Queries (Microsoft.Data.SqlClient / System.Data.SqlClient)
            else if (key.Contains("WriteCommandAfter") || key.EndsWith(".CommandAfter", StringComparison.OrdinalIgnoreCase))
            {
                var command = GetProperty<object>(value, "Command");
                if (command != null)
                {
                    var commandText = GetProperty<string>(command, "CommandText") ?? "SQL Command";
                    var database = GetProperty<string>(command, "Database") ?? string.Empty;

                    using var scope = _engine.StartScope($"SQL Query", category: "SQL");
                    scope.AddTag("db.statement", commandText);
                    if (!string.IsNullOrEmpty(database))
                    {
                        scope.AddTag("db.name", database);
                    }
                    _engine.RecordMetric("db.client.query", 1, "count");
                }
            }
            // 3. StackExchange.Redis Commands
            else if (key.StartsWith("StackExchange.Redis", StringComparison.OrdinalIgnoreCase))
            {
                var command = GetProperty<string>(value, "Command") ?? "Redis Command";
                using var scope = _engine.StartScope($"REDIS {command}", category: "REDIS");
                scope.AddTag("redis.command", command);
                _engine.RecordMetric("redis.client.command", 1, "count");
            }
        }
        catch
        {
            // Ignore listener reflection or payload extraction errors gracefully to prevent application impact
        }
    }

    private bool IsIgnoredUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return true;

        if (NoiseFilter.IsNoisePath(url)) return true;

        if (url.Contains("/runtimelens", StringComparison.OrdinalIgnoreCase)) return true;

        if (_filterOptions.IgnoredPaths.Any(p => url.Contains(p, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

#if NET6_0_OR_GREATER
    [UnconditionalSuppressMessage("Trimming", "IL2075:ReflectionToHeader", Justification = "DiagnosticListener payload inspection requires dynamic property access.")]
#endif
    private static T? GetProperty<T>(object target, string propertyName)
    {
        if (target is null) return default;
        var prop = target.GetType().GetProperty(propertyName);
        if (prop != null)
        {
            var val = prop.GetValue(target);
            if (val is T typedVal) return typedVal;
            if (val != null)
            {
                try { return (T)Convert.ChangeType(val, typeof(T)); } catch { }
            }
        }
        return default;
    }

    public void OnCompleted() { }
    public void OnError(Exception error) { }

    public void Dispose()
    {
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
    }
}
