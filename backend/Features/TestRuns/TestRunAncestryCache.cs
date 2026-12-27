using System.Security.Cryptography;
using System.Text;
using AgentStudio.Diagnostics;

namespace AgentStudio.TestRuns;

internal sealed record TestRunDistances(
    IReadOnlyDictionary<string, Dictionary<string, int>> ToAncestors,
    IReadOnlyDictionary<string, Dictionary<string, int>> ToRuns)
{
    public static readonly TestRunDistances Empty = new(
        new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase));
}

internal sealed class TestRunAncestryCache
{
    private const long BudgetBytes = 160L * 1024 * 1024;
    private readonly ByteBudgetLruCache<Dictionary<string, int>> _distances = new(BudgetBytes);
    private long _computations;

    /// <summary>The distance maps for the memory monitor (AGT-5414).</summary>
    internal BoundedCacheReading Reading() => BoundedCacheReading.Of(
        nameof(TestRunAncestryCache), "distances", _distances, "Git (commit graph read and walk)");

    internal long Computations => Interlocked.Read(ref _computations);

    public TestRunDistances Read(
        string repo,
        IReadOnlyList<string> runCommits,
        IEnumerable<string> scopedCommits,
        IEnumerable<string> anchors,
        Func<string, IReadOnlyCollection<string>, IReadOnlyDictionary<string, IReadOnlyList<string>>> readGraph)
    {
        var runs = DistinctTips(runCommits).ToArray();
        var forward = DistinctTips(runs.Concat(scopedCommits)).ToArray();
        if (forward.Length == 0) return TestRunDistances.Empty;

        var prefix = CachePrefix(repo);
        // Anchor results answer queries against this set of runs. A run's state,
        // result, or branch does not affect the distances.
        var runSet = prefix is not null && runs.Length > 0 && runs.All(IsObjectId)
            ? prefix + Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(
                string.Join(',', runs.Select(sha => sha.ToLowerInvariant()).Order(StringComparer.Ordinal))))) + "\0"
            : null;
        var ancestorMaps = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var anchorMaps = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var missingForward = ReadCached(forward, prefix, ancestorMaps);
        var missingAnchors = ReadCached(DistinctTips(anchors), runSet, anchorMaps);

        if (missingForward.Count == 0 && missingAnchors.Count == 0)
            return new(ancestorMaps, anchorMaps);

        var refs = DistinctTips(missingForward.Concat(missingAnchors)).ToArray();
        var graph = readGraph(repo, refs);
        var canPublish = prefix is not null && prefix == CachePrefix(repo);
        foreach (var tip in missingForward)
        {
            var distances = Distances(graph, tip);
            ancestorMaps.Add(tip, distances);
            if (canPublish && IsObjectId(tip) && graph.ContainsKey(tip))
                Store(prefix!, tip, distances);
        }
        if (missingAnchors.Count > 0)
        {
            ReadAnchorDistances(graph, runs, missingAnchors, anchorMaps);
            if (canPublish && runSet is not null)
            {
                foreach (var anchor in missingAnchors)
                    if (IsObjectId(anchor) && graph.ContainsKey(anchor))
                        Store(runSet, anchor, anchorMaps[anchor]);
            }
        }
        Interlocked.Add(ref _computations, missingForward.Count + missingAnchors.Count);
        return new(ancestorMaps, anchorMaps);
    }

    private static void ReadAnchorDistances(
        IReadOnlyDictionary<string, IReadOnlyList<string>> graph,
        IReadOnlyList<string> runs,
        IReadOnlyList<string> anchors,
        Dictionary<string, Dictionary<string, int>> anchorMaps)
    {
        // A path from an anchor to a run through parent edges has the same
        // length as the reversed path. Walk from each run once and retain only
        // the answers for missing anchors. Every relevant edge was read from
        // those anchors even if none of the run tips needed a fresh map.
        var childrenByParent = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (child, parents) in graph)
        {
            foreach (var parent in parents)
            {
                if (!childrenByParent.TryGetValue(parent, out var children))
                    childrenByParent.Add(parent, children = []);
                children.Add(child);
            }
        }

        var maps = anchors.Select(anchor => new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)).ToArray();
        foreach (var run in runs)
        {
            var descendants = Distances(childrenByParent, run);
            for (var index = 0; index < anchors.Count; index++)
                if (descendants.TryGetValue(anchors[index], out var distance))
                    maps[index].Add(run, distance);
        }
        for (var index = 0; index < anchors.Count; index++)
            anchorMaps.Add(anchors[index], maps[index]);
    }

    private List<string> ReadCached(
        IEnumerable<string> tips, string? prefix, Dictionary<string, Dictionary<string, int>> result)
    {
        var missing = new List<string>();
        foreach (var tip in tips)
        {
            if (prefix is not null && IsObjectId(tip)
                && _distances.TryGet(prefix + tip.ToLowerInvariant(), static _ => true, out var cached))
                result.Add(tip, cached);
            else
                missing.Add(tip);
        }
        return missing;
    }

    private void Store(string prefix, string tip, Dictionary<string, int> distances)
    {
        var key = prefix + tip.ToLowerInvariant();
        // Charge dictionary capacity and each SHA string even when several
        // maps share the strings from the same graph read.
        var bytes = 256L + 2L * key.Length + 28L * distances.EnsureCapacity(0) + 152L * distances.Count;
        _distances.Set(key, distances, bytes);
    }

    private static string? CachePrefix(string repo)
    {
        var common = ReadOnlyGitRefFingerprint.ResolveCommonDirectory(repo);
        // Shallow boundaries, grafts and replace refs can change the Git view
        // of a fixed SHA. Packed replacements can only change on a rewrite.
        if (common is null || File.Exists(Path.Combine(common, "shallow"))
            || File.Exists(Path.Combine(common, "info", "grafts"))
            || Directory.Exists(Path.Combine(common, "refs", "replace"))
            || Directory.Exists(Path.Combine(common, "reftable")))
            return null;
        try
        {
            var packed = new FileInfo(Path.Combine(common, "packed-refs"));
            return packed.Exists ? $"{common}\0{packed.Length}:{packed.LastWriteTimeUtc.Ticks}\0" : $"{common}\0\0";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "TestRunAncestryCache: packed refs unavailable");
            return null;
        }
    }

    private static bool IsObjectId(string value) => value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit);

    private static IEnumerable<string> DistinctTips(IEnumerable<string> tips) => tips
        .Where(tip => !string.IsNullOrWhiteSpace(tip))
        .Distinct(StringComparer.OrdinalIgnoreCase);

    internal static Dictionary<string, int> Distances<TNeighbors>(
        IReadOnlyDictionary<string, TNeighbors> graph, string start)
        where TNeighbors : IReadOnlyList<string>
    {
        var distances = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [start] = 0 };
        var queue = new Queue<string>();
        queue.Enqueue(start);
        while (queue.TryDequeue(out var current))
        {
            if (!graph.TryGetValue(current, out var neighbors)) continue;
            var distance = distances[current] + 1;
            for (var index = 0; index < neighbors.Count; index++)
            {
                var next = neighbors[index];
                if (distances.TryAdd(next, distance)) queue.Enqueue(next);
            }
        }
        return distances;
    }
}
