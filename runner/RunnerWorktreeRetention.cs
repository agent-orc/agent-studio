using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Conservative cleanup of clean, unreferenced terminal-card worktrees.</summary>
internal sealed class RunnerWorktreeRetention(RunnerOptions options, TaskServerClient client,
    Func<IReadOnlyCollection<string>> activeCards, SemaphoreSlim admissionGate, Action<string> log)
{
    internal RunnerGitDeadlines GitDeadlines { get; init; } = RunnerGitDeadlines.FromEnvironment();

    public static bool Eligible(string path, SalvageCardFacts? card, DateTime nowUtc,
        IReadOnlyCollection<string> active, int retentionDays)
        => card is { Lifecycle: SalvageCardLifecycle.Terminal, TerminalSince: { } terminal }
            && terminal <= nowUtc.AddDays(-Math.Max(1, retentionDays))
            && Directory.Exists(path)
            && !active.Contains(card.CardKey, StringComparer.OrdinalIgnoreCase)
            && !File.Exists(path + ".retained.json")
            && !File.Exists(path + ".push-protection.json");

    public async Task SweepOnceAsync(CancellationToken ct)
    {
        if (!Directory.Exists(options.WorkDir)) return;
        var roots = Directory.EnumerateDirectories(options.WorkDir)
            .Append(options.WorkDir)
            .Select(parent => (Project: parent == options.WorkDir ? (string?)null : Path.GetFileName(parent),
                Root: Path.Combine(parent, "worktrees")))
            .Where(item => Directory.Exists(item.Root)).ToArray();
        foreach (var root in roots)
            await FinishSecuredRemovalsAsync(root.Root, ct);
        var entries = roots.SelectMany(root => Directory.EnumerateDirectories(root.Root)
                .Where(path => !Path.GetFileName(path).StartsWith(".", StringComparison.Ordinal)
                    && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                .Select(path => (root.Project, root.Root, Path: path,
                    Card: Path.GetFileName(path))))
            .ToArray();
        var directory = new TaskServerSalvageCardDirectory(client);
        var facts = await directory.ResolveAsync(entries.Select(entry =>
            new SalvageCardReference(entry.Project, entry.Card)).ToArray(), ct);
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            await admissionGate.WaitAsync(ct);
            try
            {
                var card = facts.GetValueOrDefault(SalvageRetentionPolicy.NormalizeCardKey(entry.Card));
                if (!Eligible(entry.Path, card, DateTime.UtcNow, activeCards(), options.SalvageRetentionDays))
                    continue;
                var lease = Path.Combine(entry.Root, ".leases", entry.Card + ".json");
                if (File.Exists(lease) || File.Exists(lease + ".retained.json")
                    || File.Exists(lease + ".push-protection.json")) continue;
                var status = await ProcessRunner.RunAsync("git", ["status", "--porcelain"], entry.Path, ct: ct);
                if (!status.Success || !string.IsNullOrWhiteSpace(status.StdOut)) continue;
                var remoteCopies = await ProcessRunner.RunAsync("git",
                    ["branch", "-r", "--contains", "HEAD"], entry.Path, ct: ct);
                if (!remoteCopies.Success || string.IsNullOrWhiteSpace(remoteCopies.StdOut)) continue;
                var repo = Path.Combine(Path.GetDirectoryName(entry.Root)!, "repo");
                if (!Directory.Exists(repo)) continue;
                var removed = await ProcessRunner.RunAsync("git",
                    ["worktree", "remove", "--force", entry.Path], repo, ct: ct);
                if (removed.Success)
                    log($"runner-worktree-retention deleted path={entry.Path} card={entry.Card}");
                else
                    log($"runner-worktree-retention kept path={entry.Path} error={removed.StdErr.Trim()}");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                log($"runner-worktree-retention kept path={entry.Path} error={error.Message}");
            }
            finally { admissionGate.Release(); }
        }
        var resultsRoot = Path.Combine(options.WorkDir, "tasks");
        if (!Directory.Exists(resultsRoot)) return;
        var archives = Directory.EnumerateDirectories(resultsRoot)
            .Select(task => (Card: Path.GetFileName(task), Path: Path.Combine(task, "results")))
            .Where(item => Directory.Exists(item.Path)).ToArray();
        var archiveFacts = await directory.ResolveAsync(archives.Select(item =>
            new SalvageCardReference(null, item.Card)).ToArray(), ct);
        foreach (var archive in archives)
        {
            await admissionGate.WaitAsync(ct);
            try
            {
                var card = archiveFacts.GetValueOrDefault(SalvageRetentionPolicy.NormalizeCardKey(archive.Card));
                if (!Eligible(archive.Path, card, DateTime.UtcNow, activeCards(), options.SalvageRetentionDays))
                    continue;
                if (ResilientDirectory.TryDelete(archive.Path))
                    log($"runner-result-retention deleted card={archive.Card} path={archive.Path}");
            }
            finally { admissionGate.Release(); }
        }
    }

    /// <summary>
    /// Deletes the folders whose removal a run left open after its result was
    /// verified on the remote. The card's lane and age do not matter, because
    /// the folder holds no other copy of the work.
    /// </summary>
    private async Task FinishSecuredRemovalsAsync(string root, CancellationToken ct)
    {
        var leases = Path.Combine(root, ".leases");
        if (!Directory.Exists(leases)) return;
        var repository = Path.Combine(Path.GetDirectoryName(root)!, "repo");
        foreach (var markerPath in Directory.GetFiles(leases, "*.json" + WorktreeCleanupMarker.Suffix))
        {
            ct.ThrowIfCancellationRequested();
            var leasePath = markerPath[..^WorktreeCleanupMarker.Suffix.Length];
            var card = Path.GetFileNameWithoutExtension(leasePath);
            var path = Path.Combine(root, card);
            await admissionGate.WaitAsync(ct);
            try
            {
                if (WorktreeCleanupMarker.Read(leasePath) is not { Secured: true } marker) continue;
                if (activeCards().Any(active => string.Equals(active, marker.TaskKey, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(active, card, StringComparison.OrdinalIgnoreCase))) continue;
                if (Path.GetFullPath(marker.WorktreePath) != Path.GetFullPath(path))
                {
                    log($"runner-worktree-retention kept path={path} card={card} reason=marker-names-another-path");
                    continue;
                }
                if (Directory.Exists(path) && !await IsOnRemoteBranchAsync(repository, marker.ResultSha, ct))
                {
                    log($"runner-worktree-retention kept path={path} card={card} reason=result-not-on-a-remote-branch sha={marker.ResultSha}");
                    continue;
                }
                await SecuredWorktreeRemoval.RunAsync(repository, path, marker.Branch, GitDeadlines, log, ct);
                SecuredWorktreeRemoval.DeleteRecords(leasePath);
                log($"runner-worktree-retention deleted path={path} card={card} reason=secured-removal resultSha={marker.ResultSha}");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                log($"runner-worktree-retention kept path={path} error={error.Message}");
            }
            finally { admissionGate.Release(); }
        }
    }

    private async Task<bool> IsOnRemoteBranchAsync(string repository, string? sha, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sha) || !Directory.Exists(repository)) return false;
        var branches = await GitDeadlines.RunAsync(["branch", "-r", "--contains", sha], repository, ct);
        return branches.Success && !string.IsNullOrWhiteSpace(branches.StdOut);
    }
}
