namespace RuntimeLens.Tracing;

/// <summary>
/// Position of an automatically collected operation within a trace.
/// </summary>
internal readonly struct DependencyContext
{
    public DependencyContext(string traceId, string spanId, string parentSpanId, RuntimeLensScope? scope, bool hasLocalParent)
    {
        TraceId = traceId;
        SpanId = spanId;
        ParentSpanId = parentSpanId;
        Scope = scope;
        HasLocalParent = hasLocalParent;
    }

    public string TraceId { get; }

    /// <summary>Identifier propagated to the remote side, or empty when one is generated on capture.</summary>
    public string SpanId { get; }
    public string ParentSpanId { get; }
    public RuntimeLensScope? Scope { get; }
    public bool HasLocalParent { get; }

    /// <summary>Returns the context with a new span identifier that can be propagated before the operation completes.</summary>
    public DependencyContext WithNewSpanId() => new(TraceId, RuntimeLensActivityContext.NewSpanId(), ParentSpanId, Scope, HasLocalParent);
}

/// <summary>
/// Collector state bound to the lifetime of a scope.
/// </summary>
internal interface IScopeAttachment
{
    /// <summary>Called right before the scope is sealed, while child operations can still be attached.</summary>
    void OnScopeCompleting();
}
