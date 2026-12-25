namespace RuntimeLens.Utils;

/// <summary>
/// Replaces volatile URL path segments (identifiers, GUIDs, hashes) with placeholders so that endpoints and outbound
/// calls can be grouped without exploding metric cardinality.
/// </summary>
internal static class PathNormalizer
{
    private const int MaxSegments = 12;

    public static string Normalize(string? path)
    {
        if (string.IsNullOrEmpty(path) || path == "/") return "/";

        var needsWork = path!.Length > 120;
        if (!needsWork)
        {
            foreach (var c in path)
            {
                if ((c >= '0' && c <= '9') || c == '@' || c == '%')
                {
                    needsWork = true;
                    break;
                }
            }
        }

        if (!needsWork) return path;

        var segments = path.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            segments[i] = NormalizeSegment(segments[i]);
        }

        return segments.Length > MaxSegments
            ? string.Join("/", segments, 0, MaxSegments) + "/..."
            : string.Join("/", segments);
    }

    private static string NormalizeSegment(string segment)
    {
        if (segment.Length == 0) return segment;
        if (long.TryParse(segment, out _)) return "{id}";
        if (segment.Length >= 32 && Guid.TryParse(segment, out _)) return "{guid}";
        if (segment.IndexOf('@') >= 0) return "{id}";

        var digits = 0;
        var hexOnly = true;
        foreach (var c in segment)
        {
            if (c >= '0' && c <= '9') digits++;
            else if (!((c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F') || c == '-')) hexOnly = false;
        }

        if (hexOnly && digits > 0 && segment.Length >= 12) return "{id}";
        if (segment.Length >= 24 && digits >= 4) return "{id}";
        if (digits >= 6 && digits * 2 >= segment.Length) return "{id}";
        return segment;
    }
}
