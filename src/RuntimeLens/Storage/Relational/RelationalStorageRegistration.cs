#if NET8_0_OR_GREATER
using RuntimeLens.Options;

namespace RuntimeLens.Storage.Relational;

internal static class RelationalStorageRegistration
{
    /// <summary>
    /// Adjusts the pipeline for a store behind a network connection. Short outages (failover, restart, deployment) are bridged
    /// by the bounded queue instead of discarding batches after a few milliseconds.
    /// </summary>
    public static void Configure(RuntimeLensOptions options, RuntimeLensStorageProvider provider)
    {
        options.Storage.Provider = provider;
        options.Pipeline.MaxRetryAttempts = Math.Max(options.Pipeline.MaxRetryAttempts, 10);
    }
}
#endif
