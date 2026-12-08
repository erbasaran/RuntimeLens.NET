using System.Text.RegularExpressions;
using RuntimeLens.Abstractions;
using RuntimeLens.Options;

namespace RuntimeLens.Security;

/// <summary>
/// High-performance sensitive data masker protecting tokens, passwords, headers, cookies,
/// connection strings, SQL literals, and optional PII patterns.
/// </summary>
public sealed class SensitiveDataMasker : IDataMasker
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly Regex BearerRegex = new(
        @"(?i)\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex JwtRegex = new(
        @"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex ConnectionStringSecretRegex = new(
        @"(?i)\b(Password|Pwd|AccountKey|SharedAccessKey|Secret|ApiKey|AccessKey|User\s*Secret)\s*=\s*[^;""'\r\n]+",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex UriCredentialsRegex = new(
        @"(?i)(https?|redis|rediss|postgres|postgresql|mysql|mongodb|amqp|amqps)://([^:/@\s]+):([^@\s]+)@",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex InlineSecretAssignRegex = new(
        @"(?i)([""']?(?:password|passwd|pwd|secret|api[_-]?key|access[_-]?token|refresh[_-]?token|client[_-]?secret|token)[""']?\s*[:=]\s*)([""']?)([^""'\s,&;}\]]+)(\2)",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex SqlStringLiteralRegex = new(
        @"N?'(?:''|[^'])*'",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex SqlHexLiteralRegex = new(
        @"\b0x[0-9a-fA-F]{4,}\b",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex CreditCardRegex = new(
        @"\b(?:\d[ -]*?){13,19}\b",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex EmailRegex = new(
        @"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b",
        RegexOptions.Compiled, RegexTimeout);

    private readonly MaskingOptions _options;
    private readonly List<Regex> _customRegexes = new();
    private readonly string _replacement;

    public SensitiveDataMasker(MaskingOptions? options = null)
    {
        _options = options ?? new MaskingOptions();
        _replacement = string.IsNullOrEmpty(_options.Replacement) ? "***REDACTED***" : _options.Replacement;

        foreach (var pattern in _options.CustomPatterns)
        {
            if (string.IsNullOrWhiteSpace(pattern)) continue;
            try
            {
                _customRegexes.Add(new Regex(pattern, RegexOptions.Compiled, RegexTimeout));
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

        var normalized = key.ToLowerInvariant();
        return normalized.Contains("password") ||
               normalized.Contains("passwd") ||
               normalized.Contains("secret") ||
               normalized.Contains("token") ||
               normalized.Contains("apikey") ||
               normalized.Contains("api_key") ||
               normalized.Contains("api-key") ||
               normalized.Contains("authorization") ||
               normalized.Contains("cookie") ||
               normalized.Contains("credential") ||
               normalized.Contains("private_key") ||
               normalized.Contains("privatekey") ||
               normalized.Contains("connectionstring");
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

        try
        {
            result = BearerRegex.Replace(result, $"$1 {_replacement}");
            result = JwtRegex.Replace(result, _replacement);

            if (_options.MaskConnectionStrings)
            {
                result = ConnectionStringSecretRegex.Replace(result, $"$1={_replacement}");
                result = UriCredentialsRegex.Replace(result, $"$1://$2:{_replacement}@");
            }

            result = InlineSecretAssignRegex.Replace(result, $"$1$2{_replacement}$4");

            if (_options.MaskCreditCards)
            {
                result = CreditCardRegex.Replace(result, match =>
                {
                    var digits = 0;
                    foreach (var ch in match.Value)
                    {
                        if (char.IsDigit(ch)) digits++;
                    }
                    return digits >= 13 && digits <= 19 && PassesLuhn(match.Value) ? _replacement : match.Value;
                });
            }

            if (_options.MaskEmails)
            {
                result = EmailRegex.Replace(result, _replacement);
            }

            foreach (var regex in _customRegexes)
            {
                result = regex.Replace(result, _replacement);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Never let regex timeout affect host execution
        }

        return result;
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
                result = SqlStringLiteralRegex.Replace(result, "'?'");
                result = SqlHexLiteralRegex.Replace(result, "0x?");
            }
            catch (RegexMatchTimeoutException)
            {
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
            var masked = ConnectionStringSecretRegex.Replace(connectionString!, $"$1={_replacement}");
            masked = UriCredentialsRegex.Replace(masked, $"$1://$2:{_replacement}@");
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
