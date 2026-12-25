namespace RuntimeLens.Utils;

/// <summary>
/// Produces a low-cardinality summary such as <c>SELECT orders</c> from a SQL statement with a single forward scan.
/// </summary>
internal static class SqlSummarizer
{
    private const int MaxTokens = 400;

    public static string Summarize(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return "SQL";

        var text = sql!;
        var position = 0;
        var verb = NextToken(text, ref position);
        if (verb.Length == 0) return "SQL";
        verb = verb.ToUpperInvariant();

        switch (verb)
        {
            case "SELECT":
            case "DELETE":
                return Combine(verb, FindTable(text, position, "FROM"));
            case "INSERT":
            case "MERGE":
            case "REPLACE":
                return Combine(verb, FindTable(text, position, "INTO"));
            case "UPDATE":
                return Combine(verb, ReadTableName(text, ref position));
            case "WITH":
                return SummarizeCte(text, position);
            case "EXEC":
            case "EXECUTE":
            case "CALL":
                return Combine(verb == "EXECUTE" ? "EXEC" : verb, ReadTableName(text, ref position));
            case "CREATE":
            case "ALTER":
            case "DROP":
            case "TRUNCATE":
                return Combine(verb, NextToken(text, ref position).ToUpperInvariant());
            case "SET":
            case "DECLARE":
            case "PRAGMA":
            case "BEGIN":
            case "COMMIT":
            case "ROLLBACK":
            case "SAVEPOINT":
                return verb;
            default:
                return IsIdentifier(verb) && verb.Length <= 40 ? verb : "SQL";
        }
    }

    private static string SummarizeCte(string text, int position)
    {
        var depth = 0;
        for (var i = 0; i < MaxTokens; i++)
        {
            var token = NextToken(text, ref position, ref depth);
            if (token.Length == 0) break;
            if (depth != 0) continue;

            var upper = token.ToUpperInvariant();
            if (upper is "SELECT" or "DELETE") return Combine(upper, FindTable(text, position, "FROM"));
            if (upper is "INSERT" or "MERGE") return Combine(upper, FindTable(text, position, "INTO"));
            if (upper == "UPDATE") return Combine(upper, ReadTableName(text, ref position));
        }
        return "WITH";
    }

    private static string FindTable(string text, int position, string keyword)
    {
        for (var i = 0; i < MaxTokens; i++)
        {
            var token = NextToken(text, ref position);
            if (token.Length == 0) return string.Empty;
            if (token.Equals(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return ReadTableName(text, ref position);
            }
        }
        return string.Empty;
    }

    private static string ReadTableName(string text, ref int position)
    {
        var token = NextToken(text, ref position);
        if (token.Equals("ONLY", StringComparison.OrdinalIgnoreCase)) token = NextToken(text, ref position);
        if (token.Length == 0 || token[0] == '@' || token[0] == ':' || token[0] == '#') return string.Empty;

        // Keep the last part of schema-qualified identifiers: [dbo].[Orders] -> Orders
        var end = token.Length;
        while (end > 0 && IsQuote(token[end - 1])) end--;
        var start = end;
        while (start > 0 && token[start - 1] != '.' && !IsQuote(token[start - 1])) start--;
        var name = token.Substring(start, end - start);
        return name.Length > 80 ? name.Substring(0, 80) : name;
    }

    private static string Combine(string verb, string target)
        => target.Length == 0 ? verb : verb + " " + target;

    private static bool IsQuote(char c) => c is '"' or '`' or '[' or ']';

    private static bool IsIdentifier(string token)
    {
        foreach (var c in token)
        {
            if (!char.IsLetterOrDigit(c) && c != '_' && c != '.') return false;
        }
        return true;
    }

    private static string NextToken(string text, ref int position)
    {
        var depth = 0;
        return NextToken(text, ref position, ref depth);
    }

    private static string NextToken(string text, ref int position, ref int depth)
    {
        while (position < text.Length)
        {
            var c = text[position];

            if (char.IsWhiteSpace(c) || c is ',' or ';' or '=' or '*' or '<' or '>' or '+')
            {
                position++;
            }
            else if (c == '(')
            {
                depth++;
                position++;
            }
            else if (c == ')')
            {
                depth--;
                position++;
            }
            else if (c == '-' && position + 1 < text.Length && text[position + 1] == '-')
            {
                while (position < text.Length && text[position] != '\n') position++;
            }
            else if (c == '/' && position + 1 < text.Length && text[position + 1] == '*')
            {
                var close = text.IndexOf("*/", position + 2, StringComparison.Ordinal);
                position = close < 0 ? text.Length : close + 2;
            }
            else if (c == '\'')
            {
                position++;
                while (position < text.Length && text[position] != '\'') position++;
                position++;
            }
            else
            {
                var start = position;
                var quote = '\0';
                while (position < text.Length)
                {
                    var t = text[position];
                    if (quote != '\0')
                    {
                        if (t == quote) quote = '\0';
                    }
                    else if (t is '"' or '`') quote = t;
                    else if (t == '[') quote = ']';
                    else if (char.IsWhiteSpace(t) || t is ',' or ';' or '(' or ')' or '=' or '\'') break;
                    position++;
                }

                if (position == start) position++;
                else return text.Substring(start, position - start);
            }
        }

        return string.Empty;
    }
}
