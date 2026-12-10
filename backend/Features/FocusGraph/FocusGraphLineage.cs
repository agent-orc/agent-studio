namespace AgentStudio.FocusGraph;

internal static class FocusGraphLineage
{
    internal static IReadOnlyList<GraphLineageStep> Build(FocusGraphProjection graph, GraphNode focus)
    {
        var trail = new List<GraphLineageStep>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = focus;
        while (seen.Add(current.Id))
        {
            var parents = graph.Edges.Select(edge => Parent(current, edge)).OfType<string>()
                .Where(id => !seen.Contains(id)).Distinct(StringComparer.OrdinalIgnoreCase).Select(id => graph.Nodes[id])
                .OrderBy(node => node.Type == "decision" ? 0 : 1)
                .ThenBy(node => node.Rank ?? int.MaxValue).ThenBy(node => node.Id, StringComparer.OrdinalIgnoreCase).ToArray();
            if (parents.Any(node => node.Type == "decision"))
                parents = parents.Where(node => node.Type == "decision").ToArray();
            trail.Add(new(current, []));
            if (parents.Length == 0) break;
            current = parents[0];
            trail[^1] = new(trail[^1].Node, parents.Skip(1).ToArray());
        }
        if (trail[^1].Node.Type is "outcome" or "guardrail" && graph.NorthStar is { } root && seen.Add(root.Id))
            trail.Add(new(root with { Title = "North Star" }, []));
        trail.Reverse();
        return trail;
    }

    private static string? Parent(GraphNode node, GraphEdge edge)
    {
        if (edge.From.Equals(node.Id, StringComparison.OrdinalIgnoreCase))
            return edge.Label is "serves" or "then held as" ? edge.To : null;
        if (edge.To.Equals(node.Id, StringComparison.OrdinalIgnoreCase))
            return edge.Label is "contains" or "shapes" ? edge.From : null;
        return null;
    }
}
