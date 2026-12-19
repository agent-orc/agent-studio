using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentRunner;

public sealed partial class GitWorkspace
{
    // Local origins are also used as mirrors of managed GitHub repositories.
    private bool RequiresWorkflowGuard => GitHubRepositoryName.TryParse(_gitRemote) is not null
        || (_gitRemote is not null && Path.IsPathFullyQualified(_gitRemote));
    internal bool WorkflowDeliveryBlocked { get; set; }
    private const string WorkflowPath = ".github/workflows/";

    internal async Task<IReadOnlyList<string>> ReadWorkflowDeliveryPathsAsync(CancellationToken ct)
    {
        if (!RequiresWorkflowGuard) return [];
        var baseSha = await WorkflowBaseAsync(ct);
        var committed = await Git(["diff", "--name-only", "--no-renames", "-z", baseSha + "...HEAD", "--", WorkflowPath], RepoPath, ct);
        var working = await Git(["diff", "--name-only", "--no-renames", "-z", baseSha, "--", WorkflowPath], RepoPath, ct);
        var staged = await Git(["diff", "--cached", "--name-only", "--no-renames", "-z", baseSha, "--", WorkflowPath], RepoPath, ct);
        var untracked = await Git(["ls-files", "--others", "--exclude-standard", "-z", "--", WorkflowPath], RepoPath, ct);
        return new[] { committed, working, staged, untracked }
            .SelectMany(result => WorkflowPaths(result.StdOut))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static string[] WorkflowPaths(string output)
        => CompleteWorkflowOutput(output).TrimEnd('\r', '\n').Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static string CompleteWorkflowOutput(string output)
    {
        if (output.StartsWith("[runner] ", StringComparison.Ordinal)
            && output.Contains("earlier output line(s) elided to bound runner memory", StringComparison.Ordinal))
            throw new InvalidDataException("Workflow proposal exceeds the Git output capture budget; the worktree must be retained.");
        return output;
    }

    private async Task<string> WorkflowBaseAsync(CancellationToken ct)
        => BaseSha ?? ReadWorktreeLeaseSubject() ?? (await Git(["merge-base", "HEAD", $"refs/remotes/origin/{ToBranchName(IntegrationBranchRef)}"], RepoPath, ct)).StdOut.Trim();

    internal async Task PreserveWorkflowOwnerStepAsync(CancellationToken ct)
    {
        if (!RequiresWorkflowGuard) return;
        var paths = await ReadWorkflowDeliveryPathsAsync(ct);
        var baseSha = await WorkflowBaseAsync(ct);
        // Even a reverted workflow commit can require workflow permission when
        // its history is first published. Collapse only this attempt's history.
        var history = await Git(["log", "--full-history", "--format=%H", baseSha + "..HEAD", "--", WorkflowPath], RepoPath, ct);
        if (paths.Count == 0 && string.IsNullOrWhiteSpace(history.StdOut)) return;

        if (paths.Count > 0)
        {
            var dirty = await Git(["diff", "--name-only", "--no-renames", "-z", "HEAD", "--", WorkflowPath], RepoPath, ct);
            var untracked = await Git(["ls-files", "--others", "--exclude-standard", "-z", "--", WorkflowPath], RepoPath, ct);
            var toStage = WorkflowPaths(dirty.StdOut).Concat(WorkflowPaths(untracked.StdOut))
                .Distinct(StringComparer.Ordinal).ToArray();
            // Capture the staged and final worktree proposals before mutating
            // the real index. A failure writing the Owner artifact then leaves
            // both versions recoverable for teardown retry.
            var stagedDiff = CompleteWorkflowOutput((await Git(
                ["diff", "--cached", "--binary", "--no-renames", baseSha, "--", WorkflowPath], RepoPath, ct)).StdOut);
            var worktreeDiff = await CaptureWorkflowWorktreeDiffAsync(baseSha, toStage, ct);
            var committedDiff = CompleteWorkflowOutput((await Git(
                ["diff", "--binary", "--no-renames", baseSha, "HEAD", "--", WorkflowPath], RepoPath, ct)).StdOut);
            await WriteWorkflowOwnerProposalAsync(paths, stagedDiff, worktreeDiff, committedDiff, ct);
            if (toStage.Length > 0) await Git(["add", "--all", "--", .. toStage], RepoPath, ct);
            var staged = await Git(["diff", "--cached", "--name-only", "--no-renames", "-z", baseSha, "--", WorkflowPath], RepoPath, ct);
            var toRestore = WorkflowPaths(staged.StdOut);
            if (toRestore.Length > 0)
                await Git(["restore", "--source=" + baseSha, "--staged", "--worktree", "--", .. toRestore], RepoPath, ct);
        }

        if (!string.IsNullOrWhiteSpace(history.StdOut))
            await Git(["reset", "--soft", baseSha], RepoPath, ct);
    }

    private async Task<string> CaptureWorkflowWorktreeDiffAsync(
        string baseSha, IReadOnlyList<string> toStage, CancellationToken ct)
    {
        var scratch = Directory.CreateTempSubdirectory("workflow-proposal-");
        try
        {
            var environment = new Dictionary<string, string?> { ["GIT_INDEX_FILE"] = Path.Combine(scratch.FullName, "index") };
            async Task<string> IndexAsync(string[] args)
            {
                var result = await GitDeadlines.RunAsync(args, RepoPath, ct, environment: environment, repository: SharedRepoPath);
                if (!result.Success)
                    throw new InvalidOperationException($"Could not capture workflow proposal: {result.StdErr.Trim()}");
                return CompleteWorkflowOutput(result.StdOut);
            }
            await IndexAsync(["read-tree", "HEAD"]);
            if (toStage.Count > 0)
                await IndexAsync(["add", "--all", "--", .. toStage]);
            return await IndexAsync(["diff", "--cached", "--binary", "--no-renames", baseSha, "--", WorkflowPath]);
        }
        finally { scratch.Delete(recursive: true); }
    }

    private async Task WriteWorkflowOwnerProposalAsync(
        IReadOnlyList<string> paths, string stagedDiff, string worktreeDiff, string committedDiff, CancellationToken ct)
    {
        var results = Path.Combine(_options.WorkDir, "tasks", _safeTaskKey, "results");
        Directory.CreateDirectory(results);
        var report = Path.Combine(results, "workflow-owner-step.md");
        var proposal = File.Exists(report) ? await File.ReadAllTextAsync(report, ct)
            : "## Owner step\n\nApply the proposed workflow change manually because the Studio GitHub App lacks workflows permission.\n\n";
        // Keep distinct earlier proposals on restart, including staged edits
        // which differ from the final worktree and unpushed commit history.
        foreach (var (label, diff) in new[]
        {
            ("Final worktree proposal", worktreeDiff),
            ("Staged proposal", stagedDiff),
            ("Committed proposal", committedDiff),
        })
        {
            if (string.IsNullOrWhiteSpace(diff) || proposal.Contains("\n````diff\n" + diff + "\n````", StringComparison.Ordinal)) continue;
            proposal += $"### {label}\n\n" + string.Join(", ", paths) + "\n\n````diff\n" + diff + "\n````\n\n";
        }
        var temporary = report + ".tmp";
        await File.WriteAllTextAsync(temporary, proposal, ct);
        File.Move(temporary, report, overwrite: true);
        _log($"workflow-owner-step-preserved task={_safeTaskKey} files={string.Join(", ", paths)}");
    }

    internal async Task CaptureAgentOwnerStepAsync(CancellationToken ct)
    {
        var results = Path.Combine(_options.WorkDir, "tasks", _safeTaskKey, "results");
        var status = Path.Combine(results, "status.md");
        if (!File.Exists(status)) return;
        var markdown = await File.ReadAllTextAsync(status, ct);
        if (markdown.Contains("## Owner step", StringComparison.OrdinalIgnoreCase))
            await File.WriteAllTextAsync(Path.Combine(results, "owner-step.md"), markdown, ct);
    }
}
