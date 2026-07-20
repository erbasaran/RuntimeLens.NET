namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Key-value tag attached to a diagnostic trace span.
/// </summary>
public readonly struct DiagnosticTag
{
    public string Key { get; }
    public string Value { get; }

    public DiagnosticTag(string key, string value)
    {
        Key = key ?? string.Empty;
        Value = value ?? string.Empty;
    }

    public override string ToString() => $"{Key}={Value}";
}
