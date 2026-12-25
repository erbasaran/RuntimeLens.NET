using System.Globalization;

namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Creates unique record ids which increase over time. Databases append such keys to the end of the primary key index,
/// while random ids touch a different page for nearly every row.
/// </summary>
internal static class TelemetryId
{
    private static readonly string s_process = Guid.NewGuid().ToString("N").Substring(0, 12);
    private static readonly DateTime s_epoch = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static int s_counter;

    /// <summary>32 hexadecimal digits: milliseconds since 1970 (12), counter of this process (8), and random id of this process (12).</summary>
    public static string New()
    {
        var milliseconds = (DateTime.UtcNow - s_epoch).Ticks / TimeSpan.TicksPerMillisecond;
        var counter = unchecked((uint)Interlocked.Increment(ref s_counter));
#if NET8_0_OR_GREATER
        return string.Create(CultureInfo.InvariantCulture, $"{milliseconds:x12}{counter:x8}{s_process}");
#else
        return milliseconds.ToString("x12", CultureInfo.InvariantCulture) + counter.ToString("x8", CultureInfo.InvariantCulture) + s_process;
#endif
    }
}
