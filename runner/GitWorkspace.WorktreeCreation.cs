namespace AgentRunner;

public sealed partial class GitWorkspace
{
    private string WorktreeCreateMarkerPath => WorktreeLeasePath + WorktreeCreateMarker.Suffix;

    private async Task<string> PrepareAsync(CancellationToken ct, bool replaceRetained)
    {
        if (string.IsNullOrWhiteSpace(_gitRemote))
            throw MissingRepositoryUrl();
        ct.ThrowIfCancellationRequested();
        // A live checkout has the same marker as an interrupted one. Exclude a
        // second preparer before it can reap the first one's Git processes.
        // Only the open handle owns the lock, so a crash permits immediate retry.
        Directory.CreateDirectory(Path.GetDirectoryName(WorktreeLeasePath)!);
        using var preparation = new FileStream(WorktreeLeasePath + ".prepare.lock",
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        // Both removals run without the repository gate, because a slow deletion
        // would use up the gate wait of other cards.
        if (IncompleteCreation() is { } earlier)
            await RemoveIncompleteWorktreeAsync(
                $"creation-interrupted run={earlier.RunAttemptId ?? "legacy"} startedAt={earlier.StartedAtUtc:O}", ct);
        try
        {
            return await PrepareWorktreeAsync(ct, replaceRetained);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && IncompleteCreation() is not null)
        {
            try
            {
                await RemoveIncompleteWorktreeAsync(OneLine(RedactGitOutput(ex.Message)), ct);
            }
            catch (Exception removal) when (!ct.IsCancellationRequested)
            {
                // The marker stays, so the next preparation removes the rest. The
                // caller has to see why the creation failed, not this follow-up.
                _log($"worktree-create-incomplete-removal-failed task={_safeTaskKey} path={RepoPath} reason={OneLine(removal.Message)}");
            }
            throw;
        }
    }

    /// <summary>The marker of a creation that did not finish, or null.</summary>
    private WorktreeCreateMarker? IncompleteCreation()
    {
        var marker = WorktreeCreateMarker.Read(WorktreeLeasePath);
        return WorktreeCreateMarker.ProvesIncompleteCreation(marker, File.Exists(WorktreeLeasePath), RepoPath)
            ? marker
            : null;
    }

    private async Task CreateWorktreeAsync(string baseSha, CancellationToken ct)
    {
        // From the marker on, a failure deletes the folder. It must not exist yet.
        if (Directory.Exists(RepoPath))
            throw new InvalidOperationException($"The worktree folder '{RepoPath}' still exists; it was not replaced.");
        File.Delete(WorktreeLeasePath);
        new WorktreeCreateMarker(_taskKey, _projectId, _sourceRunAttemptId, RepoPath, DateTimeOffset.UtcNow)
            .Write(WorktreeLeasePath);
        await Git(["worktree", "add", "-B", _workBranch, RepoPath, baseSha], SharedRepoPath, ct);
        // A failure here fails the preparation: no agent may start beside the marker.
        File.Delete(WorktreeCreateMarkerPath);
    }

    private async Task RemoveIncompleteWorktreeAsync(string reason, CancellationToken ct)
    {
        await IncompleteWorktreeRemoval.RunAsync(SharedRepoPath, RepoPath, GitDeadlines, _log, ct);
        File.Delete(WorktreeCreateMarkerPath);
        _log($"worktree-create-incomplete-removed task={_safeTaskKey} reason={reason}");
    }
}
