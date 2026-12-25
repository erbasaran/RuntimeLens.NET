namespace RuntimeLens.Utils;

/// <summary>
/// Runs CPU-bound background work with lower priority until it is disposed, so that threads which serve requests always go first.
/// The priority belongs to the thread: enter and dispose must not have an await between them.
/// </summary>
internal readonly struct BackgroundPriority : IDisposable
{
    private readonly ThreadPriority _previous;

    private BackgroundPriority(ThreadPriority previous) => _previous = previous;

    public static BackgroundPriority Enter()
    {
        var thread = Thread.CurrentThread;
        var previous = thread.Priority;
        if (previous > ThreadPriority.BelowNormal) thread.Priority = ThreadPriority.BelowNormal;
        return new BackgroundPriority(previous);
    }

    public void Dispose()
    {
        if (_previous > ThreadPriority.BelowNormal) Thread.CurrentThread.Priority = _previous;
    }
}
