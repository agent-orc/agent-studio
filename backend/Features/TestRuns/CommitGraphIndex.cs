namespace AgentStudio.TestRuns;

/// <summary>
/// A commit parent graph with numbered commits, so that many walks over one
/// history do not hash commit ids again.
/// </summary>
internal sealed class CommitGraphIndex
{
    private readonly Dictionary<string, int> _ids;
    private readonly int[][] _parents;
    private readonly int _commits;
    private readonly int[] _distances;
    private readonly Queue<int> _queue = new();
    private int[][]? _children;

    public CommitGraphIndex(IReadOnlyDictionary<string, IReadOnlyList<string>> graph)
    {
        _ids = new Dictionary<string, int>(graph.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var commit in graph.Keys) _ids.Add(commit, _ids.Count);
        _commits = _ids.Count;
        var parents = new List<int[]>(graph.Count);
        foreach (var commitParents in graph.Values)
        {
            var ids = new int[commitParents.Count];
            for (var index = 0; index < ids.Length; index++)
            {
                if (!_ids.TryGetValue(commitParents[index], out ids[index]))
                    _ids.Add(commitParents[index], ids[index] = _ids.Count);
            }
            parents.Add(ids);
        }
        while (parents.Count < _ids.Count) parents.Add([]);
        _parents = parents.ToArray();
        _distances = new int[_ids.Count];
    }

    /// <summary>True when Git listed the commit itself, so its whole history is in the graph.</summary>
    public bool Contains(string commit) => _ids.TryGetValue(commit, out var id) && id < _commits;

    /// <summary>
    /// Walks breadth first from <paramref name="start"/> along parent edges, or
    /// along child edges, until every target is found or no commit is left.
    /// The returned lookup is valid until the next walk.
    /// </summary>
    public Func<string, int?> Walk(string start, IEnumerable<string> targets, bool children = false)
    {
        var neighbors = children ? _children ??= InvertParents() : _parents;
        // A target outside the graph stays open, so the walk covers everything.
        var open = targets.Select(target => _ids.GetValueOrDefault(target, -1)).ToHashSet();
        Array.Fill(_distances, -1);
        _queue.Clear();
        var first = _ids[start];
        _distances[first] = 0;
        open.Remove(first);
        _queue.Enqueue(first);
        while (open.Count > 0 && _queue.TryDequeue(out var current))
        {
            foreach (var next in neighbors[current])
            {
                if (_distances[next] >= 0) continue;
                _distances[next] = _distances[current] + 1;
                open.Remove(next);
                _queue.Enqueue(next);
            }
        }
        return commit => _ids.TryGetValue(commit, out var id) && _distances[id] >= 0 ? _distances[id] : null;
    }

    private int[][] InvertParents()
    {
        var children = new List<int>[_parents.Length];
        for (var child = 0; child < _parents.Length; child++)
            foreach (var parent in _parents[child])
                (children[parent] ??= []).Add(child);
        return Array.ConvertAll(children, list => list?.ToArray() ?? []);
    }
}
