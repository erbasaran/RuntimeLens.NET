namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Structured diagnostic information captured when an exception occurs.
/// </summary>
public sealed class DiagnosticExceptionInfo
{
    public string Type { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string StackTrace { get; set; } = string.Empty;
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    public static DiagnosticExceptionInfo FromException(Exception ex)
    {
        if (ex is null) return new DiagnosticExceptionInfo();

        return new DiagnosticExceptionInfo
        {
            Type = ex.GetType().FullName ?? ex.GetType().Name,
            Message = ex.Message,
            StackTrace = ex.StackTrace ?? string.Empty,
            TimestampUtc = DateTime.UtcNow
        };
    }
}
