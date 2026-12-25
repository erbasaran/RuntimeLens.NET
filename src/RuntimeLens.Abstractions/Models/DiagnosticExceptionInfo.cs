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

    // Wrapper exceptions rarely explain the failure on their own: append the chain of inner messages.
    private static string FormatMessage(Exception ex)
    {
        var message = ex.Message;
        var inner = ex.InnerException;
        for (var depth = 0; inner != null && depth < 4; depth++, inner = inner.InnerException)
        {
            if (message.IndexOf(inner.Message, StringComparison.Ordinal) < 0)
            {
                message += $" ---> {inner.GetType().FullName}: {inner.Message}";
            }
        }
        return message;
    }

    public static DiagnosticExceptionInfo FromException(Exception ex)
    {
        if (ex is null) return new DiagnosticExceptionInfo();

        return new DiagnosticExceptionInfo
        {
            Type = ex.GetType().FullName ?? ex.GetType().Name,
            Message = FormatMessage(ex),
            StackTrace = ex.StackTrace ?? string.Empty,
            TimestampUtc = DateTime.UtcNow
        };
    }
}
