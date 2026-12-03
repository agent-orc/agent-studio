using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentStudio.Git;

/// <summary>Verdict of <see cref="GitService.PrecheckQueuedDelivery"/>.</summary>
public enum QueuedDeliveryPrecheckVerdict
{
    /// <summary>The lane would integrate the delivery on this tip without an agent.</summary>
    Clean,
    /// <summary>The lane would end the delivery with an automatic conflict round on this tip.</summary>
    Conflict,
    /// <summary>The read-only check cannot decide; the lane head decides as before.</summary>
    Undecided,
}

/// <summary>
/// AGT-4657: outcome of a read-only conflict check of a queued delivery
/// against a published integration tip. <see cref="Result"/> is set only for
/// <see cref="QueuedDeliveryPrecheckVerdict.Conflict"/> and has the exact shape
/// the lane's own merge returns for the same conflict.
/// </summary>
public sealed record QueuedDeliveryPrecheck(
    QueuedDeliveryPrecheckVerdict Verdict,
    string Detail,
    MergeIntoIntegrationResult? Result = null);

public partial class GitService
{
    private const string AppendOnlyRegistryDirectory = ".agent-studio/append-only-registries";

    /// <summary>
    /// AGT-4657: decides, without a checkout, an index, a fetch or a ref
    /// update, whether the lane merge of <paramref name="deliverySha"/> into
    /// <paramref name="integrationTip"/> ends in an automatic conflict round.
    /// It follows the lane's stages in <see cref="MergeRefIntoIntegrationCore"/>:
    /// a delivery with merge commits takes the net-change replay; a linear one
    /// takes the direct merge, the mechanical merge (rerere and registered
    /// append-only union) and the commit-by-commit replay. Git writes only
    /// unreferenced tree and commit objects. Whenever a later lane stage could
    /// still resolve the conflict and this check cannot prove otherwise, the
    /// verdict is <see cref="QueuedDeliveryPrecheckVerdict.Undecided"/>, so no
    /// round is ever started for a delivery the lane would have integrated.
    /// A conflict verdict is captured in the conflict ledger of an active
    /// <see cref="IntegrationConflictCapture"/> scope, as the lane captures it.
    /// </summary>
    public QueuedDeliveryPrecheck PrecheckQueuedDelivery(
        string repoRoot, string integrationBranch, string integrationTip, string deliverySha)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return Undecided("repository-missing");
        if (!ReviewSubjectStore.IsValidResultSha(integrationTip) || !ReviewSubjectStore.IsValidResultSha(deliverySha))
            return Undecided("invalid-sha");
        foreach (var sha in new[] { integrationTip, deliverySha })
        {
            var (_, _, present) = RunGitArgs(repoRoot, "cat-file", "-e", sha + "^{commit}");
            if (present != 0) return Undecided($"object-missing {AbbreviateSha(sha)}");
        }

        if (TryIsAncestor(repoRoot, deliverySha, integrationTip) is not { } contained)
            return Undecided("ancestry-unavailable");
        if (contained) return Clean("contained");
        if (TryIsAncestor(repoRoot, integrationTip, deliverySha) is not { } descends)
            return Undecided("ancestry-unavailable");
        if (descends) return Clean("tip-is-ancestor");
        using var pinned = IntegrationConflictCapture.Pin(deliverySha, integrationTip, integrationBranch);

        var (mergeBaseRaw, _, mergeBaseCode) = RunGitArgs(repoRoot, "merge-base", deliverySha, integrationTip);
        var mergeBase = mergeBaseRaw.Trim();
        if (mergeBaseCode != 0 || !ReviewSubjectStore.IsValidResultSha(mergeBase))
            return Undecided("merge-base-unavailable");
        var (merges, _, mergeCountCode) = RunGitArgs(repoRoot,
            "rev-list", "--count", "--merges", $"{mergeBase}..{deliverySha}", RevisionsOnly);
        if (mergeCountCode != 0 || !int.TryParse(merges.Trim(), out var mergeCount))
            return Undecided("history-unavailable");

        if (mergeCount > 0)
        {
            var (netTree, netCode) = MergeTreeNames(repoRoot, integrationTip, deliverySha, mergeBase);
            if (netCode == 0) return Clean("net-change-clean");
            if (netCode != 1 || netTree.Files.Count == 0) return Undecided("net-change-unavailable");
            TryCaptureIntegrationConflict(repoRoot, netTree.Files, netTree.Tree);
            var report = new IntegrationConflictReport
            {
                IntegrationBranch = integrationBranch, IntegrationTipSha = integrationTip,
                DeliverySha = deliverySha, ConflictedFiles = netTree.Files.ToList(),
                ConflictedFileCount = netTree.Files.Count,
                Stages = [new() { Stage = "net-change-replay", Outcome = "conflict",
                    ConflictedFileCount = netTree.Files.Count }],
            };
            return new(QueuedDeliveryPrecheckVerdict.Conflict, "net-change-conflict",
                MergeIntoIntegrationResult.RequiresAgentRound(netTree.Files,
                    $"Net-change replay conflicted: {string.Join(", ", netTree.Files)}.", report));
        }

        var (direct, directCode) = MergeTreeNames(repoRoot, integrationTip, deliverySha, mergeBase: null);
        if (directCode == 0) return Clean("direct-merge-clean");
        if (directCode != 1 || direct.Files.Count == 0) return Undecided("direct-merge-unavailable");
        if (DeliveryReportPathPolicy.AreOnlyReportConflicts(direct.Files)
            && (HasPathAt(repoRoot, integrationTip, DeliveryReportPathPolicy.OptInPath) != false
                || HasPathAt(repoRoot, deliverySha, DeliveryReportPathPolicy.OptInPath) != false))
            return Clean("report-paths-only");
        if (MechanicalMergeMayResolve(repoRoot, integrationTip, deliverySha, direct) is not false)
            return Undecided("mechanical-merge-may-resolve");

        var commits = ReadFirstParentRange(repoRoot, mergeBase, deliverySha, out _);
        if (commits is null || commits.Count == 0) return Undecided("delivery-commits-unavailable");
        var replay = TryMechanicalTreeReplay(repoRoot, integrationTip, commits);
        if (replay is null) return Undecided("tree-replay-unsupported");
        if (replay.Success) return Clean("rebase-fallback-clean");
        if (replay.FailureKind != MechanicalRebaseFailureKind.Conflict || replay.ConflictedFiles.Count == 0)
            return Undecided("rebase-fallback-unavailable");

        TryCaptureIntegrationConflict(repoRoot, direct.Files, direct.Tree);
        string[] arguments = ["merge-tree", "--write-tree", "--name-only", "--no-messages", "-z",
            integrationTip, deliverySha];
        var conflictReport = BuildIntegrationConflictReport(repoRoot, integrationBranch, integrationTip,
            deliverySha, direct.Files, direct.Files, replay, arguments, string.Empty);
        return new(QueuedDeliveryPrecheckVerdict.Conflict, "merge-conflict",
            MergeIntoIntegrationResult.RequiresAgentRound(
                direct.Files.Concat(replay.ConflictedFiles).Distinct(StringComparer.Ordinal).ToArray(),
                conflictReport.RenderDetail(), conflictReport));

        static QueuedDeliveryPrecheck Clean(string detail) => new(QueuedDeliveryPrecheckVerdict.Clean, detail);
        static QueuedDeliveryPrecheck Undecided(string detail) => new(QueuedDeliveryPrecheckVerdict.Undecided, detail);
    }

    private sealed record MergeTreeOutcome(string Tree, IReadOnlyList<string> Files);

    private static (MergeTreeOutcome Outcome, int Code) MergeTreeNames(
        string repoRoot, string integrationTip, string deliverySha, string? mergeBase)
    {
        var arguments = new List<string> { "merge-tree", "--write-tree", "--name-only", "--no-messages", "-z" };
        if (mergeBase is not null) arguments.Add("--merge-base=" + mergeBase);
        arguments.Add(integrationTip);
        arguments.Add(deliverySha);
        var (output, _, code) = RunGitArgs(repoRoot, arguments.ToArray());
        var fields = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return (new MergeTreeOutcome(fields.FirstOrDefault()?.Trim() ?? string.Empty,
            fields.Skip(1).Distinct(StringComparer.Ordinal).ToArray()), code);
    }

    private static bool? HasPathAt(string repoRoot, string sha, string path)
    {
        var (_, _, code) = RunGitArgs(repoRoot, "cat-file", "-e", $"{sha}:{path}");
        return code switch { 0 => true, 128 => false, _ => null };
    }

    /// <summary>
    /// False only when no conflicted file can be resolved by the lane's
    /// mechanical merge: no registered append-only rule names it in either
    /// tree, and no recorded rerere resolution matches its conflict hunks.
    /// Null when a fact cannot be read.
    /// </summary>
    private bool? MechanicalMergeMayResolve(string repoRoot, string integrationTip, string deliverySha,
        MergeTreeOutcome direct)
    {
        var registered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var revision in new[] { integrationTip, deliverySha })
        {
            if (RegisteredAppendOnlyPaths(repoRoot, revision) is not { } paths) return null;
            registered.UnionWith(paths);
        }
        var unresolved = direct.Files.Where(path => !registered.Contains(path)).ToArray();
        if (unresolved.Length == 0) return true;

        var (commonDir, _, commonCode) = RunGitArgs(repoRoot, "rev-parse", "--path-format=absolute", "--git-common-dir");
        if (commonCode != 0 || string.IsNullOrWhiteSpace(commonDir)) return null;
        var rrCache = Path.Combine(commonDir.Trim(), "rr-cache");
        try
        {
            if (!Directory.Exists(rrCache)
                || !Directory.EnumerateFiles(rrCache, "postimage*", SearchOption.AllDirectories).Any())
                return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AgentStudio.Diagnostics.SilentCatch.Note(ex, "GitService: rerere cache unreadable for the queued conflict precheck");
            return null;
        }

        if (!ReviewSubjectStore.IsValidResultSha(direct.Tree)) return null;
        var contents = ReadFilesAtRevision(repoRoot, direct.Tree, unresolved);
        if (contents.Failure is not null) return null;
        foreach (var path in unresolved)
        {
            // A deleted or binary side has no hunk that rerere could replay.
            if (contents.Files.GetValueOrDefault(path) is not { } text || text.Contains('\0')) return false;
            // A lossy decode would hash other bytes than rerere did.
            if (text.Contains('\uFFFD')) return null;
            if (RerereConflictId(text) is not { } id) return null;
            var entry = Path.Combine(rrCache, id);
            try
            {
                if (!Directory.Exists(entry) || !Directory.EnumerateFiles(entry, "postimage*").Any())
                    return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AgentStudio.Diagnostics.SilentCatch.Note(ex, "GitService: rerere resolution unreadable for the queued conflict precheck");
                return null;
            }
        }
        return true;
    }

    private IReadOnlyList<string>? RegisteredAppendOnlyPaths(string repoRoot, string revision)
    {
        if (ListFilesAtCommit(repoRoot, revision, AppendOnlyRegistryDirectory) is not { } files) return null;
        var rules = files.Where(file => file.EndsWith(".json", StringComparison.Ordinal)).ToArray();
        if (rules.Length == 0) return [];
        var contents = ReadFilesAtRevision(repoRoot, revision, rules);
        if (contents.Failure is not null) return null;
        var paths = new List<string>();
        foreach (var text in contents.Files.Values)
        {
            if (text is null) continue;
            try
            {
                if (JsonSerializer.Deserialize<AppendOnlyRegistry>(text, AppendOnlyRegistryJson)?.Path is { Length: > 0 } path)
                    paths.Add(path);
            }
            catch (JsonException ex)
            {
                // The lane ignores an unreadable rule as well; it registers nothing.
                AgentStudio.Diagnostics.SilentCatch.Note(ex, "GitService: unreadable append-only registration for the queued conflict precheck");
            }
        }
        return paths;
    }

    private static readonly JsonSerializerOptions AppendOnlyRegistryJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The conflict id <c>git rerere</c> records for one file (rerere.c,
    /// handle_path): SHA-1 over each top-level hunk's two sides, the smaller
    /// side first, each followed by a NUL byte. A common ancestor section is
    /// ignored and a nested conflict is normalized into its side. Null when the
    /// text has no complete hunk.
    /// </summary>
    internal static string? RerereConflictId(string text, int markerSize = 7)
    {
        var lines = SplitKeepingNewlines(text);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var index = 0;
        var hunks = 0;
        while (index < lines.Count)
        {
            var line = lines[index++];
            if (!IsConflictMarker(line, '<', markerSize)) continue;
            if (NormalizeConflict(lines, ref index, markerSize) is not { } sides) return null;
            hash.AppendData(sides.One);
            hash.AppendData([0]);
            hash.AppendData(sides.Two);
            hash.AppendData([0]);
            hunks++;
        }
        return hunks == 0 ? null : Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static (byte[] One, byte[] Two)? NormalizeConflict(IReadOnlyList<string> lines, ref int index, int markerSize)
    {
        var one = new List<byte>();
        var two = new List<byte>();
        var side = 0; // 0 = first side, 1 = common ancestor, 2 = second side
        while (index < lines.Count)
        {
            var line = lines[index++];
            if (IsConflictMarker(line, '<', markerSize))
            {
                if (NormalizeConflict(lines, ref index, markerSize) is not { } nested) return null;
                var target = side == 0 ? one : two;
                target.AddRange(Encoding.UTF8.GetBytes(new string('<', markerSize) + "\n"));
                target.AddRange(nested.One);
                target.AddRange(Encoding.UTF8.GetBytes(new string('=', markerSize) + "\n"));
                target.AddRange(nested.Two);
                target.AddRange(Encoding.UTF8.GetBytes(new string('>', markerSize) + "\n"));
            }
            else if (IsConflictMarker(line, '|', markerSize))
            {
                if (side != 0) return null;
                side = 1;
            }
            else if (IsConflictMarker(line, '=', markerSize))
            {
                if (side == 2) return null;
                side = 2;
            }
            else if (IsConflictMarker(line, '>', markerSize))
            {
                if (side != 2) return null;
                var first = one.ToArray();
                var second = two.ToArray();
                return CompareBytes(first, second) > 0 ? (second, first) : (first, second);
            }
            else if (side == 0) one.AddRange(Encoding.UTF8.GetBytes(line));
            else if (side == 2) two.AddRange(Encoding.UTF8.GetBytes(line));
        }
        return null;
    }

    private static int CompareBytes(byte[] left, byte[] right)
    {
        var common = left.AsSpan(0, Math.Min(left.Length, right.Length))
            .SequenceCompareTo(right.AsSpan(0, Math.Min(left.Length, right.Length)));
        return common != 0 ? common : left.Length.CompareTo(right.Length);
    }

    private static bool IsConflictMarker(string line, char marker, int markerSize)
    {
        if (line.Length <= markerSize) return false;
        for (var i = 0; i < markerSize; i++)
            if (line[i] != marker) return false;
        var after = line[markerSize];
        return marker is '<' or '>' ? after == ' ' : after is ' ' or '\t' or '\n' or '\r' or '\v' or '\f';
    }

    private static List<string> SplitKeepingNewlines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var end = text.IndexOf('\n', start);
            if (end < 0) { lines.Add(text[start..]); break; }
            lines.Add(text[start..(end + 1)]);
            start = end + 1;
        }
        return lines;
    }
}
