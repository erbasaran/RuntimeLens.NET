namespace RuntimeLens.Utils;

/// <summary>
/// High-performance filter utility detecting and excluding browser DevTools, favicon, hot reload, and system noise requests.
/// </summary>
public static class NoiseFilter
{
    public static bool IsNoisePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;

        var lower = path!.ToLowerInvariant();

        // 1. Chrome / Edge DevTools & System Noise
        if (lower.Contains(".well-known/") ||
            lower.Contains("com.chrome.devtools") ||
            lower.Contains("chrome-extension://") ||
            lower.Contains("moz-extension://"))
        {
            return true;
        }

        // 2. Favicons & Browser Icons
        if (lower.Contains("/favicon") ||
            lower.EndsWith(".ico") ||
            lower.Contains("apple-touch-icon") ||
            lower.Contains("android-chrome"))
        {
            return true;
        }

        // 3. Hot Reload & Browser Link Dev Tool Requests
        if (lower.Contains("/getscripttag") ||
            lower.Contains("/browserlink") ||
            lower.Contains("/vs/browserlink") ||
            lower.Contains("/aspnetcore-browser-refresh"))
        {
            return true;
        }

        // 4. Source Maps
        if (lower.EndsWith(".map") || lower.EndsWith(".css.map") || lower.EndsWith(".js.map"))
        {
            return true;
        }

        return false;
    }
}
