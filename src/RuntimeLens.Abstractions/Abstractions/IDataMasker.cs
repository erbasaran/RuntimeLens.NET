namespace RuntimeLens.Abstractions;

/// <summary>
/// Masks sensitive data (tokens, passwords, headers, cookies, connection strings, SQL literals, PII)
/// before telemetry is persisted or exported.
/// </summary>
public interface IDataMasker
{
    bool IsSensitiveKey(string key);
    string MaskKeyValue(string key, string? value);
    string MaskText(string? input);
    string MaskSql(string? sql);
    string MaskUrl(string? url);
    string MaskConnectionString(string? connectionString);
}
