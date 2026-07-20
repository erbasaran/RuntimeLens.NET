namespace RuntimeLens.Abstractions.Models;

/// <summary>
/// Hierarchical node representing execution call tree structure.
/// </summary>
public sealed class CallTreeNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string OperationName { get; set; } = string.Empty;
    public string Component { get; set; } = "Core";
    public double DurationMs { get; set; }
    public long MemoryAllocatedBytes { get; set; }
    public DateTime StartTimestampUtc { get; set; } = DateTime.UtcNow;
    public List<CallTreeNode> Children { get; set; } = new();
    public Dictionary<string, string> Metadata { get; set; } = new();
}
