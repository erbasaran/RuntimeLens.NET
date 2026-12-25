using System.Diagnostics;

namespace RuntimeLens.Tracing;

/// <summary>
/// Manages W3C <see cref="ActivitySource"/> correlation and instrumentation suppression. Suppression prevents duplicate
/// spans when dedicated integrations are active and keeps RuntimeLens' own storage and notification traffic out of the telemetry.
/// </summary>
public static class RuntimeLensActivityContext
{
    public const string ActivitySourceName = "RuntimeLens";
    public static readonly ActivitySource Source = new(ActivitySourceName, typeof(RuntimeLensActivityContext).Assembly.GetName().Version?.ToString(3));

    [Flags]
    private enum Suppression
    {
        None = 0,
        Sql = 1,
        Redis = 2,
        Http = 4,
        Logging = 8,
        SqlProvider = 16,
        All = Sql | Redis | Http | Logging | SqlProvider | 32
    }

    private static readonly AsyncLocal<Suppression> Current = new();

    public static bool IsSqlSuppressed => (Current.Value & Suppression.Sql) != 0;
    public static bool IsRedisSuppressed => (Current.Value & Suppression.Redis) != 0;
    public static bool IsHttpSuppressed => (Current.Value & Suppression.Http) != 0;
    public static bool IsLoggingSuppressed => (Current.Value & Suppression.Logging) != 0;

    /// <summary>
    /// <c>true</c> while all automatic instrumentation is disabled for the current execution context.
    /// </summary>
    public static bool IsInstrumentationSuppressed => (Current.Value & Suppression.All) == Suppression.All;

    internal static bool IsSqlProviderSuppressed => (Current.Value & (Suppression.Sql | Suppression.SqlProvider)) != 0;

    public static IDisposable SuppressSqlDiagnosticListener() => new SuppressionScope(Suppression.Sql);
    public static IDisposable SuppressRedisDiagnosticListener() => new SuppressionScope(Suppression.Redis);
    public static IDisposable SuppressHttpDiagnosticListener() => new SuppressionScope(Suppression.Http);
    public static IDisposable SuppressLogging() => new SuppressionScope(Suppression.Logging);

    /// <summary>
    /// Disables every automatic RuntimeLens collector for the current execution context until the returned scope is disposed.
    /// Use it around infrastructure calls that must not appear in traces.
    /// </summary>
    public static IDisposable SuppressInstrumentation() => new SuppressionScope(Suppression.All);

    /// <summary>
    /// Marks the ADO.NET provider as covered by a higher-level collector (EF Core) for the duration of a single command.
    /// </summary>
    internal static void SetSqlProviderSuppressed(bool suppressed)
    {
        var current = Current.Value;
        var next = suppressed ? current | Suppression.SqlProvider : current & ~Suppression.SqlProvider;
        if (next != current) Current.Value = next;
    }

    public static (string TraceId, string SpanId, string ParentSpanId, Dictionary<string, string> Baggage) ExtractCurrentIds()
    {
        var activity = Activity.Current;
        if (activity != null && activity.IdFormat == ActivityIdFormat.W3C)
        {
            return (
                activity.TraceId.ToHexString(),
                activity.SpanId.ToHexString(),
                activity.ParentSpanId != default ? activity.ParentSpanId.ToHexString() : string.Empty,
                ExtractBaggage(activity) ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }

        return (NewTraceId(), NewSpanId(), string.Empty, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    }

    internal static string NewTraceId() => ActivityTraceId.CreateRandom().ToHexString();

    internal static string NewSpanId() => ActivitySpanId.CreateRandom().ToHexString();

    /// <summary>Returns the baggage of an activity, or <c>null</c> when there is none, which is the case for most requests.</summary>
    internal static Dictionary<string, string>? ExtractBaggage(Activity? activity)
    {
        if (activity is null) return null;

        Dictionary<string, string>? baggage = null;
        foreach (var kv in activity.Baggage)
        {
            if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null)
            {
                (baggage ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))[kv.Key] = kv.Value;
            }
        }

        return baggage;
    }

    private sealed class SuppressionScope : IDisposable
    {
        private readonly Suppression _previous;
        private bool _disposed;

        public SuppressionScope(Suppression flags)
        {
            _previous = Current.Value;
            Current.Value = _previous | flags;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Current.Value = _previous;
        }
    }
}
