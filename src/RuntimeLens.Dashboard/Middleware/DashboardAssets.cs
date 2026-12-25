using System.Collections.Concurrent;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RuntimeLens.Dashboard.Localization;

namespace RuntimeLens.Dashboard.Middleware;

/// <summary>
/// Embedded files of the single-page application. They are compressed once per process and addressed by a content hash,
/// so browsers download them only after an update. The translations only contain the languages that the dashboard offers.
/// </summary>
internal sealed class DashboardAssets
{
    private static readonly ConcurrentDictionary<string, DashboardAssets> Cache = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Paths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/assets/styles.css", "/assets/app.js", "/assets/boot.js", "/assets/icon.png", "/favicon.ico"
    };

    private readonly Dictionary<string, DashboardAsset> _assets = new(StringComparer.OrdinalIgnoreCase);

    public static DashboardAssets ForLanguages(IReadOnlyList<DashboardLanguageInfo> languages)
        => Cache.GetOrAdd(string.Join(',', languages.Select(l => l.Code)), _ => new DashboardAssets(languages));

    /// <summary>Version that is appended to asset addresses.</summary>
    public string Version { get; }

    public string Html { get; }

    private DashboardAssets(IReadOnlyList<DashboardLanguageInfo> languages)
    {
        var assembly = typeof(DashboardAssets).Assembly;
        Html = Encoding.UTF8.GetString(Load(assembly, "index.html"));
        Add("/assets/styles.css", "text/css; charset=utf-8", Load(assembly, "styles.css"));
        Add("/assets/app.js", "application/javascript; charset=utf-8", Load(assembly, "app.js"));
        Add("/assets/boot.js", "application/javascript; charset=utf-8", CreateBootScript(languages));

        var icon = new DashboardAsset("image/png", Load(assembly, "icon.png"), compressible: false);
        _assets["/assets/icon.png"] = icon;
        _assets["/favicon.ico"] = icon;

        Version = Hash(_assets.Values.Distinct().SelectMany(a => Encoding.ASCII.GetBytes(a.ETag)).ToArray());
    }

    public DashboardAsset? Find(string relativePath) => _assets.GetValueOrDefault(relativePath);

    public static bool IsAssetPath(string relativePath) => Paths.Contains(relativePath);

    internal static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content), 0, 8).ToLowerInvariant();

    private void Add(string path, string contentType, byte[] content) => _assets[path] = new DashboardAsset(contentType, content, compressible: true);

    private static byte[] Load(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream("RuntimeLens.Dashboard.Assets." + name)
            ?? throw new InvalidOperationException($"The embedded dashboard asset '{name}' is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>Applies the stored theme before the first paint and provides the translations.</summary>
    private static byte[] CreateBootScript(IReadOnlyList<DashboardLanguageInfo> languages)
    {
        using var output = new MemoryStream();
        output.Write("""
            (function(){try{var e=document.documentElement,t=localStorage.getItem('runtimelens.theme');if(t==='light'||t==='dark')e.setAttribute('data-theme',t);}catch(_){}})();
            window.__RUNTIMELENS_I18N__=
            """u8);
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            foreach (var language in languages)
            {
                writer.WriteStartObject(language.Code);
                foreach (var entry in DashboardLocalization.GetAll(language.Code)) writer.WriteString(entry.Key, entry.Value);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        output.Write(";"u8);
        return output.ToArray();
    }
}

internal sealed class DashboardAsset(string contentType, byte[] content, bool compressible)
{
    private readonly Lazy<byte[]> _brotli = new(() => Compress(content, stream => new BrotliStream(stream, CompressionLevel.Optimal, leaveOpen: true)));
    private readonly Lazy<byte[]> _gzip = new(() => Compress(content, stream => new GZipStream(stream, CompressionLevel.Optimal, leaveOpen: true)));

    public string ContentType { get; } = contentType;

    public string ETag { get; } = "\"" + DashboardAssets.Hash(content) + "\"";

    /// <summary>Selects the smallest representation the client accepts.</summary>
    public (byte[] Content, string? Encoding) GetRepresentation(string acceptEncoding)
    {
        if (!compressible) return (content, null);
        if (Accepts(acceptEncoding, "br")) return (_brotli.Value, "br");
        return Accepts(acceptEncoding, "gzip") ? (_gzip.Value, "gzip") : (content, null);
    }

    private static bool Accepts(string header, string encoding)
    {
        foreach (var candidate in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = candidate.Split(';', StringSplitOptions.TrimEntries);
            if (parts[0].Equals(encoding, StringComparison.OrdinalIgnoreCase)) return parts.Length == 1 || parts[1] is not ("q=0" or "q=0.0");
        }
        return false;
    }

    private static byte[] Compress(byte[] content, Func<Stream, Stream> createStream)
    {
        using var output = new MemoryStream(content.Length / 3);
        using (var stream = createStream(output)) stream.Write(content);
        return output.ToArray();
    }
}
