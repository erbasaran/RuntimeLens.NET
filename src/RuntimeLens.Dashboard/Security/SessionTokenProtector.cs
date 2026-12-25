using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace RuntimeLens.Dashboard.Security;

/// <summary>
/// Protects session tokens against manipulation. A configured signing key wins because it works across servers without shared
/// storage. Otherwise ASP.NET Core Data Protection provides keys which outlive a restart of the application.
/// </summary>
internal sealed class SessionTokenProtector
{
    private const string Purpose = "RuntimeLens.Dashboard.Session.v1";

    private readonly byte[] _stampKey;
    private readonly byte[]? _signingKey;
    private readonly IDataProtector? _dataProtector;

    public SessionTokenProtector(byte[]? signingKey, IDataProtectionProvider? dataProtection)
    {
        if (signingKey is null && dataProtection != null)
        {
            _dataProtector = dataProtection.CreateProtector(Purpose);
            // The token is encrypted, so the stamp only has to be stable.
            _stampKey = Encoding.UTF8.GetBytes(Purpose);
            return;
        }

        _signingKey = signingKey ?? RandomNumberGenerator.GetBytes(32);
        _stampKey = _signingKey;
    }

    public string Protect(byte[] payload) => _dataProtector != null
        ? WebEncoders.Base64UrlEncode(_dataProtector.Protect(payload))
        : $"{WebEncoders.Base64UrlEncode(payload)}.{WebEncoders.Base64UrlEncode(HMACSHA256.HashData(_signingKey!, payload))}";

    public bool TryUnprotect(string token, [NotNullWhen(true)] out byte[]? payload)
    {
        payload = null;
        try
        {
            if (_dataProtector != null)
            {
                payload = _dataProtector.Unprotect(WebEncoders.Base64UrlDecode(token));
                return true;
            }

            var separator = token.IndexOf('.');
            if (separator <= 0 || separator >= token.Length - 1) return false;

            var content = WebEncoders.Base64UrlDecode(token, 0, separator);
            var signature = WebEncoders.Base64UrlDecode(token, separator + 1, token.Length - separator - 1);
            if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(_signingKey!, content), signature)) return false;

            payload = content;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Changes with the password, which ends the sessions opened with the previous one.</summary>
    public string CreatePasswordStamp(string? passwordHash)
        => WebEncoders.Base64UrlEncode(HMACSHA256.HashData(_stampKey, Encoding.UTF8.GetBytes(passwordHash ?? string.Empty)), 0, 12);
}
