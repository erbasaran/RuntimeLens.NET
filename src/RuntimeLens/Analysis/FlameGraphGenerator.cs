using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Analysis;

/// <summary>
/// Structured node model formatted for UI Flame Graph rendering.
/// </summary>
public sealed class FlameGraphNode
{
    public string Name { get; set; } = string.Empty;
    public double Value { get; set; }
    public long Allocations { get; set; }
    public List<FlameGraphNode> Children { get; set; } = new();
}

/// <summary>
/// Converter for transforming execution CallTree hierarchies into Flame Graph representations.
/// </summary>
public static class FlameGraphGenerator
{
    public static FlameGraphNode Generate(TraceSnapshot snapshot)
    {
        if (snapshot is null || snapshot.CallTree is null)
        {
            return new FlameGraphNode { Name = "Unknown", Value = 0 };
        }

        return MapNode(snapshot.CallTree);
    }

    private static FlameGraphNode MapNode(CallTreeNode node)
    {
        var flameNode = new FlameGraphNode
        {
            Name = $"{node.Component}: {node.OperationName}",
            Value = Math.Max(0.01, node.DurationMs),
            Allocations = node.MemoryAllocatedBytes
        };

        if (node.Children != null)
        {
            foreach (var child in node.Children)
            {
                flameNode.Children.Add(MapNode(child));
            }
        }

        return flameNode;
    }
}
