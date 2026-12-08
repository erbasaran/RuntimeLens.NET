using System.Security.Cryptography;
using System.Text;

namespace RuntimeLens.Security;

/// <summary>
/// PBKDF2-HMAC-SHA256 password hashing helper with per-user random salt and constant-time verification.
/// Works identically across netstandard2.0 and modern .NET 8/9/10 runtimes with zero third-party packages.
/// </summary>
public static class PasswordHasher
{
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const int Iterations = 100_000;

    public static (string HashBase64, string SaltBase64) HashPassword(string password)
    {
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("Password cannot be empty.", nameof(password));

        var salt = new byte[SaltBytes];
        using (var rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(salt);
        }

        var hash = DeriveKey(password, salt);
        return (Convert.ToBase64String(hash), Convert.ToBase64String(salt));
    }

    public static bool VerifyPassword(string password, string expectedHashBase64, string saltBase64)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(expectedHashBase64) || string.IsNullOrEmpty(saltBase64))
            return false;

        try
        {
            var salt = Convert.FromBase64String(saltBase64);
            var expected = Convert.FromBase64String(expectedHashBase64);
            var actual = DeriveKey(password, salt);
            return FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static byte[] DeriveKey(string password, byte[] salt)
    {
#if NET6_0_OR_GREATER
        return Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
#else
        // RFC 2898 PBKDF2-HMAC-SHA256 single 32-byte block (identical output to Rfc2898DeriveBytes.Pbkdf2)
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        using var hmac = new HMACSHA256(passwordBytes);

        var saltBlock = new byte[salt.Length + 4];
        Buffer.BlockCopy(salt, 0, saltBlock, 0, salt.Length);
        saltBlock[salt.Length] = 0;
        saltBlock[salt.Length + 1] = 0;
        saltBlock[salt.Length + 2] = 0;
        saltBlock[salt.Length + 3] = 1;

        var u = hmac.ComputeHash(saltBlock);
        var result = new byte[HashBytes];
        Buffer.BlockCopy(u, 0, result, 0, HashBytes);

        for (var i = 1; i < Iterations; i++)
        {
            u = hmac.ComputeHash(u);
            for (var j = 0; j < HashBytes; j++)
            {
                result[j] ^= u[j];
            }
        }

        return result;
#endif
    }

    private static bool FixedTimeEquals(byte[] left, byte[] right)
    {
        if (left.Length != right.Length) return false;
#if NET6_0_OR_GREATER
        return CryptographicOperations.FixedTimeEquals(left, right);
#else
        var diff = 0;
        for (var i = 0; i < left.Length; i++)
        {
            diff |= left[i] ^ right[i];
        }
        return diff == 0;
#endif
    }
}
