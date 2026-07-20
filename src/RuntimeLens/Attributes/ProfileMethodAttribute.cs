namespace RuntimeLens.Attributes;

/// <summary>
/// Attribute to mark methods for automated diagnostics and performance profiling.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
public sealed class ProfileMethodAttribute : Attribute
{
    public string? OperationName { get; }
    public string Category { get; }

    public ProfileMethodAttribute(string? operationName = null, string category = "Method")
    {
        OperationName = operationName;
        Category = category;
    }
}
