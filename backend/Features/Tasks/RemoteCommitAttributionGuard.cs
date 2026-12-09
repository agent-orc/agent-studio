using System.Text.RegularExpressions;
using AgentStudio.Diagnostics;
using AgentStudio.Git;
using AgentStudio.Shared;

namespace AgentStudio.Tasks;

public sealed record RemoteCommitAttributionResult(
    bool Accepted,
    IReadOnlyList<TaskCommitInfo> Commits,
    string? Warning);

/// <summary>
/// Converts an exact remote runner branch range into task commit attribution.
/// The whole range is rejected when either the branch belongs to another task
/// or a commit subject names another card's work (AGT-2242 carried foreign
/// commits on 28.07.2026). The runner's own teardown salvage commit for this
/// task is exempt from the subject scan: its subject carries the card title,
/// which may name related cards (AGT-3717).
/// <para>AGT-3854: a subject is foreign only when it names no own key and at
/// least one key that the card does not reference itself (its relations,
/// title and brief). A finding or draft id such as <c>AGT-3794-F13</c> is not
/// a task key.</para>
/// <para>AGT-4812: an integration repair card starts from the result of the
/// card it repairs, so its delivery carries that card's commits. With the
/// repaired card's key as <c>linkedSourceKey</c>, a commit naming that one
/// card counts as attributable work of the repair. Every other key keeps the
/// rules above.</para>
/// </summary>
public static partial class RemoteCommitAttributionGuard
{
    internal static bool IsOwnedFallbackCommit(GitCommitInfo commit, string taskKey)
    {
        if (string.IsNullOrWhiteSpace(commit.Body)) return false;
        var lines = commit.Body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim()).ToArray();
        return lines.Contains($"Agent-Studio-Task: {taskKey.Trim()}", StringComparer.OrdinalIgnoreCase);
    }
    // A key directly followed by "-" and letters or digits is a finding or
    // draft id of that card (AGT-3794-F13, AGT-3796-D9), not a task key.
    [GeneratedRegex(@"\b[A-Z][A-Z0-9]{1,15}-\d+\b(?!-[A-Z0-9])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex TaskKeyPattern();

    // In the card's own text a finding id still names its card: a brief that
    // fixes AGT-3794-F13 references AGT-3794.
    [GeneratedRegex(@"\b[A-Z][A-Z0-9]{1,15}-\d+\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ReferencedKeyPattern();

    // Immutable ResultEnvelope refs are task-neutral by design:
    // <project>/results/run_<id>/fence-<n>/<result-sha>. Their identity is not the ref
    // name but the fenced result SHA the caller already verified against the
    // branch tip (InspectRemoteDeliveryCommitRange), so the task-key suffix
    // rule must not apply to them - it rejected EVERY envelope delivery and
    // left canonical remote cards without attributed commits ("No branch"
    // on reviewed cards, AGT-2434/AGT-2445).
    [GeneratedRegex(@"(^|/)results/run_[0-9a-f]{32}/(?:fence-[1-9][0-9]*/)?[0-9a-f]{40}$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ImmutableResultRefPattern();

    // A divergent salvage publishes the run's own result to
    // <card-branch>-collision-<local-sha>-<remote-sha> because the canonical
    // branch kept a foreign tip. That branch still belongs to this card, so its
    // range must be attributable - otherwise the reviewed delivery arrives with
    // an empty commits[], which is half of what AGT-2220 showed on 28.07.
    [GeneratedRegex(@"-collision-[0-9a-f]{7,64}-[0-9a-f]{7,64}$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DivergentCollisionSuffixPattern();

    public static RemoteCommitAttributionResult Attribute(
        string taskKey,
        string deliveryBranch,
        IReadOnlyList<GitCommitInfo> commits,
        string? repository = null,
        IReadOnlyCollection<string>? referencedKeys = null,
        IReadOnlyCollection<TaskCommitInfo>? previousCommits = null,
        Func<string, bool>? mergeParentOnIntegration = null,
        bool continuationRange = false,
        string? linkedSourceKey = null)
    {
        var expected = taskKey.Trim();
        var linkedSource = string.IsNullOrWhiteSpace(linkedSourceKey)
            || string.Equals(linkedSourceKey.Trim(), expected, StringComparison.OrdinalIgnoreCase)
            ? null : linkedSourceKey.Trim();
        var normalizedBranch = TaskIntegrationBranch.Name(deliveryBranch);
        var lastSegment = normalizedBranch
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault();
        var branchTaskKey = lastSegment is null
            ? null
            : DivergentCollisionSuffixPattern().Replace(lastSegment, string.Empty);
        if (!string.Equals(branchTaskKey, expected, StringComparison.OrdinalIgnoreCase)
            && !ImmutableResultRefPattern().IsMatch(normalizedBranch))
        {
            return Rejected(
                $"Remote commit attribution rejected: branch '{deliveryBranch}' does not belong to task '{expected}'.");
        }

        // A continuation may add only integration merges. Its earlier task
        // commits remain in the fenced range, but must still be task-owned.
        // Check the actual second parents, never a merge's editable subject.
        var previousShas = previousCommits?.Select(commit => commit.Sha)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        var newCommits = commits.Where(commit => !previousShas.Contains(commit.Sha)).ToList();
        // AGT-3968: a continuationRange is the integration merge-base range of
        // a round whose own pickup-base range was empty: the runner's develop
        // merge is the pickup base, or the round delivered the previous SHA
        // unchanged. It may add no new commit at all, and it may add only
        // integration merges; a new non-merge commit is never accepted on it.
        var mergeOnlyContinuation = previousShas.Count > 0
            && newCommits.All(commit => commit.IsMerge)
            && (newCommits.Count > 0 || continuationRange);
        // AGT-4695: the persisted chain can be empty while the delivery still
        // carries the card's own commits from an earlier attempt (AGT-4640: an
        // unchanged redelivery whose round added only a develop sync merge).
        // Such a continuation range is attributable only from task-owned
        // commits; a sync merge of the integration branch is never the basis.
        var orphanContinuation = continuationRange && previousShas.Count == 0;
        if (orphanContinuation && !commits.Any(commit => !commit.IsMerge))
            return new RemoteCommitAttributionResult(true, [], null);
        if (continuationRange && !mergeOnlyContinuation && !orphanContinuation)
            return Rejected($"Remote commit attribution rejected for '{expected}': the continuation range carries new commits that are not integration merges.");
        if (mergeOnlyContinuation || orphanContinuation)
        {
            // AGT-4812: a linked repair's delivery also carries the repaired
            // card's commits (AGT-4810 delivered AGT-4746's commits unchanged).
            var missing = commits.Where(commit => !commit.IsMerge
                && !IsOwnedFallbackCommit(commit, expected)
                && !NamesKey(commit.Subject, expected)
                && (linkedSource is null || !IsOwnedFallbackCommit(commit, linkedSource)
                    && !NamesKey(commit.Subject, linkedSource)))
                .Select(commit => $"{commit.ShortSha} ({commit.Subject})").ToList();
            missing.AddRange(newCommits.Where(commit => commit.IsMerge && (commit.ParentShas.Count < 2
                    || mergeParentOnIntegration is null
                    || commit.ParentShas.Skip(1).Any(parent => !mergeParentOnIntegration(parent))))
                .Select(commit => $"{commit.ShortSha} ({commit.Subject}; merge parent is not on the integration branch)"));
            if (missing.Count > 0)
                return Rejected($"Remote commit attribution rejected for '{expected}': commits lacking task attribution: {string.Join(", ", missing)}. The next round must publish task-owned commits without merging develop itself.");
        }

        foreach (var commit in commits)
        {
            if (RunnerSalvageCommit.IsTeardownFor(commit.Body, expected)) continue;
            if ((mergeOnlyContinuation || orphanContinuation) && commit.IsMerge) continue;
            if (linkedSource is not null && NamesKey(commit.Subject, linkedSource)) continue;
            if (ForeignKeyInSubject(commit.Subject, expected, referencedKeys) is { } foreign)
            {
                return Rejected(
                    $"Remote commit attribution rejected for '{expected}': commit {commit.ShortSha} names foreign task '{foreign}'.");
            }
        }

        var attributed = commits.Select(commit => new TaskCommitInfo
        {
            Sha = commit.Sha,
            ShortSha = commit.ShortSha,
            Message = commit.Body ?? commit.Subject,
            Repository = repository,
            Branch = TaskIntegrationBranch.Name(deliveryBranch),
            FilesChanged = commit.FilesChanged,
            At = commit.AuthorDateUtc,
            Attribution = CommitAttributionKinds.Automatic,
            Confidence = 1.0,
        }).ToList();
        return new RemoteCommitAttributionResult(true, attributed, null);
    }

    /// <summary>
    /// AGT-3968 / AGT-4695: true when the exact pickup range of a delivery
    /// cannot be the basis of its attribution and the integration merge-base
    /// range must be inspected instead. That is an empty pickup range of a card
    /// with a chain (a round that added nothing), and any pickup range without
    /// a task commit of its own (only develop sync merges, or nothing) when the
    /// persisted chain is empty: the card's earlier commits that the delivery
    /// still carries are the basis then, never the sync merge alone.
    /// </summary>
    public static bool NeedsContinuationRange(
        IReadOnlyCollection<GitCommitInfo> pickupRange,
        IReadOnlyCollection<TaskCommitInfo> persistedChain)
        => persistedChain.Count > 0
            ? pickupRange.Count == 0
            : pickupRange.All(commit => commit.IsMerge);

    /// <summary>
    /// AGT-3968: true when <paramref name="commits"/> records the result SHA
    /// for this run attempt. A commit the attempt produced carries its run
    /// attempt and result SHA. A delivery that re-delivers an earlier commit
    /// (a round that changed nothing) keeps that commit's first producer, so
    /// the result commit itself, recorded in this attempt's delivery
    /// generation, also counts.
    /// </summary>
    public static bool CoversDelivery(
        IEnumerable<TaskCommitInfo> commits, string? runAttemptId, string? resultSha)
    {
        if (string.IsNullOrWhiteSpace(runAttemptId) || string.IsNullOrWhiteSpace(resultSha)) return false;
        return commits.Any(commit =>
            string.Equals(commit.RunAttemptId, runAttemptId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(commit.ResultSha, resultSha, StringComparison.OrdinalIgnoreCase)
            || string.Equals(commit.DeliveryAttemptId, runAttemptId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(commit.Sha, resultSha, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The first key in <paramref name="subject"/> that makes the commit
    /// foreign work, or null. A subject naming <paramref name="taskKey"/> is
    /// the card's own; otherwise a key the card references is allowed.
    /// </summary>
    internal static string? ForeignKeyInSubject(
        string subject,
        string taskKey,
        IReadOnlyCollection<string>? referencedKeys = null)
    {
        var keys = TaskKeyPattern().Matches(subject).Select(match => match.Value).ToList();
        if (keys.Any(key => string.Equals(key, taskKey.Trim(), StringComparison.OrdinalIgnoreCase)))
            return null;
        return keys.FirstOrDefault(key => referencedKeys?.Contains(key, StringComparer.OrdinalIgnoreCase) != true);
    }

    /// <summary>True when <paramref name="subject"/> names the task key <paramref name="taskKey"/>.</summary>
    internal static bool NamesKey(string subject, string taskKey)
        => TaskKeyPattern().Matches(subject).Any(match =>
            string.Equals(match.Value, taskKey.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The first task key in <paramref name="subject"/> other than <paramref name="taskKey"/>.</summary>
    internal static string? OtherKeyInSubject(string subject, string taskKey)
        => TaskKeyPattern().Matches(subject)
            .Select(match => match.Value)
            .FirstOrDefault(key => !string.Equals(key, taskKey.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Task keys the card names itself: its relations, its title, and its
    /// brief (<c>prompt.md</c> and its extensions). A commit subject may name
    /// these without being foreign work.
    /// </summary>
    public static IReadOnlyCollection<string> CardReferencedKeys(TaskInfo? task, string? folderPath = null)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (task is null) return keys;
        void Collect(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (Match match in ReferencedKeyPattern().Matches(text)) keys.Add(match.Value);
        }
        foreach (var (_, target) in task.References.Enumerate()) Collect(target);
        Collect(task.Title);
        var folder = folderPath ?? task.FolderPath;
        if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
        {
            try
            {
                foreach (var path in Directory.EnumerateFiles(folder, "prompt*.md"))
                    Collect(File.ReadAllText(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An unreadable brief only narrows the allowed keys.
                SilentCatch.Note(ex, "RemoteCommitAttributionGuard: card brief unreadable");
            }
        }
        keys.Remove((task.Key ?? task.Id).Trim());
        return keys;
    }

    private static RemoteCommitAttributionResult Rejected(string warning)
        => new(false, [], warning);
}
