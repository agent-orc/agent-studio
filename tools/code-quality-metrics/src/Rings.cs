namespace AgentStudio.CodeQualityMetrics;

/// <summary>Item 5 "Ring": the largest set of features of one part that all reach each other, and the
/// links whose removal takes the most features out of it. One feature graph per part; an edge's weight
/// is the count of file-level links (item 5 "Links between features count the files").</summary>
public static class Rings
{
    private sealed record Edge(string From, string To, int FileCount);

    public static FeatureRing? Compute(string part, IReadOnlyDictionary<string, List<(string To, int Weight)>> graph)
    {
        if (graph.Count == 0) return null;
        var edges = graph.SelectMany(kv => kv.Value.Select(v => new Edge(kv.Key, v.To, v.Weight))).ToList();
        var ring = LargestStronglyConnectedComponent(graph.Keys.ToHashSet(StringComparer.Ordinal), edges);
        if (ring.Count < 2) return new FeatureRing(part, ring.OrderBy(f => f, StringComparer.Ordinal).ToList(), []);

        var cuts = new List<LinkToCut>();
        var ringNodes = ring.ToHashSet(StringComparer.Ordinal);
        // Only an edge with both ends in the ring can ever free a ring member, and only those
        // candidates are worth a recomputation: a large "Other parts" graph can carry thousands of
        // edges that never touch the ring at all (AGT-5781 acceptance: under three minutes).
        var workingEdges = edges.Where(e => ringNodes.Contains(e.From) && ringNodes.Contains(e.To)).ToList();
        var currentRingSize = ring.Count;
        var removed = new HashSet<(string, string)>();
        for (var iteration = 0; iteration < 10 && workingEdges.Count > 0; iteration++)
        {
            Edge? best = null;
            var bestFreed = 0;
            foreach (var candidate in workingEdges)
            {
                if (candidate.FileCount > 12 || removed.Contains((candidate.From, candidate.To))) continue;
                var remaining = workingEdges.Where(e => !removed.Contains((e.From, e.To)) && e != candidate).ToList();
                var newRing = LargestStronglyConnectedComponent(ringNodes, remaining);
                var freed = currentRingSize - newRing.Count;
                if (freed > bestFreed) { bestFreed = freed; best = candidate; }
            }
            if (best is null || bestFreed == 0) break;
            removed.Add((best.From, best.To));
            currentRingSize -= bestFreed;
            cuts.Add(new LinkToCut(best.From, best.To, best.FileCount, bestFreed));
            if (currentRingSize <= 1) break;
        }
        return new FeatureRing(part, ring.OrderBy(f => f, StringComparer.Ordinal).ToList(), cuts);
    }

    /// <summary>Tarjan's algorithm restricted to <paramref name="nodes"/>, returning the largest component.</summary>
    private static List<string> LargestStronglyConnectedComponent(IReadOnlySet<string> nodes, IReadOnlyList<Edge> edges)
    {
        var adjacency = nodes.ToDictionary(n => n, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var edge in edges)
        {
            if (nodes.Contains(edge.From) && nodes.Contains(edge.To) && edge.From != edge.To)
                adjacency[edge.From].Add(edge.To);
        }
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowlink = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var counter = 0;
        var components = new List<List<string>>();

        void StrongConnect(string v)
        {
            index[v] = counter; lowlink[v] = counter; counter++;
            stack.Push(v); onStack.Add(v);
            foreach (var w in adjacency[v])
            {
                if (!index.ContainsKey(w))
                {
                    StrongConnect(w);
                    lowlink[v] = Math.Min(lowlink[v], lowlink[w]);
                }
                else if (onStack.Contains(w))
                {
                    lowlink[v] = Math.Min(lowlink[v], index[w]);
                }
            }
            if (lowlink[v] != index[v]) return;
            var component = new List<string>();
            string w2;
            do
            {
                w2 = stack.Pop();
                onStack.Remove(w2);
                component.Add(w2);
            } while (w2 != v);
            components.Add(component);
        }

        foreach (var node in nodes.OrderBy(n => n, StringComparer.Ordinal))
            if (!index.ContainsKey(node)) StrongConnect(node);

        return components.OrderByDescending(c => c.Count).ThenBy(c => c[0], StringComparer.Ordinal)
            .FirstOrDefault() ?? [];
    }
}
