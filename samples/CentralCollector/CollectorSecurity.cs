using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;

namespace CentralCollector;

/// <summary>
/// Settings that must be right before other machines can reach the collector.
/// </summary>
internal static class CollectorSecurity
{
    // Published in the documentation or in earlier versions, or among the first values that attackers try, so they protect nothing.
    private static readonly HashSet<string> PublicValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "password",
        "admin",
        "admin123",
        "123456",
        "12345678",
        "changeme",
        "secret",
        "test",
        "ChangeMe!RuntimeLens2026",
        "ChangeMe!StrongPassword2026",
        "ChangeMe-Ingest-Key-2026",
        "replace-with-a-random-32-plus-character-secret-key",
        "replace-with-a-strong-ingest-api-key"
    };

    /// <summary>Returns what has to be corrected before the collector may start outside Development.</summary>
    public static IReadOnlyList<string> FindProblems(bool authEnabled, string adminPassword, string? sessionSigningKey, string ingestApiKey)
    {
        var problems = new List<string>();

        if (authEnabled && IsMissingOrPublic(adminPassword))
            problems.Add("Set RuntimeLens__AdminPassword to a password of your own (Docker: RUNTIMELENS_ADMIN_PASSWORD in .env).");

        if (IsMissingOrPublic(ingestApiKey))
            problems.Add("Set RuntimeLens__IngestApiKey to a random key (Docker: RUNTIMELENS_INGEST_API_KEY in .env).");

        // Whoever knows the signing key can create a session for any user.
        if (authEnabled && !string.IsNullOrWhiteSpace(sessionSigningKey) && (PublicValues.Contains(sessionSigningKey.Trim()) || sessionSigningKey.Trim().Length < 32))
            problems.Add("Set RuntimeLens__SessionSigningKey to a random value of at least 32 characters, or leave it empty to use generated keys.");

        return problems;
    }

    /// <summary>
    /// Accepts forwarded headers only from this machine and from the given proxies. Otherwise every client could choose its own address
    /// and avoid the login rate limit.
    /// </summary>
    public static void TrustProxies(ForwardedHeadersOptions options, string proxies)
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

        foreach (var entry in proxies.Split([',', ';', ' '], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (IPAddress.TryParse(entry, out var address))
                options.KnownProxies.Add(address);
            else if (System.Net.IPNetwork.TryParse(entry, out var network))
                options.KnownIPNetworks.Add(network);
            else
                throw new InvalidOperationException($"RuntimeLens__TrustedProxies: '{entry}' is neither an IP address nor a network such as 172.16.0.0/12.");
        }
    }

    private static bool IsMissingOrPublic(string value) => string.IsNullOrWhiteSpace(value) || PublicValues.Contains(value.Trim());
}
