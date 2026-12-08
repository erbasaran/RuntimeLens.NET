using RuntimeLens.Options;

namespace RuntimeLens.Storage;

/// <summary>
/// Persistent JSON Lines file storage provider (preserved class name for v1.x compatibility).
/// Delegates to the NativeAOT-safe, rotating, append-only <see cref="JsonLinesStorageProvider"/>.
/// </summary>
public sealed class FileStorageProvider : JsonLinesStorageProvider
{
    public FileStorageProvider(StorageOptions options, RetentionOptions? retention = null)
        : base(options, retention)
    {
    }
}
