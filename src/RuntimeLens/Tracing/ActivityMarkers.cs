using System.Diagnostics;

namespace RuntimeLens.Tracing;

/// <summary>
/// Annotates activities that RuntimeLens records as spans so that nested collectors can resolve parents and avoid duplicates.
/// </summary>
internal static class ActivityMarkers
{
    private const string MarkerKey = "runtimelens.marker";

    private sealed class Marker
    {
        public string? SpanId { get; set; }
        public string? TraceId { get; set; }
        public string? RemoteParentSpanId { get; set; }
        public Exception? Exception { get; set; }
        public object? Owner { get; set; }
        public RuntimeLensEngine? Engine { get; set; }
        public bool Captured { get; set; }
        public bool IsScope { get; set; }
        public bool IsCoveredByOrm { get; set; }
    }

    /// <summary>
    /// Marks the activity that carries the identifiers of a <see cref="RuntimeLensScope"/>.
    /// </summary>
    public static void MarkScope(Activity activity, RuntimeLensEngine engine)
    {
        var marker = GetOrCreate(activity);
        marker.Engine = engine;
        marker.Captured = true;
        marker.IsScope = true;
    }

    public static bool IsScope(Activity activity) => Get(activity) is { IsScope: true };

    /// <summary>
    /// Assigns the activity to the first collector that observes it. Several listeners (the built-in one and the
    /// OpenTelemetry bridge) can see the same activity, but only its owner records it.
    /// </summary>
    public static void Claim(Activity activity, object owner, RuntimeLensEngine engine)
    {
        var marker = GetOrCreate(activity);
        if (marker.Captured) return;
        marker.Owner = owner;
        marker.Engine = engine;
        marker.Captured = true;
    }

    /// <summary>
    /// Returns <c>true</c> when the activity belongs to a trace of another engine. Listeners are process-wide, so with several hosts
    /// in one process every engine sees the operations of all of them.
    /// </summary>
    public static bool BelongsToOtherEngine(Activity? activity, RuntimeLensEngine engine)
    {
        for (var current = activity; current != null; current = current.Parent)
        {
            if (Get(current)?.Engine is { } owner) return !ReferenceEquals(owner, engine);
        }
        return false;
    }

    public static bool IsOwnedBy(Activity activity, object owner) => Get(activity) is { } marker && ReferenceEquals(marker.Owner, owner);

    /// <summary>
    /// Marks a database activity whose command is reported by EF Core. The decision is taken when the activity starts because
    /// some drivers only stop it once the result set is closed.
    /// </summary>
    public static void MarkCoveredByOrm(Activity activity) => GetOrCreate(activity).IsCoveredByOrm = true;

    public static bool IsCoveredByOrm(Activity activity) => Get(activity) is { IsCoveredByOrm: true };

    public static bool IsCaptured(Activity activity) => Get(activity) is { Captured: true };

    /// <summary>
    /// Overrides the span identifier reported for a client activity with the identifier that was propagated on the wire.
    /// </summary>
    public static void SetWireSpanId(Activity activity, string spanId) => GetOrCreate(activity).SpanId = spanId;

    public static string GetSpanId(Activity activity) => Get(activity)?.SpanId ?? activity.SpanId.ToHexString();

    /// <summary>
    /// Joins a consumer activity that only references its producer through a link into the producer's trace.
    /// </summary>
    public static void SetLinkedParent(Activity activity, ActivityContext producer)
    {
        var marker = GetOrCreate(activity);
        marker.TraceId = producer.TraceId.ToHexString();
        marker.RemoteParentSpanId = producer.SpanId.ToHexString();
    }

    public static string GetTraceId(Activity activity) => Get(activity)?.TraceId ?? activity.TraceId.ToHexString();

    public static string GetRemoteParentSpanId(Activity activity)
        => Get(activity)?.RemoteParentSpanId ?? (activity.ParentSpanId != default ? activity.ParentSpanId.ToHexString() : string.Empty);

    public static void SetException(Activity activity, Exception exception) => GetOrCreate(activity).Exception = exception;

    public static Exception? GetException(Activity activity) => Get(activity)?.Exception;

    private static Marker? Get(Activity activity) => activity.GetCustomProperty(MarkerKey) as Marker;

    private static Marker GetOrCreate(Activity activity)
    {
        if (Get(activity) is { } existing) return existing;
        var marker = new Marker();
        activity.SetCustomProperty(MarkerKey, marker);
        return marker;
    }
}
