using System.Text.RegularExpressions;

namespace AgentStudio.Git;

public partial class GitService
{
    /// <summary>Publisher keys in the complete base..tip range. Null means Git could not read it.</summary>
    internal (string[] Keys, string? Detail)? DeployRangeCardKeys(string repoRoot, string from, string to)
    {
        var (shallow, _, status) = RunGitArgs(repoRoot, "rev-parse", "--is-shallow-repository");
        if (status != 0 || shallow.Trim() != "false") return null;
        var (output, _, code) = RunGitArgs(repoRoot, "log", "--reverse", "--topo-order", "-z",
            "--format=%H%x00%P%x00%s%x00%B", $"{from}..{to}", RevisionsOnly);
        if (code != 0) return null;
        var fields = output.Split('\0');
        var publications = new List<(string Sha, string Parent, string? Key, bool NetChange, string? Source)>();
        for (var i = 0; i + 3 < fields.Length; i += 4)
        {
            var match = ReleaseLineIntegration().Match(fields[i + 2]);
            var key = match.Success ? match.Groups[1].Value.ToUpperInvariant() : ParseIntegrationMergeKey(fields[i + 2]);
            var netChange = TryReadNetChangeReference(fields[i + 3], out var source);
            publications.Add((fields[i], fields[i + 1].Split(' ')[0], key, netChange, source));
        }

        var references = publications.Where(commit => commit.NetChange && commit.Source is not null)
            .Select(commit => commit.Source!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var sources = ResolveDeploySources(repoRoot, references);
        var graph = ReadDeploySourceHistory(repoRoot, sources.Values.Concat(
            publications.Where(commit => commit.NetChange).Select(commit => commit.Parent)));

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>();
        var unresolved = new List<string>();
        foreach (var commit in publications)
        {
            var key = commit.Key;
            if (commit.NetChange)
            {
                key = commit.Source is not null && sources.TryGetValue(commit.Source, out var sha)
                    ? FindDeploySourceKey(graph, sha, commit.Parent) : null;
                if (key is null) unresolved.Add(AbbreviateSha(commit.Sha));
            }
            if (key is not null && keys.Add(key)) ordered.Add(key);
        }
        var detail = unresolved.Count == 0 ? null
            : $"Could not resolve {unresolved.Count} net change(s) to cards ({string.Join(", ", unresolved)}). Repost this record when the source deliveries are available.";
        return (ordered.ToArray(), detail);
    }

    private Dictionary<string, string> ResolveDeploySources(string repoRoot, string[] references)
    {
        var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (references.Length == 0) return sources;
        var (output, _, code) = RunGitArgs(repoRoot, ["cat-file", "--batch-check=%(objectname) %(objecttype)"],
            string.Join('\n', references.Select(reference => reference + "^{commit}")) + "\n");
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (code != 0 || lines.Length != references.Length) return sources;
        for (var i = 0; i < references.Length; i++)
        {
            const string suffix = " commit";
            if (lines[i].EndsWith(suffix, StringComparison.Ordinal))
                sources[references[i]] = lines[i][..^suffix.Length];
        }
        return sources;
    }

    private sealed record DeploySourceCommit(string[] Parents, string? TaskKey);

    // One ancestry walk for all source tips and publication parents. The parent
    // histories let each delivery stop at its own develop boundary.
    private Dictionary<string, DeploySourceCommit> ReadDeploySourceHistory(string repoRoot, IEnumerable<string> tips)
    {
        var graph = new Dictionary<string, DeploySourceCommit>(StringComparer.OrdinalIgnoreCase);
        var revisions = tips.Where(tip => tip.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (revisions.Length == 0) return graph;
        var (output, _, code) = RunGitArgs(repoRoot,
            ["log", "-z", "--format=%H%x00%P%x00%(trailers:key=Agent-Studio-Task,valueonly,separator=%x1f)", "--stdin"],
            string.Join('\n', revisions) + "\n");
        if (code != 0) return graph;
        var fields = output.Split('\0');
        for (var i = 0; i + 2 < fields.Length; i += 3)
        {
            var task = fields[i + 2].Trim();
            graph[fields[i]] = new(fields[i + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries),
                DeliveryTaskKey().IsMatch(task) ? task.ToUpperInvariant() : null);
        }
        return graph;
    }

    private static string? FindDeploySourceKey(Dictionary<string, DeploySourceCommit> graph, string source, string publicationParent)
    {
        var published = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(publicationParent);
        while (pending.TryPop(out var sha))
        {
            if (!published.Add(sha) || !graph.TryGetValue(sha, out var commit)) continue;
            foreach (var parent in commit.Parents) pending.Push(parent);
        }

        // A delivery merges develop as a side parent. Only follow the delivery
        // line, and never attribute a commit already in develop before publication.
        while (!published.Contains(source) && graph.TryGetValue(source, out var commit))
        {
            if (commit.TaskKey is not null) return commit.TaskKey;
            if (commit.Parents.Length == 0) break;
            source = commit.Parents[0];
        }
        return null;
    }

    [GeneratedRegex(@"^Integrate ([A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*-[0-9]+):")]
    private static partial Regex ReleaseLineIntegration();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*-[0-9]+$")]
    private static partial Regex DeliveryTaskKey();
}
