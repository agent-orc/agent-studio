using AgentStudio.Pipeline;

namespace AgentStudio.Git;

/// <summary>Result of bringing a checked-out branch to its published tip (AGT-4759).</summary>
public sealed record PublishedTipSyncResult(
    bool Success,
    string? PreviousTip,
    string? PublishedTip,
    IReadOnlyList<string> ChangedPaths,
    string? Error)
{
    public bool Moved => PreviousTip is not null && PublishedTip is not null
        && !string.Equals(PreviousTip, PublishedTip, StringComparison.OrdinalIgnoreCase);

    internal static PublishedTipSyncResult Failed(string error) => new(false, null, null, [], error);
}

public enum PlatformCommitReplayOutcome
{
    /// <summary>A new commit carries the change on top of the published tip.</summary>
    Replayed,
    /// <summary>The published tip already carries the change; nothing is left to push.</summary>
    AlreadyApplied,
    /// <summary>The change conflicts with the published tip.</summary>
    Conflict,
    /// <summary>The replay could not be decided; the obligation stays for a later attempt.</summary>
    Failed,
}

public sealed record PlatformCommitReplayResult(
    PlatformCommitReplayOutcome Outcome,
    string? ReplayedSha,
    IReadOnlyList<string> ConflictedFiles,
    string? Error);

public partial class GitService
{
    /// <summary>
    /// AGT-4759: fast-forwards the checked-out <paramref name="branch"/> of
    /// <paramref name="checkout"/> to <c>origin/&lt;branch&gt;</c> before a
    /// platform-owned commit, so that commit lands on the published tip. Card
    /// integrations publish from the detached integration worktree and never
    /// move this checkout, which otherwise falls behind origin. A branch that
    /// is ahead of or diverged from origin is left in place.
    /// <see cref="PublishedTipSyncResult.ChangedPaths"/> names the
    /// <paramref name="guardedPaths"/> the fast-forward changed.
    /// </summary>
    public PublishedTipSyncResult FastForwardCheckoutToPublished(
        string checkout, string branch, IReadOnlyCollection<string> guardedPaths, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(checkout) || !Directory.Exists(checkout) || !IsLikelyBranchName(branch))
            return PublishedTipSyncResult.Failed("Invalid checkout or branch.");
        var (head, _, headCode) = RunGitArgs(checkout, "symbolic-ref", "--quiet", "--short", "HEAD");
        if (headCode != 0 || head.Trim() != branch)
            return PublishedTipSyncResult.Failed($"The checkout does not have '{branch}' checked out.");

        var fetched = FetchIntegrationBranch(checkout, branch, ct);
        if (fetched.Outcome == IntegrationBranchSyncOutcome.NoRemote)
            return new(true, null, null, [], null);
        if (!fetched.Success)
            return PublishedTipSyncResult.Failed(fetched.Error ?? $"origin/{branch} could not be fetched.");
        var local = GetBranchTip(checkout, $"refs/heads/{branch}");
        var published = GetBranchTip(checkout, $"refs/remotes/origin/{branch}");
        if (local is null || published is null)
            return PublishedTipSyncResult.Failed($"'{branch}' or origin/{branch} is unavailable.");
        if (string.Equals(local, published, StringComparison.OrdinalIgnoreCase)
            || IsAncestor(checkout, published, local))
            return new(true, local, local, [], null);
        if (!IsAncestor(checkout, local, published))
            return PublishedTipSyncResult.Failed($"Local {branch} has commits outside origin/{branch}.");

        var (_, error, code) = RunGitArgs(checkout, "merge", "--ff-only", published);
        if (code != 0)
        {
            RecordCheckoutLag(checkout, branch, published, error.Trim());
            return PublishedTipSyncResult.Failed($"Checkout fast-forward failed: {error.Trim()}");
        }
        _checkoutLagStates.TryRemove(LagKey(checkout, branch), out _);
        _fastForwardedCheckouts[LagKey(checkout, branch)] = published;

        IReadOnlyList<string> changed = [];
        if (guardedPaths.Count > 0)
        {
            var (names, _, diffCode) = RunGitArgs(checkout,
                ["diff", "--name-only", "--no-renames", local, published, "--", .. guardedPaths]);
            changed = diffCode == 0
                ? names.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : [.. guardedPaths];
        }
        _logger.LogInformation(
            "Checkout {Path} was fast-forwarded with {Branch} to published {Sha} before a platform commit",
            checkout, branch, AbbreviateSha(published));
        return new(true, local, published, changed, null);
    }

    /// <summary>
    /// AGT-4759: replays one platform-owned commit onto <paramref name="publishedTip"/>
    /// with the same in-memory merge the integration rebase uses. No checkout,
    /// index or branch moves; the new commit is only an object until it is pushed.
    /// </summary>
    public PlatformCommitReplayResult ReplayPlatformCommit(string repoRoot, string commitSha, string publishedTip)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)
            || !ReviewSubjectStore.IsValidResultSha(commitSha) || !ReviewSubjectStore.IsValidResultSha(publishedTip))
            return ReplayFailed("Invalid replay subject.");
        if (IsAncestor(repoRoot, commitSha, publishedTip))
            return new(PlatformCommitReplayOutcome.AlreadyApplied, null, [], null);
        var (parents, parentError, parentCode) = RunGitArgs(repoRoot, "rev-list", "--parents", "-n", "1", commitSha);
        if (parentCode != 0)
            return ReplayFailed($"The commit could not be read: {parentError.Trim()}");
        if (parents.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length != 2)
            return ReplayFailed("Only a single-parent platform commit can be replayed.");

        // A native install's service user may have no Git identity (AGT-3654).
        var replay = TryMechanicalTreeReplay(repoRoot, publishedTip, [commitSha], _studioCommitIdentity);
        if (replay is null)
            return ReplayFailed("This Git version cannot replay a commit in memory (merge-tree --merge-base).");
        if (!replay.Success)
            return replay.FailureKind == MechanicalRebaseFailureKind.Conflict
                ? new(PlatformCommitReplayOutcome.Conflict, null, replay.ConflictedFiles, replay.Error)
                : ReplayFailed(replay.Error ?? "The replay failed.");
        var replayed = replay.RebasedTip!;
        var replayedTree = GetCommitTree(repoRoot, replayed);
        var publishedTree = GetCommitTree(repoRoot, publishedTip);
        if (replayedTree is null || publishedTree is null)
            return ReplayFailed("The replayed tree could not be read.");
        return replayedTree == publishedTree
            ? new(PlatformCommitReplayOutcome.AlreadyApplied, null, [], null)
            : new(PlatformCommitReplayOutcome.Replayed, replayed, [], null);

        static PlatformCommitReplayResult ReplayFailed(string error) =>
            new(PlatformCommitReplayOutcome.Failed, null, [], error);
    }

    /// <summary>
    /// AGT-4759: moves local <paramref name="branch"/> to the published commit
    /// that replaced <paramref name="replacedSha"/>. The branch moves only when
    /// every commit it carries outside <paramref name="publishedSha"/> is the
    /// replaced commit or patch-equivalent to a published one, so no local work
    /// is dropped. A held branch moves through its checkout and keeps
    /// uncommitted files (<c>reset --keep</c>); an unheld one by compare-and-swap.
    /// </summary>
    public GitWorktreeResult MoveBranchToReplayedCommit(
        string repoRoot, string branch, string replacedSha, string publishedSha)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot) || !IsLikelyBranchName(branch)
            || !ReviewSubjectStore.IsValidResultSha(replacedSha) || !ReviewSubjectStore.IsValidResultSha(publishedSha))
            return new GitWorktreeResult(false, null, "Invalid branch move.");
        var local = GetBranchTip(repoRoot, $"refs/heads/{branch}");
        if (local is null) return new GitWorktreeResult(false, repoRoot, $"Local branch '{branch}' is unavailable.");
        if (string.Equals(local, publishedSha, StringComparison.OrdinalIgnoreCase))
            return new GitWorktreeResult(true, repoRoot, null);

        var (cherry, cherryError, cherryCode) = RunGitArgs(repoRoot, "cherry", publishedSha, local);
        if (cherryCode != 0)
            return new GitWorktreeResult(false, repoRoot, $"Local commits could not be compared: {cherryError.Trim()}");
        var unique = cherry.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith("+ ", StringComparison.Ordinal))
            .Select(line => line[2..].Trim())
            .Where(sha => !string.Equals(sha, replacedSha, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (unique.Length > 0)
            return new GitWorktreeResult(false, repoRoot,
                $"Local {branch} carries commits outside origin: {string.Join(", ", unique.Select(AbbreviateSha))}.");

        var holder = WorktreeHolding(repoRoot, branch);
        if (holder is null)
            return UpdateBranchRef(repoRoot, branch, publishedSha, local) is { } refError
                ? new GitWorktreeResult(false, repoRoot, refError)
                : new GitWorktreeResult(true, repoRoot, null);

        var (_, error, code) = IsAncestor(holder, local, publishedSha)
            ? RunGitArgs(holder, "merge", "--ff-only", publishedSha)
            : RunGitArgs(holder, "reset", "--keep", publishedSha);
        if (code != 0)
        {
            RecordCheckoutLag(holder, branch, publishedSha, error.Trim());
            return new GitWorktreeResult(false, holder, $"Checkout could not move to {AbbreviateSha(publishedSha)}: {error.Trim()}");
        }
        _checkoutLagStates.TryRemove(LagKey(holder, branch), out _);
        _fastForwardedCheckouts[LagKey(holder, branch)] = publishedSha;
        return new GitWorktreeResult(true, holder, null);
    }

    /// <summary>The Git top level of <paramref name="path"/>, as integrations name the repository.</summary>
    public string RepositoryToplevel(string path) => ResolveGitToplevel(path) ?? path;
}
