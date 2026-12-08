using System;

namespace RuntimeLens.Utils;

/// <summary>
/// Zero-allocation filter utility detecting and excluding browser DevTools, favicon, hot reload,
/// and system noise requests.
/// </summary>
public static class NoiseFilter
{
    public static bool IsNoisePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;

        var p = path!;

        // 1. Chrome / Edge DevTools & System Noise
        if (Contains(p, ".well-known/") ||
            Contains(p, "com.chrome.devtools") ||
            Contains(p, "chrome-extension://") ||
            Contains(p, "moz-extension://"))
        {
            return true;
        }

        // 2. Favicons & Browser Icons
        if (Contains(p, "/favicon") ||
            p.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) ||
            Contains(p, "apple-touch-icon") ||
            Contains(p, "android-chrome"))
        {
            return true;
        }

        // 3. Hot Reload & Browser Link Dev Tool Requests
        if (Contains(p, "/getscripttag") ||
            Contains(p, "/browserlink") ||
            Contains(p, "/vs/browserlink") ||
            Contains(p, "/aspnetcore-browser-refresh"))
        {
            return true;
        }

        // 4. Source Maps
        if (p.EndsWith(".map", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool Contains(string source, string value)
        => source.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
}
