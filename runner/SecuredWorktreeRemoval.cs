using System.Text.Json;

namespace AgentRunner;

/// <summary>
/// The cleanup record beside a worktree lease. <see cref="Secured"/> means the
/// result was verified on the remote before the record was written, so the folder
/// holds no other copy of the work and only has to be deleted. A record without
/// it (including every record an older runner wrote) protects the folder.
/// </summary>
internal sealed record WorktreeCleanupMarker(
    string TaskKey,
    string? ProjectId,
    string? RunAttemptId,
    long? FencingToken,
    string WorktreePath,
    string Branch,
    string? FailureCode,
    string? Operation,
    string? Command,
    bool Secured = false,
    string? ResultSha = null,
    string? ResultRef = null,
    WorktreeTeardownResult? Teardown = null)
{
    internal const string Suffix = ".cleanup-pending.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal void Write(string leasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(leasePath)!);
        DurableRunOutbox.WriteAtomic(leasePath + Suffix, JsonSerializer.Serialize(this, Json));
    }

    internal static WorktreeCleanupMarker? Read(string leasePath)
    {
        var path = leasePath + Suffix;
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<WorktreeCleanupMarker>(File.ReadAllText(path), Json); }
        catch (Exception ex) when (ex is JsonException or FileNotFoundException) { return null; }
    }
}

/// <summary>Deletes a worktree whose result is already verified on the remote.</summary>
internal static class SecuredWorktreeRemoval
{
    /// <summary>
    /// Removes the folder, its registration and its local branch within
    /// <see cref="RunnerGitDeadlines.Removal"/>. Also finishes a removal that an
    /// earlier attempt left without <c>.git</c> or without the folder. Throws
    /// when the folder cannot be removed.
    /// </summary>
    internal static async Task RunAsync(string repository, string worktree, string branch,
        RunnerGitDeadlines deadlines, Action<string> log, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(deadlines.Removal);
        // The whole removal has one budget. The shorter limit of a single local
        // Git command would end the deletion of a large folder early.
        var limits = deadlines with { Local = deadlines.Removal };
        Task<ProcessResult> Git(params string[] args) => limits.RunAsync(args, repository, budget.Token);
        try
        {
            var gitDirectory = GitWorkspace.SharedGitDirectory(repository);
            var hasRepository = Directory.Exists(gitDirectory);
            // A removal that ran out of time may still be stopping.
            await GitWorkspace.WaitForGitTerminationAsync(gitDirectory, budget.Token);
            if (Directory.Exists(worktree))
            {
                await WorktreeProcessReaper.ReapAsync(worktree, log, budget.Token);
                if (hasRepository && File.Exists(Path.Combine(worktree, ".git")))
                {
                    var removed = await Git("worktree", "remove", "--force", worktree);
                    if (!removed.Success)
                        throw new InvalidOperationException(
                            $"git worktree remove --force {worktree} failed ({removed.ExitCode}): {removed.StdErr.Trim()}");
                }
                // Not cancelled half way: a deletion left running in the
                // background could reach files of the card's next worktree.
                else if (!await Task.Run(() => ResilientDirectory.TryDelete(worktree), CancellationToken.None))
                    throw new IOException($"Could not delete the secured worktree '{worktree}'.");
            }
            if (!hasRepository) return;
            await Git("worktree", "prune");
            await Git("branch", "-D", branch);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new RunnerGitTimeoutException(
                RunnerGitOperation.Cleanup, "worktree removal", deadlines.Removal, ex);
        }
    }

    /// <summary>
    /// Deletes the lease and its markers. The cleanup marker goes last, so an
    /// interrupted deletion is still found by the next sweep.
    /// </summary>
    internal static void DeleteRecords(string leasePath)
    {
        foreach (var suffix in new[] { WorktreeCreateMarker.Suffix, "", ".push-protection.json", ".retained.json", WorktreeCleanupMarker.Suffix })
            if (File.Exists(leasePath + suffix)) File.Delete(leasePath + suffix);
    }
}
