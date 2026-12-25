namespace RuntimeLens.Storage.Relational;

/// <summary>
/// Removes characters that database servers reject. A single malformed value would otherwise fail a whole batch.
/// </summary>
internal static class SqlText
{
    public static string Clean(string? value, int maxLength)
    {
        var text = PayloadCodec.Truncate(value, maxLength);
        for (var i = 0; i < text.Length; i++)
        {
            if (IsInvalid(text, i, out _)) return Rebuild(text, i);
        }
        return text;
    }

    private static string Rebuild(string text, int firstInvalid)
    {
        var buffer = text.ToCharArray();
        var length = firstInvalid;
        for (var i = firstInvalid; i < text.Length; i++)
        {
            if (IsInvalid(text, i, out var isSurrogate))
            {
                if (isSurrogate) buffer[length++] = '\uFFFD';
            }
            else
            {
                buffer[length++] = text[i];
            }
        }
        return new string(buffer, 0, length);
    }

    private static bool IsInvalid(string text, int index, out bool isSurrogate)
    {
        var c = text[index];
        isSurrogate = char.IsSurrogate(c);
        if (c == '\0') return true;
        if (!isSurrogate) return false;
        return char.IsHighSurrogate(c)
            ? index + 1 >= text.Length || !char.IsLowSurrogate(text[index + 1])
            : index == 0 || !char.IsHighSurrogate(text[index - 1]);
    }
}
