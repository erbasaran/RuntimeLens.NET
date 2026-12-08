using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RuntimeLens.Dashboard.Security;

/// <summary>
/// Standard ALTCHA Proof-of-Work challenge payload returned to the browser.
/// </summary>
public sealed class AltchaChallenge
{
    [JsonPropertyName("algorithm")]
    public string Algorithm { get; set; } = "SHA-256";

    [JsonPropertyName("challenge")]
    public string Challenge { get; set; } = string.Empty;

    [JsonPropertyName("maxnumber")]
    public int MaxNumber { get; set; }

    [JsonPropertyName("salt")]
    public string Salt { get; set; } = string.Empty;

    [JsonPropertyName("signature")]
    public string Signature { get; set; } = string.Empty;
}

/// <summary>
/// Decoded ALTCHA solution payload submitted by the client.
/// </summary>
public sealed class AltchaSolutionPayload
{
    [JsonPropertyName("algorithm")]
    public string Algorithm { get; set; } = string.Empty;

    [JsonPropertyName("challenge")]
    public string Challenge { get; set; } = string.Empty;

    [JsonPropertyName("number")]
    public long Number { get; set; }

    [JsonPropertyName("salt")]
    public string Salt { get; set; } = string.Empty;

    [JsonPropertyName("signature")]
    public string Signature { get; set; } = string.Empty;
}

/// <summary>
/// Self-hosted, zero-dependency ALTCHA SHA-256 Proof-of-Work challenge generator and verifier
/// with HMAC-SHA256 signing, expiration enforcement, constant-time checks, and one-time replay protection.
/// </summary>
public sealed class AltchaService
{
    private const int DefaultExpirySeconds = 120;
    private const int MaxExpirySkewSeconds = 600;
    private const int MaxPayloadLength = 4096;

    private readonly byte[] _hmacKey;
    private readonly int _maxNumber;
    private readonly ConcurrentDictionary<string, long> _consumedChallenges = new(StringComparer.Ordinal);

    public AltchaService(byte[] hmacKey, int maxNumber = 85_000)
    {
        if (hmacKey is null || hmacKey.Length < 16)
        {
            throw new ArgumentException("ALTCHA HMAC key must be at least 16 bytes.", nameof(hmacKey));
        }

        _hmacKey = (byte[])hmacKey.Clone();
        _maxNumber = Math.Clamp(maxNumber, 5_000, 1_000_000);
    }

    public AltchaChallenge CreateChallenge(int? overrideMaxNumber = null, int expiresInSeconds = DefaultExpirySeconds)
    {
        var maxNum = overrideMaxNumber.HasValue
            ? Math.Clamp(overrideMaxNumber.Value, 100, 1_000_000)
            : _maxNumber;
        var ttl = Math.Clamp(expiresInSeconds, 15, MaxExpirySkewSeconds);
        var expiresUnix = DateTimeOffset.UtcNow.AddSeconds(ttl).ToUnixTimeSeconds();

        var saltHex = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var salt = $"{saltHex}?expires={expiresUnix}";
        var secretNumber = RandomNumberGenerator.GetInt32(1, maxNum + 1);

        var challenge = ComputeChallengeHash(salt, secretNumber);
        var signature = ComputeSignature(challenge);

        return new AltchaChallenge
        {
            Algorithm = "SHA-256",
            Challenge = challenge,
            MaxNumber = maxNum,
            Salt = salt,
            Signature = signature
        };
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Deserializes fixed internal AltchaSolutionPayload DTO.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Deserializes fixed internal AltchaSolutionPayload DTO.")]
    public bool VerifyPayload(string? base64Payload)
    {
        if (string.IsNullOrWhiteSpace(base64Payload) || base64Payload.Length > MaxPayloadLength)
        {
            return false;
        }

        AltchaSolutionPayload? payload;
        try
        {
            var jsonBytes = Convert.FromBase64String(base64Payload.Trim());
            payload = JsonSerializer.Deserialize<AltchaSolutionPayload>(jsonBytes);
        }
        catch (FormatException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }

        if (payload is null ||
            !string.Equals(payload.Algorithm, "SHA-256", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(payload.Challenge) ||
            string.IsNullOrWhiteSpace(payload.Salt) ||
            string.IsNullOrWhiteSpace(payload.Signature) ||
            payload.Number < 0)
        {
            return false;
        }

        // 1. Validate salt expiration parameter
        if (!TryExtractExpiration(payload.Salt, out var expiresUnix))
        {
            return false;
        }

        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (expiresUnix < nowUnix || expiresUnix > nowUnix + MaxExpirySkewSeconds + 30)
        {
            return false;
        }

        // 2. Verify HMAC-SHA256 signature in constant time
        var expectedSignature = ComputeSignature(payload.Challenge);
        if (!FixedTimeStringEquals(expectedSignature, payload.Signature.Trim().ToLowerInvariant()))
        {
            return false;
        }

        // 3. Verify SHA-256 proof of work in constant time
        var expectedChallenge = ComputeChallengeHash(payload.Salt, payload.Number);
        if (!FixedTimeStringEquals(expectedChallenge, payload.Challenge.Trim().ToLowerInvariant()))
        {
            return false;
        }

        // 4. One-time replay protection
        PruneExpiredConsumed(nowUnix);
        if (!_consumedChallenges.TryAdd(expectedChallenge, expiresUnix))
        {
            return false;
        }

        return true;
    }

    internal static string ComputeChallengeHash(string salt, long number)
    {
        var input = salt + number.ToString(CultureInfo.InvariantCulture);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private string ComputeSignature(string challenge)
    {
        var sig = HMACSHA256.HashData(_hmacKey, Encoding.UTF8.GetBytes(challenge));
        return Convert.ToHexString(sig).ToLowerInvariant();
    }

    private static bool TryExtractExpiration(string salt, out long expiresUnix)
    {
        expiresUnix = 0;
        var qIdx = salt.IndexOf('?');
        if (qIdx < 0 || qIdx >= salt.Length - 1) return false;

        var query = salt.Substring(qIdx + 1);
        var parts = query.Split('&');
        for (var i = 0; i < parts.Length; i++)
        {
            var kv = parts[i].Split('=', 2);
            if (kv.Length == 2 && string.Equals(kv[0], "expires", StringComparison.OrdinalIgnoreCase))
            {
                return long.TryParse(kv[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out expiresUnix);
            }
        }

        return false;
    }

    private static bool FixedTimeStringEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        if (leftBytes.Length != rightBytes.Length) return false;
        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private void PruneExpiredConsumed(long nowUnix)
    {
        if (_consumedChallenges.Count < 1024) return;
        foreach (var kv in _consumedChallenges)
        {
            if (kv.Value < nowUnix)
            {
                _consumedChallenges.TryRemove(kv.Key, out _);
            }
        }

        if (_consumedChallenges.Count > 8192)
        {
            _consumedChallenges.Clear();
        }
    }
}
