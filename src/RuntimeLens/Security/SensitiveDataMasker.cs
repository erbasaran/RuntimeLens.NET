using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using RuntimeLens.Abstractions;
using RuntimeLens.Options;

namespace RuntimeLens.Security;

/// <summary>
/// Removes tokens, passwords, cookies, connection string secrets, SQL literals, and optionally personal data. Nearly all texts contain
/// nothing sensitive, so an expression only runs when the text has the characters it needs to match.
/// </summary>
public sealed class SensitiveDataMasker : IDataMasker
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    // Without the invariant culture, "APIKEY" does not match "apikey" on servers with Turkish settings.
    private const RegexOptions Compiled = RegexOptions.Compiled | RegexOptions.CultureInvariant;

    private const int MinJwtLength = 29;
    private const int MinCardDigits = 13;
    private const int MaxCachedKeys = 1024;

    private static readonly string[] SensitiveKeyParts =
    {
        "password", "passwd", "secret", "token", "apikey", "api_key", "api-key", "authorization", "cookie", "credential", "private_key", "privatekey", "connectionstring"
    };

    /// <summary>Every name of a secret in <see cref="InlineSecretAssignRegex"/> contains one of these.</summary>
    private static readonly string[] SecretWords = { "passw", "pwd", "secret", "key", "token" };

    private static readonly Regex BearerRegex = new(
        @"(?i)\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*",
        Compiled, RegexTimeout);

    private static readonly Regex JwtRegex = new(
        @"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b",
        Compiled, RegexTimeout);

    private static readonly Regex ConnectionStringSecretRegex = new(
        @"(?i)\b(Password|Pwd|AccountKey|SharedAccessKey|Secret|ApiKey|AccessKey|User\s*Secret)\s*=\s*[^;""'\r\n]+",
        Compiled, RegexTimeout);

    private static readonly Regex UriCredentialsRegex = new(
        @"(?i)(https?|redis|rediss|postgres|postgresql|mysql|mongodb|amqp|amqps)://([^:/@\s]+):([^@\s]+)@",
        Compiled, RegexTimeout);

    private static readonly Regex InlineSecretAssignRegex = new(
        @"(?i)([""']?(?:password|passwd|pwd|secret|api[_-]?key|access[_-]?token|refresh[_-]?token|client[_-]?secret|token)[""']?\s*[:=]\s*)([""']?)([^""'\s,&;}\]]+)(\2)",
        Compiled, RegexTimeout);

    private static readonly Regex SqlStringLiteralRegex = new(
        @"N?'(?:''|[^'])*'",
        Compiled, RegexTimeout);

    private static readonly Regex SqlHexLiteralRegex = new(
        @"\b0x[0-9a-fA-F]{4,}\b",
        Compiled, RegexTimeout);

    private static readonly Regex CreditCardRegex = new(
        @"\b(?:\d[ -]*?){13,19}\b",
        Compiled, RegexTimeout);

    private static readonly Regex EmailRegex = new(
        @"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b",
        Compiled, RegexTimeout);

    private readonly MaskingOptions _options;
    private readonly List<Regex> _customRegexes = new();
    private readonly ConcurrentDictionary<string, bool> _sensitiveKeys = new(StringComparer.Ordinal);
    private readonly string _replacement;
    private readonly string _bearerPattern;
    private readonly string _connectionStringPattern;
    private readonly string _uriPattern;
    private readonly string _inlinePattern;
    private readonly string _plainPattern;
    private readonly MatchEvaluator _maskCard;

    public SensitiveDataMasker(MaskingOptions? options = null)
    {
        _options = options ?? new MaskingOptions();
        _replacement = string.IsNullOrEmpty(_options.Replacement) ? "***REDACTED***" : _options.Replacement;

        // In a replacement pattern, a dollar sign refers to a group.
        _plainPattern = _replacement.Replace("$", "$$");
        _bearerPattern = "$1 " + _plainPattern;
        _connectionStringPattern = "$1=" + _plainPattern;
        _uriPattern = "$1://$2:" + _plainPattern + "@";
        _inlinePattern = "$1$2" + _plainPattern + "$4";
        _maskCard = match => PassesLuhn(match.Value) ? _replacement : match.Value;

        foreach (var pattern in _options.CustomPatterns)
        {
            if (string.IsNullOrWhiteSpace(pattern)) continue;
            try
            {
                _customRegexes.Add(new Regex(pattern, Compiled, RegexTimeout));
            }
            catch
            {
                // Ignore invalid custom patterns so host startup never fails
            }
        }
    }

    public bool IsSensitiveKey(string key)
    {
        if (!_options.Enabled || string.IsNullOrWhiteSpace(key))
            return false;

        if (_options.SensitiveKeys.Contains(key))
            return true;

        if (_sensitiveKeys.TryGetValue(key, out var isSensitive)) return isSensitive;

        isSensitive = ContainsAny(key, SensitiveKeyParts);
        if (_sensitiveKeys.Count < MaxCachedKeys) _sensitiveKeys[key] = isSensitive;
        return isSensitive;
    }

    public string MaskKeyValue(string key, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        if (!_options.Enabled)
            return value!;

        if (IsSensitiveKey(key))
            return _replacement;

        return MaskText(value);
    }

    public string MaskText(string? input)
    {
        if (string.IsNullOrEmpty(input) || !_options.Enabled)
            return input ?? string.Empty;

        var result = input!;
        var traits = TextTraits.Of(result);

        try
        {
            if (traits.HasWhiteSpace && (Contains(result, "bearer") || Contains(result, "basic"))) result = BearerRegex.Replace(result, _bearerPattern);
            if (result.Length >= MinJwtLength && result.IndexOf("eyJ", StringComparison.Ordinal) >= 0) result = JwtRegex.Replace(result, _plainPattern);

            if (_options.MaskConnectionStrings)
            {
                if (traits.HasEqualsSign) result = ConnectionStringSecretRegex.Replace(result, _connectionStringPattern);
                if (traits.HasAt && traits.HasColon) result = UriCredentialsRegex.Replace(result, _uriPattern);
            }

            if ((traits.HasEqualsSign || traits.HasColon) && ContainsAny(result, SecretWords)) result = InlineSecretAssignRegex.Replace(result, _inlinePattern);

            if (_options.MaskCreditCards && traits.LongestNumber >= MinCardDigits) result = CreditCardRegex.Replace(result, _maskCard);

            if (_options.MaskEmails && traits.HasAt)
            {
                result = EmailRegex.Replace(result, _plainPattern);
            }

            foreach (var regex in _customRegexes)
            {
                result = regex.Replace(result, _replacement);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Nobody knows whether the text contains a secret, so it must not be stored.
            return _replacement;
        }

        return result;
    }

    private static bool Contains(string text, string word) => text.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool ContainsAny(string text, string[] words)
    {
        foreach (var word in words)
        {
            if (Contains(text, word)) return true;
        }
        return false;
    }

    /// <summary>Characters of a text that decide which expressions can match at all.</summary>
    private readonly struct TextTraits
    {
        private TextTraits(bool whiteSpace, bool equalsSign, bool colon, bool at, int longestNumber)
        {
            HasWhiteSpace = whiteSpace;
            HasEqualsSign = equalsSign;
            HasColon = colon;
            HasAt = at;
            LongestNumber = longestNumber;
        }

        public bool HasWhiteSpace { get; }
        public bool HasEqualsSign { get; }
        public bool HasColon { get; }
        public bool HasAt { get; }

        /// <summary>Digits of the longest number, which may contain spaces and hyphens.</summary>
        public int LongestNumber { get; }

        public static TextTraits Of(string text)
        {
            bool whiteSpace = false, equalsSign = false, colon = false, at = false;
            int digits = 0, longestNumber = 0;
            foreach (var c in text)
            {
                if (c is >= 'A' and <= 'z')
                {
                    digits = 0;
                    continue;
                }

                if (char.IsDigit(c))
                {
                    if (++digits > longestNumber) longestNumber = digits;
                    continue;
                }

                if (c is not (' ' or '-')) digits = 0;
                if (c == '=') equalsSign = true;
                else if (c == ':') colon = true;
                else if (c == '@') at = true;
                else if (char.IsWhiteSpace(c)) whiteSpace = true;
            }
            return new TextTraits(whiteSpace, equalsSign, colon, at, longestNumber);
        }
    }

    public string MaskSql(string? sql)
    {
        if (string.IsNullOrEmpty(sql) || !_options.Enabled)
            return sql ?? string.Empty;

        var result = sql!;
        if (_options.MaskSqlParameters)
        {
            try
            {
                if (result.IndexOf('\'') >= 0) result = SqlStringLiteralRegex.Replace(result, "'?'");
                if (result.IndexOf("0x", StringComparison.Ordinal) >= 0) result = SqlHexLiteralRegex.Replace(result, "0x?");
            }
            catch (RegexMatchTimeoutException)
            {
                return _replacement;
            }
        }

        return MaskText(result);
    }

    public string MaskUrl(string? url)
    {
        if (string.IsNullOrEmpty(url) || !_options.Enabled)
            return url ?? string.Empty;

        var masked = MaskText(url);
        var queryIdx = masked.IndexOf('?');
        if (queryIdx < 0 || queryIdx == masked.Length - 1)
            return masked;

        var basePart = masked.Substring(0, queryIdx);
        var queryPart = masked.Substring(queryIdx + 1);
        var pairs = queryPart.Split('&');
        var changed = false;

        for (var i = 0; i < pairs.Length; i++)
        {
            var eqIdx = pairs[i].IndexOf('=');
            if (eqIdx <= 0) continue;

            var key = Uri.UnescapeDataString(pairs[i].Substring(0, eqIdx));
            if (IsSensitiveKey(key))
            {
                pairs[i] = pairs[i].Substring(0, eqIdx + 1) + _replacement;
                changed = true;
            }
        }

        return changed ? basePart + "?" + string.Join("&", pairs) : masked;
    }

    public string MaskConnectionString(string? connectionString)
    {
        if (string.IsNullOrEmpty(connectionString) || !_options.Enabled)
            return connectionString ?? string.Empty;

        try
        {
            var masked = ConnectionStringSecretRegex.Replace(connectionString!, _connectionStringPattern);
            masked = UriCredentialsRegex.Replace(masked, _uriPattern);
            return masked;
        }
        catch (RegexMatchTimeoutException)
        {
            return _replacement;
        }
    }

    private static bool PassesLuhn(string input)
    {
        var sum = 0;
        var alternate = false;
        var count = 0;

        for (var i = input.Length - 1; i >= 0; i--)
        {
            var c = input[i];
            if (!char.IsDigit(c)) continue;

            var n = c - '0';
            if (alternate)
            {
                n *= 2;
                if (n > 9) n -= 9;
            }
            sum += n;
            alternate = !alternate;
            count++;
        }

        return count >= 13 && sum % 10 == 0;
    }
}
