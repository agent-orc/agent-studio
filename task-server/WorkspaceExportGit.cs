using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentStudio.TaskServer;

public sealed record WorkspaceExportGitResult(int Code, string Output, string Error, bool TimedOut = false);

public sealed record WorkspaceExportCommit(bool Committed, string? Sha, string? Error);

public sealed record WorkspaceExportPush(bool Attempted, bool Succeeded, int? AheadCommits, string? Error,
    int? CommitsToPublish = null, bool Updated = false, GitHubOperationTarget? Fetch = null,
    IReadOnlyList<GitHubOperationTarget>? Targets = null, bool TimedOut = false);

/// <summary>
/// Git steps of the workspace export: stage only export-owned paths
/// (<c>projects/*/tasks/**</c> and the manifest), commit
/// when they changed, and push the branch with a bounded timeout. A failed or
/// slow push leaves commits ahead of the remote; the next export's push
/// publishes the whole backlog. Nothing here runs on a request path.
/// </summary>
public sealed class WorkspaceExportGit(
    string gitCommand,
    Func<string, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<WorkspaceExportGitResult>>? run = null,
    GitHubRepositoryGit? remoteGit = null,
    string? repositoryUrl = null)
{
    private const string CommitterName = "agent-studio-export";
    private const string CommitterEmail = "agent-studio-export@local";
    private static readonly TimeSpan LocalTimeout = TimeSpan.FromMinutes(2);

    private readonly Func<string, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<WorkspaceExportGitResult>> _run =
        run ?? ((root, args, timeout, ct) => GitHubRepositoryGit.RunLocalAsync(gitCommand, root, args, timeout, ct));
    private readonly GitHubRepositoryName? _repository = GitHubRepositoryName.TryParse(repositoryUrl);

    public static bool IsRepository(string root) => Directory.Exists(Path.Combine(root, ".git")) || File.Exists(Path.Combine(root, ".git"));

    public async Task<WorkspaceExportCommit> CommitAsync(string root, WorkspaceExportResult export, CancellationToken ct)
    {
        // Only export-owned paths, forced: an ignore rule in the clone must not drop exported task folders.
        string[] paths = ["--", $":(glob){WorkspaceExportLayout.ProjectsDirName}/*/{WorkspaceExportLayout.TasksDirName}/**",
            WorkspaceExportLayout.ManifestFileName];
        var add = await _run(root, ["add", "-A", "-f", .. paths], LocalTimeout, ct);
        if (add.Code != 0) return new WorkspaceExportCommit(false, null, "git add: " + add.Error);
        var diff = await _run(root, ["diff", "--cached", "--quiet", .. paths], LocalTimeout, ct);
        if (diff.Code == 0) return new WorkspaceExportCommit(false, null, null);
        if (diff.Code != 1) return new WorkspaceExportCommit(false, null, "git diff: " + diff.Error);
        var message = $"chore(export): workspace export of {export.Tasks} tasks in {export.Projects} projects\n\n"
                      + $"Files written {export.FilesWritten}, removed {export.FilesRemoved}.\n";
        var commit = await _run(root,
            ["-c", $"user.name={CommitterName}", "-c", $"user.email={CommitterEmail}", "commit", "-q", "-m", message, .. paths],
            LocalTimeout, ct);
        if (commit.Code != 0) return new WorkspaceExportCommit(false, null, "git commit: " + commit.Error);
        var sha = await _run(root, ["rev-parse", "HEAD"], LocalTimeout, ct);
        return new WorkspaceExportCommit(true, sha.Code == 0 ? sha.Output.Trim() : null, null);
    }

    public static string Branch(TaskServerOptions options)
        => string.IsNullOrWhiteSpace(options.WorkspaceExportBranch) ? "main" : options.WorkspaceExportBranch.Trim();

    /// <summary>Counts commits ahead of <c>origin/&lt;branch&gt;</c>, then pushes HEAD to it.</summary>
    /// <remarks>
    /// <paramref name="beforePush"/> receives the configured push destination, the fetch source and the
    /// backlog before <c>git push</c> runs, so a caller can persist evidence the remote may acknowledge.
    /// </remarks>
    public async Task<WorkspaceExportPush> PushAsync(string root, string branch, TimeSpan timeout, CancellationToken ct,
        Func<GitHubOperationTarget?, GitHubOperationTarget?, int, Task>? beforePush = null)
    {
        var destination = $"refs/heads/{branch}";
        var tracking = $"refs/remotes/origin/{branch}";
        var head = await _run(root, ["rev-parse", "--verify", "HEAD"], LocalTimeout, ct);
        var tracked = await _run(root, ["rev-parse", "--verify", "--quiet", tracking], LocalTimeout, ct);
        if (head.Code != 0 || tracked.Code is not (0 or 1))
            return new(true, false, null, "Git could not read the workspace refs.");

        var headSha = head.Output.Trim();
        var trackedSha = tracked.Code == 0 ? tracked.Output.Trim() : null;
        var count = await _run(root, ["rev-list", "--count", trackedSha is null ? headSha : $"{trackedSha}..{headSha}"], LocalTimeout, ct);
        if (count.Code != 0 || !int.TryParse(count.Output.Trim(), out var ahead))
            return new(true, false, null, "Git could not count the workspace export backlog.");
        if (ahead == 0) return new(false, true, 0, null);

        var (fetch, error) = await CheckOriginAsync(root, write: true, ct);
        if (error is not null) return new(true, false, ahead, error);

        var target = new GitHubOperationTarget("https", _repository!.Canonical);
        var push = await remoteGit!.RunAsync(_repository, RepositoryAccess.Write, root, timeout, ct,
            url => ["push", "--porcelain", "--no-verify", "--no-follow-tags", "--recurse-submodules=no",
                "--", url, $"{headSha}:{destination}"],
            beforePush is null ? null : () => beforePush(target, fetch, ahead));
        if (push.Code == 0)
        {
            var updated = GitHubPushPorcelain.TryFindUpdate(push.Output, destination, [' ', '*'], out _);
            // Git may already have updated the tracking ref when origin uses this same HTTPS URL.
            var trackingUpdate = await _run(root,
                ["update-ref", tracking, headSha, trackedSha ?? new string('0', headSha.Length)], LocalTimeout, ct);
            if (trackingUpdate.Code != 0)
            {
                var current = await _run(root, ["rev-parse", "--verify", "--quiet", tracking], LocalTimeout, ct);
                if (current.Code != 0 || current.Output.Trim() != headSha)
                    return new(true, true, ahead, "Git pushed the export but could not update the tracking ref.",
                        ahead, updated, fetch, updated ? [target] : []);
            }

            return new(true, true, 0, null, ahead, updated, fetch, updated ? [target] : []);
        }
        var failure = push.TimedOut ? $"git push timed out after {timeout.TotalSeconds:0} s" : $"git push: {push.Error}";
        return new(true, false, ahead, failure, TimedOut: push.TimedOut);
    }

    /// <summary>Initializes a workspace checkout or updates its remote-tracking refs without changing local branches.</summary>
    public async Task<WorkspaceExportGitResult> SynchronizeAsync(
        string operation, string root, string branch, TimeSpan timeout, CancellationToken ct)
    {
        if (remoteGit is null || _repository is null)
            return new(-1, "", "Set TaskServer:WorkspaceRepositoryUrl to the authorized GitHub repository.");

        if (operation == "clone")
            return await remoteGit.RunAsync(_repository, RepositoryAccess.Read, null, timeout, ct,
                url => ["clone", "--template=", "--branch", branch, "--", url, root]);

        if (operation != "fetch" || !IsRepository(root))
            return new(-1, "", "Workspace fetch requires an existing workspace checkout.");
        var (_, error) = await CheckOriginAsync(root, write: false, ct);
        if (error is not null) return new(-1, "", error);
        return await remoteGit.RunAsync(_repository, RepositoryAccess.Read, root, timeout, ct,
            url => ["fetch", "--no-recurse-submodules", "--", url, "+refs/heads/*:refs/remotes/origin/*"]);
    }

    private async Task<(GitHubOperationTarget? Fetch, string? Error)> CheckOriginAsync(
        string root, bool write, CancellationToken ct)
    {
        if (_repository is null || remoteGit is null)
            return (null, "Set TaskServer:WorkspaceRepositoryUrl to the authorized GitHub repository.");

        var fetch = await _run(root, ["remote", "get-url", "--all", "origin"], LocalTimeout, ct);
        if (!Matches(fetch))
            return (null, "The workspace origin must match TaskServer:WorkspaceRepositoryUrl.");
        if (write)
        {
            var push = await _run(root, ["remote", "get-url", "--push", "--all", "origin"], LocalTimeout, ct);
            if (!Matches(push))
                return (null, "The workspace push destination must match TaskServer:WorkspaceRepositoryUrl.");
        }
        return (new("https", _repository.Canonical), null);
    }

    private bool Matches(WorkspaceExportGitResult remote)
        => remote.Code == 0 && GitHubRepositoryName.TryParse(remote.Output)?.Canonical == _repository!.Canonical;
}
