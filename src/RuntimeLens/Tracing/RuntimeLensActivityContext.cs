using System.Diagnostics;

namespace RuntimeLens.Tracing;

/// <summary>
/// Manages W3C <see cref="ActivitySource"/> correlation and duplicate instrumentation suppression
/// when dedicated EF Core, Redis, or OpenTelemetry integrations are active.
/// </summary>
public static class RuntimeLensActivityContext
{
    public const string ActivitySourceName = "RuntimeLens";
    public static readonly ActivitySource Source = new(ActivitySourceName, "2.0.0");

    private static readonly AsyncLocal<int> SqlSuppressionDepth = new();
    private static readonly AsyncLocal<int> RedisSuppressionDepth = new();
    private static readonly AsyncLocal<int> HttpSuppressionDepth = new();
    private static readonly AsyncLocal<int> LoggingSuppressionDepth = new();

    public static bool IsSqlSuppressed => SqlSuppressionDepth.Value > 0;
    public static bool IsRedisSuppressed => RedisSuppressionDepth.Value > 0;
    public static bool IsHttpSuppressed => HttpSuppressionDepth.Value > 0;
    public static bool IsLoggingSuppressed => LoggingSuppressionDepth.Value > 0;

    public static IDisposable SuppressSqlDiagnosticListener() => new SuppressionScope(SqlSuppressionDepth);
    public static IDisposable SuppressRedisDiagnosticListener() => new SuppressionScope(RedisSuppressionDepth);
    public static IDisposable SuppressHttpDiagnosticListener() => new SuppressionScope(HttpSuppressionDepth);
    public static IDisposable SuppressLogging() => new SuppressionScope(LoggingSuppressionDepth);

    public static (string TraceId, string SpanId, string ParentSpanId, Dictionary<string, string> Baggage) ExtractCurrentIds()
    {
        var activity = Activity.Current;
        if (activity != null && activity.IdFormat == ActivityIdFormat.W3C)
        {
            var baggage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in activity.Baggage)
            {
                if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null)
                {
                    baggage[kv.Key] = kv.Value;
                }
            }

            return (
                activity.TraceId.ToString(),
                activity.SpanId.ToString(),
                activity.ParentSpanId != default ? activity.ParentSpanId.ToString() : string.Empty,
                baggage);
        }

        return (
            Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString("N").Substring(0, 16),
            string.Empty,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    }

    private sealed class SuppressionScope : IDisposable
    {
        private readonly AsyncLocal<int> _slot;
        private bool _disposed;

        public SuppressionScope(AsyncLocal<int> slot)
        {
            _slot = slot;
            _slot.Value = _slot.Value + 1;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _slot.Value = Math.Max(0, _slot.Value - 1);
        }
    }
}
