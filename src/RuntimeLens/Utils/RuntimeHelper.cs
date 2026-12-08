using System.Diagnostics;

namespace RuntimeLens.Utils;

internal static class RuntimeHelper
{
    private static readonly double TimestampToMilliseconds = 1000.0 / Stopwatch.Frequency;

#if !NET6_0_OR_GREATER
    [ThreadStatic]
    private static Random? t_random;
#endif

    public static double GetRandomDouble()
    {
#if NET6_0_OR_GREATER
        return Random.Shared.NextDouble();
#else
        t_random ??= new Random();
        return t_random.NextDouble();
#endif
    }

    public static long GetAllocatedBytesForCurrentThread()
    {
#if NETCOREAPP3_0_OR_GREATER || NET5_0_OR_GREATER
        return GC.GetAllocatedBytesForCurrentThread();
#else
        return GC.GetTotalMemory(false);
#endif
    }

    public static long GetTimestamp() => Stopwatch.GetTimestamp();

    public static double GetElapsedMilliseconds(long startTimestamp)
    {
        var delta = Stopwatch.GetTimestamp() - startTimestamp;
        return delta > 0 ? delta * TimestampToMilliseconds : 0.0;
    }

    public static bool ContainsIgnoreCase(string? source, string? value)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(value))
            return false;

        return source!.IndexOf(value!, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public static bool MatchesPathPrefix(string? path, string? prefix)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(prefix))
            return false;

        var normalizedPrefix = prefix!.TrimEnd('/');
        if (normalizedPrefix.Length == 0)
            return true;

        if (!path!.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        return path.Length == normalizedPrefix.Length || path[normalizedPrefix.Length] == '/';
    }

    public static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || maxLength <= 0 || value!.Length <= maxLength)
            return value ?? string.Empty;

        return value.Substring(0, maxLength) + "...";
    }
}
