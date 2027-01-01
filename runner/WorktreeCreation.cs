using System.Text.Json;

namespace AgentRunner;

/// <summary>
/// The record beside a worktree lease while <c>git worktree add</c> runs. It is
/// written before the command and deleted after its success, before the lease is
/// written and an agent can start. A folder it names without a lease therefore
/// holds only a partial checkout, never work.
/// </summary>
internal sealed record WorktreeCreateMarker(
    string TaskKey,
    string? ProjectId,
    string? RunAttemptId,
    string WorktreePath,
    DateTimeOffset StartedAtUtc)
{
    internal const string Suffix = ".creating.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Whether the folder holds only a partial checkout and may be deleted. A lease
    /// is written only after a finished creation, so a marker beside a lease is out
    /// of date. A missing or unreadable marker, or one for another folder, never
    /// releases a folder for deletion.
    /// </summary>
    internal static bool ProvesIncompleteCreation(WorktreeCreateMarker? marker, bool leaseExists, string worktreePath)
        => !leaseExists && marker is not null && marker.WorktreePath == worktreePath;

    internal void Write(string leasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(leasePath)!);
        DurableRunOutbox.WriteAtomic(leasePath + Suffix, JsonSerializer.Serialize(this, Json));
    }

    internal static WorktreeCreateMarker? Read(string leasePath)
    {
        var path = leasePath + Suffix;
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<WorktreeCreateMarker>(File.ReadAllText(path), Json); }
        catch (Exception ex) when (ex is JsonException or FileNotFoundException) { return null; }
    }
}

/// <summary>Deletes what an unfinished <c>git worktree add</c> left behind.</summary>
internal static class IncompleteWorktreeRemoval
{
    /// <summary>
    /// Waits for the creating Git processes to end, then deletes the folder and its
    /// registration within <see cref="RunnerGitDeadlines.Removal"/>. Works on the
    /// files directly: Git keeps an unfinished worktree locked, so neither
    /// <c>worktree remove --force</c> nor <c>worktree prune</c> releases it.
    /// </summary>
    internal static async Task RunAsync(string repository, string worktree,
        RunnerGitDeadlines deadlines, Action<string> log, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(deadlines.Removal);
        try
        {
            var gitDirectory = GitWorkspace.SharedGitDirectory(repository);
            await GitWorkspace.WaitForGitTerminationAsync(gitDirectory, budget.Token);
            await WorktreeProcessReaper.StopCreationAsync(worktree, log, budget.Token);
            if (Directory.Exists(worktree))
                await WorktreeProcessReaper.ReapAsync(worktree, log, budget.Token);
            // The deletion observes the budget itself. It is awaited to its end,
            // so it can never reach files of the card's next worktree.
            await Task.Run(() =>
            {
                ResilientDirectory.Delete(worktree, budget.Token);
                foreach (var registration in Registrations(gitDirectory, worktree))
                {
                    try { ResilientDirectory.Delete(registration, budget.Token); }
                    catch (IOException) when (!Directory.Exists(registration))
                    {
                        // A concurrent prune of the shared repository deleted it first.
                    }
                }
            }, CancellationToken.None);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new RunnerGitTimeoutException(
                RunnerGitOperation.Cleanup, "incomplete worktree removal", deadlines.Removal, ex);
        }
    }

    /// <summary>
    /// Git can add a number to the registration name, so the recorded path decides.
    /// The name decides only when Git was stopped before it recorded the path.
    /// </summary>
    private static List<string> Registrations(string gitDirectory, string worktree)
    {
        var root = Path.Combine(gitDirectory, "worktrees");
        if (!Directory.Exists(root)) return [];
        var target = GitWorkspace.ResolveDirectory(new DirectoryInfo(worktree));
        return Directory.GetDirectories(root).Where(registration =>
        {
            var pointer = Path.Combine(registration, "gitdir");
            string recorded;
            try { recorded = File.ReadAllText(pointer).Trim(); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { recorded = ""; }
            return recorded.Length == 0
                ? Path.GetFileName(registration) == Path.GetFileName(worktree)
                : GitWorkspace.ResolveDirectory(
                    new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(recorded, registration))!)) == target;
        }).ToList();
    }
}
