using AgentStudio.Git;

namespace AgentStudio.Integration;

/// <summary>
/// AGT-4759: replay of a rejected platform-owned commit. Origin rejects an
/// exact-SHA push as non-fast-forward when the commit was written onto a local
/// branch that card integrations left behind. The worker replays that commit
/// onto origin's current tip in memory, pushes the new commit without force,
/// moves the local branch to it and retires the old obligation. A conflict
/// parks the obligation and raises one advisory instead of retrying forever.
/// </summary>
public sealed partial class WorkspaceArtifactPushWorker
{
    private static readonly TimeSpan ReplayLeaseWait = TimeSpan.FromSeconds(30);

    private sealed record ReplayAttempt(
        PlatformCommitReplayOutcome Outcome,
        string? ReplayedSha,
        string? PublishedTip,
        IReadOnlyList<string> ConflictedFiles,
        string? Error);

    private bool CanReplay(WorkspaceArtifactPushRequest request, PushGitResult result) =>
        request.AllowReplay && _git != null && request.Sha != null && IsNonFastForwardRejection(result.Error);

    internal static bool IsNonFastForwardRejection(string? error) =>
        error != null
        && (error.Contains("(non-fast-forward)", StringComparison.Ordinal)
            || error.Contains("(fetch first)", StringComparison.Ordinal));

    private async Task<ReplayAttempt> ReplayRejectedAsync(WorkspaceArtifactPushRequest request, CancellationToken ct)
    {
        var tip = await ObservePublishedTipAsync(request, ct).ConfigureAwait(false);
        if (tip == null)
            return new(PlatformCommitReplayOutcome.Failed, null, null, [], $"origin/{request.TargetBranch} could not be observed.");
        // Always replay the original commit, never an earlier replay of it.
        var replay = _git!.ReplayPlatformCommit(request.RepositoryRoot, request.Sha!, tip);
        return new(replay.Outcome, replay.ReplayedSha, tip, replay.ConflictedFiles, replay.Error);
    }

    /// <summary>
    /// Records that <paramref name="publishedSha"/> on origin carries the change
    /// of the obligation's commit and moves the local branch there. The caller
    /// then acknowledges, which retires the old SHA obligation.
    /// </summary>
    private async Task CompleteReplayAsync(WorkspaceArtifactPushRequest request, string publishedSha, CancellationToken ct)
    {
        _logger.LogInformation(
            "workspace-artifact-push-replayed jobId={JobId} repo={Repo} branch={Branch} replacedSha={ReplacedSha} publishedSha={PublishedSha}",
            request.JobId, request.RepositoryRoot, request.TargetBranch, request.Sha, publishedSha);
        RefMutationLeaseService.Lease? lease = null;
        try
        {
            if (_refLeases != null && !string.IsNullOrWhiteSpace(request.Project))
            {
                using var admission = CancellationTokenSource.CreateLinkedTokenSource(ct);
                admission.CancelAfter(ReplayLeaseWait);
                lease = await _refLeases.AcquireAsync(request.Project!,
                    _git!.RepositoryToplevel(request.RepositoryRoot), request.TargetBranch, admission.Token)
                    .ConfigureAwait(false);
            }
            var moved = _git!.MoveBranchToReplayedCommit(
                request.RepositoryRoot, request.TargetBranch, request.Sha!, publishedSha);
            if (!moved.Success)
                _logger.LogWarning(
                    "workspace-artifact-push-replay local branch kept repo={Repo} branch={Branch} reason={Reason}",
                    request.RepositoryRoot, request.TargetBranch, moved.Error);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            // The push is published; a later platform commit fast-forwards or replays again.
            _logger.LogWarning(ex, "workspace-artifact-push-replay local branch move skipped repo={Repo} branch={Branch}",
                request.RepositoryRoot, request.TargetBranch);
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private async Task ParkConflictAsync(WorkspaceArtifactPushRequest request, ReplayAttempt replay, CancellationToken ct)
    {
        var files = replay.ConflictedFiles.Count == 0 ? "(unknown)" : string.Join(", ", replay.ConflictedFiles);
        _logger.LogError(
            "workspace-artifact-push-replay-conflict jobId={JobId} repo={Repo} branch={Branch} sha={Sha} publishedTip={Tip} files={Files}",
            request.JobId, request.RepositoryRoot, request.TargetBranch, request.Sha, replay.PublishedTip, files);
        // Park before the advisory: a park that failed leaves the obligation
        // for the next sweep, which decides again and raises at most once.
        if (!_queue.Park(request)) return;
        await RaiseAdvisoryAsync(request, "platform-commit-replay-conflict",
            $"Platform commit {request.Sha} ({request.JobId}) conflicts with origin/{request.TargetBranch} at {replay.PublishedTip} and was not published. Conflicted files: {files}. Repository: {request.RepositoryRoot}. Studio stopped retrying it; redo the change on the current branch.",
            "replay-conflict", replay.Error ?? "replay conflict", 1, ct).ConfigureAwait(false);
    }
}
