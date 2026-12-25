using System.Diagnostics;
using RuntimeLens.Options;
using RuntimeLens.Tracing;

namespace RuntimeLens.Collectors;

/// <summary>
/// Records activities published by client libraries as RuntimeLens spans.
/// </summary>
internal sealed class ActivityTelemetryListener : IDisposable
{
    private readonly RuntimeLensEngine _engine;
    private readonly ActivitySpanConverter _converter;
    private readonly ActivityListener _listener;
    private readonly HashSet<string> _exactNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _prefixes = new();

    public ActivityTelemetryListener(RuntimeLensEngine engine, RuntimeLensOptions options)
    {
        _engine = engine;
        _converter = new ActivitySpanConverter(engine);

        foreach (var name in options.Instrumentation.ActivitySources)
        {
            if (name.EndsWith("*", StringComparison.Ordinal)) _prefixes.Add(name.Substring(0, name.Length - 1));
            else _exactNames.Add(name);
        }

        _listener = new ActivityListener
        {
            ShouldListenTo = source => IsTracked(source.Name),
            Sample = SampleContext,
            SampleUsingParentId = SampleParentId,
            ActivityStarted = OnStarted,
            ActivityStopped = OnStopped
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public bool IsTracked(string sourceName)
    {
        if (sourceName.Length == 0 || sourceName == RuntimeLensActivityContext.ActivitySourceName) return false;
        if (_exactNames.Contains(sourceName)) return true;
        foreach (var prefix in _prefixes)
        {
            if (sourceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private ActivitySamplingResult SampleContext(ref ActivityCreationOptions<ActivityContext> options) => Decide(options.Source);

    private ActivitySamplingResult SampleParentId(ref ActivityCreationOptions<string> options) => Decide(options.Source);

    // AllData populates tags without setting the W3C "sampled" flag, so downstream OpenTelemetry samplers are not influenced.
    private ActivitySamplingResult Decide(ActivitySource source)
        => _engine.CanCaptureDependency() && !IsReportedByOrm(source) ? ActivitySamplingResult.AllData : ActivitySamplingResult.None;

    // EF Core reports its commands itself, so the activity of the underlying driver would count every query twice.
    private static bool IsReportedByOrm(ActivitySource source)
        => RuntimeLensActivityContext.IsSqlProviderSuppressed && ActivitySpanConverter.IsRelationalDriver(source.Name);

    private void OnStarted(Activity activity)
    {
        try
        {
            if (!_engine.CanCaptureDependency()) return;
            if (IsReportedByOrm(activity.Source))
            {
                // Another listener requested the activity; remember the decision because some drivers stop it much later.
                ActivityMarkers.MarkCoveredByOrm(activity);
                return;
            }
            ActivityMarkers.Claim(activity, this, _engine);

            if (activity.Kind == ActivityKind.Consumer && activity.ParentSpanId == default)
            {
                foreach (var link in activity.Links)
                {
                    ActivityMarkers.SetLinkedParent(activity, link.Context);
                    break;
                }
            }
        }
        catch
        {
            // Never affect the instrumented library
        }
    }

    private void OnStopped(Activity activity)
    {
        try
        {
            if (ActivityMarkers.IsOwnedBy(activity, this)) _converter.Capture(activity);
        }
        catch
        {
            // Never affect the instrumented library
        }
    }

    public void Dispose() => _listener.Dispose();
}
