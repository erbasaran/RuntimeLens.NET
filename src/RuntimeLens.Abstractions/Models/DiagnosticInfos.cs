namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Diagnostic details for SQL database executions.
/// </summary>
public sealed class SqlDiagnosticInfo
{
    public string CommandText { get; set; } = string.Empty;
    public string CommandType { get; set; } = "Text";
    public string DataSource { get; set; } = string.Empty;
    public string Database { get; set; } = string.Empty;
    public double DurationMs { get; set; }
    public bool IsSuccess { get; set; } = true;
    public string ErrorMessage { get; set; } = string.Empty;
}

/// <summary>
/// Diagnostic details for HTTP request/response tracking.
/// </summary>
public sealed class HttpDiagnosticInfo
{
    public string Method { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public int StatusCode { get; set; }
    public double DurationMs { get; set; }
    public string ClientIp { get; set; } = string.Empty;
    public string UserAgent { get; set; } = string.Empty;
}

/// <summary>
/// Diagnostic details for Redis cache/store executions.
/// </summary>
public sealed class RedisDiagnosticInfo
{
    public string Command { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public double DurationMs { get; set; }
    public bool IsSuccess { get; set; } = true;
}
