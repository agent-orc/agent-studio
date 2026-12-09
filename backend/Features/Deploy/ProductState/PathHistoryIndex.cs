using System.Collections;
using AgentStudio.Git;

namespace AgentStudio.Deploy;

/// <summary>
/// Immutable path history of one integration tip (AGT-4785): for every path
/// the commits that changed it, newest first, and for each release commit the
/// commits it contains. Reads answer from memory; the background builder asks
/// Git once per new tip and once per new release commit.
/// </summary>
public sealed class PathHistoryIndex
{
    private readonly IReadOnlyList<string> _shas;
    private readonly IReadOnlyList<DateTime> _times;
    private readonly IReadOnlyDictionary<string, int[]> _paths;
    private readonly IReadOnlyDictionary<string, BitArray> _reachable;

    internal PathHistoryIndex(string tip, IReadOnlyList<string> shas, IReadOnlyList<DateTime> times,
        IReadOnlyDictionary<string, int[]> paths, IReadOnlyDictionary<string, BitArray> reachable)
    {
        Tip = tip;
        _shas = shas;
        _times = times;
        _paths = paths;
        _reachable = reachable;
    }

    public string Tip { get; }

    /// <summary>Commit ids that changed <paramref name="path"/>, newest first; empty for an unknown path.</summary>
    public IReadOnlyList<int> Changes(string path)
        => _paths.TryGetValue(Normalize(path), out var changes) ? changes : [];

    public ProductChange Change(int id) => new(_shas[id], _times[id]);

    /// <summary>Whether the release commit contains the change; null when its ancestry is unknown.</summary>
    public bool? Contains(string releaseCommit, int changeId)
        => _reachable.TryGetValue(releaseCommit, out var bits) ? changeId < bits.Length && bits[changeId] : null;

    /// <summary>Repository-relative with forward slashes, without a leading <c>./</c> or <c>/</c>.</summary>
    public static string Normalize(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        return normalized.TrimStart('/');
    }
}

/// <summary>
/// The mutable side of <see cref="PathHistoryIndex"/>, owned by one background
/// refresh at a time. Commit ids only grow: a release commit registers all its
/// ancestors before its reachability bits are cut, so a commit added later can
/// never be one of them.
/// </summary>
internal sealed class PathHistoryBuilder
{
    private readonly Dictionary<string, int> _ids = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _shas = [];
    private readonly List<DateTime> _times = [];
    private readonly Dictionary<string, List<int>> _paths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BitArray> _reachable = new(StringComparer.OrdinalIgnoreCase);
    private PathHistoryIndex? _snapshot;

    public string? Tip { get; private set; }

    /// <summary>Starts over from a full history of <paramref name="tip"/>, newest first.</summary>
    public void Reset(string tip, IReadOnlyList<PathChangeCommit> newestFirst)
    {
        _ids.Clear();
        _shas.Clear();
        _times.Clear();
        _paths.Clear();
        _reachable.Clear();
        foreach (var commit in newestFirst)
        {
            var id = Register(commit.Sha, commit.AtUtc);
            foreach (var path in commit.Paths) Changes(path).Add(id);
        }
        Tip = tip;
        _snapshot = null;
    }

    /// <summary>Adds the commits between the previous tip and <paramref name="tip"/>, newest first.</summary>
    public void Advance(string tip, IReadOnlyList<PathChangeCommit> newestFirst)
    {
        var added = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var commit in newestFirst)
        {
            var id = Register(commit.Sha, commit.AtUtc);
            foreach (var path in commit.Paths)
            {
                var normalized = PathHistoryIndex.Normalize(path);
                if (!added.TryGetValue(normalized, out var list)) added[normalized] = list = [];
                list.Add(id);
            }
        }
        foreach (var (path, ids) in added) Changes(path).InsertRange(0, ids);
        Tip = tip;
        _snapshot = null;
    }

    public bool HasReachable(string commit) => _reachable.ContainsKey(commit);

    /// <summary>Records the commits <paramref name="commit"/> contains (itself included).</summary>
    public void AddReachable(string commit, IReadOnlyList<string> reachableShas)
    {
        foreach (var sha in reachableShas) Register(sha, null);
        var bits = new BitArray(_shas.Count);
        foreach (var sha in reachableShas) bits[_ids[sha]] = true;
        _reachable[commit] = bits;
        _snapshot = null;
    }

    public PathHistoryIndex Snapshot()
        => _snapshot ??= new PathHistoryIndex(Tip ?? "", _shas.ToArray(), _times.ToArray(),
            _paths.ToDictionary(item => item.Key, item => item.Value.ToArray(), StringComparer.Ordinal),
            new Dictionary<string, BitArray>(_reachable, StringComparer.OrdinalIgnoreCase));

    private List<int> Changes(string path)
    {
        var normalized = PathHistoryIndex.Normalize(path);
        if (!_paths.TryGetValue(normalized, out var list)) _paths[normalized] = list = [];
        return list;
    }

    private int Register(string sha, DateTime? at)
    {
        if (_ids.TryGetValue(sha, out var id))
        {
            if (at is { } known && _times[id] == default) _times[id] = known;
            return id;
        }
        id = _shas.Count;
        _ids[sha] = id;
        _shas.Add(sha);
        _times.Add(at ?? default);
        return id;
    }
}
