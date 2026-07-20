namespace RuntimeLens.Utils;

internal static class RuntimeHelper
{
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
}
