namespace RuntimeLens.Analytics;

internal static class RetentionWindow
{
    /// <summary>Returns the time before which records have expired. Windows longer than the calendar keep everything.</summary>
    public static DateTime GetCutoff(DateTime nowUtc, TimeSpan window)
        => window >= nowUtc - DateTime.MinValue ? DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc) : nowUtc - window;
}
