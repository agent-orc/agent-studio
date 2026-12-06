using AgentStudio.TaskServer.Contracts.GitHubApp;
using Microsoft.Extensions.Options;

namespace AgentStudio.TaskServer;

public sealed record WorkspaceExportStatusDto(
    bool Enabled,
    string? Root,
    string Branch,
    bool Push,
    DateTime? LastExportAt,
    WorkspaceExportResult? LastExport,
    string? LastCommitSha,
    DateTime? LastPushAt,
    bool? LastPushSucceeded,
    int? AheadCommits,
    string? LastError,
    DateTime? LastRemoteUpdateAt = null,
    int? LastPublishedBacklog = null);

/// <summary>Last outcome of the export job, for operators; never read on a board path.</summary>
public sealed class WorkspaceExportStatus
{
    private readonly object _gate = new();
    private WorkspaceExportStatusDto _current = new(false, null, "main", false, null, null, null, null, null, null, null);

    public WorkspaceExportStatusDto Current
    {
        get { lock (_gate) return _current; }
    }

    public void Update(Func<WorkspaceExportStatusDto, WorkspaceExportStatusDto> change)
    {
        lock (_gate) _current = change(_current);
    }
}

/// <summary>
/// Drives the periodic workspace export (migration M6, decision D9 A): every
/// <see cref="TaskServerOptions.WorkspaceExportIntervalMinutes"/> it writes the
/// task folders, commits the change, and, when enabled, pushes. Off unless
/// <see cref="TaskServerOptions.WorkspaceExportRoot"/> names a directory. A
/// failed or hanging push only grows the export's own backlog: the board and
/// every other read answer from SQLite and never wait for this job.
/// </summary>
public sealed class WorkspaceExportHostedService(
    WorkspaceExportService export,
    WorkspaceExportStatus status,
    IOptions<TaskServerOptions> options,
    TimeProvider clock,
    ILogger<WorkspaceExportHostedService> logger,
    WorkspaceExportGit? git = null,
    TaskServerStore? evidence = null) : BackgroundService
{
    private readonly WorkspaceExportGit _git = git ?? new WorkspaceExportGit(options.Value.GitCommand);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var configured = options.Value;
        var enabled = !string.IsNullOrWhiteSpace(configured.WorkspaceExportRoot);
        if (!enabled)
            logger.LogInformation("Workspace export is off: TaskServer:WorkspaceExportRoot is not set.");
        var interval = TimeSpan.FromMinutes(Math.Clamp(configured.WorkspaceExportIntervalMinutes, 1, 24 * 60));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (enabled)
                    await RunOnceAsync(stoppingToken);
                else
                {
                    if (evidence is not null) await evidence.ReplayWorkspacePushAsync(stoppingToken);
                    return;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Workspace export cycle failed");
                status.Update(current => current with { LastError = exception.Message });
            }
            try
            {
                await Task.Delay(interval, clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One export, commit and push; returns the status it recorded.</summary>
    public async Task<WorkspaceExportStatusDto> RunOnceAsync(CancellationToken ct)
    {
        var configured = options.Value;
        var root = Path.GetFullPath(configured.WorkspaceExportRoot!);
        var branch = string.IsNullOrWhiteSpace(configured.WorkspaceExportBranch) ? "main" : configured.WorkspaceExportBranch.Trim();
        if (evidence is not null) await evidence.ReplayWorkspacePushAsync(ct);
        var result = await export.ExportAsync(root, ct);
        var exportedAt = clock.GetUtcNow().UtcDateTime;
        WorkspaceExportCommit? commit = null;
        WorkspaceExportPush? push = null;
        DateTime? updatedAt = null;
        if (WorkspaceExportGit.IsRepository(root))
            commit = await _git.CommitAsync(root, result, ct);
        if (configured.WorkspaceExportPush && commit is { Error: null })
        {
            using var journal = evidence?.ReserveWorkspacePushJournal();
            // The intent is durable before Git can advance the remote: a crash between the remote's
            // acknowledgement and the journal still leaves a (conservative) write observation to replay.
            push = await _git.PushAsync(root, branch,
                TimeSpan.FromSeconds(Math.Clamp(configured.WorkspaceExportPushTimeoutSeconds, 10, 3600)), ct,
                evidence is null ? null : (target, fetch, ahead) => target is null ? Task.CompletedTask
                    : evidence.WriteWorkspacePushIntentAsync(
                        [new GitHubWriteObservation("workspace-export", target, clock.GetUtcNow(), fetch, ahead)]));
            if (push is { Updated: true, CommitsToPublish: > 0 })
            {
                updatedAt = clock.GetUtcNow().UtcDateTime;
                if (journal is not null && push.Targets is { Count: > 0 } destinations)
                    await evidence!.StageWorkspacePushAsync(journal, destinations.Select(target =>
                        new GitHubWriteObservation("workspace-export", target, updatedAt.Value, push.Fetch, push.CommitsToPublish)).ToArray());
            }
            // The exact evidence is staged or Git reported no update. A killed (timed out) push may
            // still have been acknowledged, so its intent stays for replay.
            if (push is not { TimedOut: true }) evidence?.ClearWorkspacePushIntent();
        }
        logger.LogInformation(
            "workspace-export root={Root} tasks={Tasks} written={Written} removed={Removed} commit={Commit} push={Push} ahead={Ahead}",
            root, result.Tasks, result.FilesWritten, result.FilesRemoved, commit?.Sha ?? "none",
            push is null ? "off" : push.Succeeded ? "ok" : "failed", push?.AheadCommits);
        if (push is { Succeeded: false })
            logger.LogWarning("workspace-export-push-failed root={Root} branch={Branch} ahead={Ahead} error={Error}",
                root, branch, push.AheadCommits, push.Error);
        var error = commit?.Error ?? push?.Error;
        status.Update(current => new WorkspaceExportStatusDto(
            true, root, branch, configured.WorkspaceExportPush, exportedAt, result,
            commit?.Sha ?? current.LastCommitSha,
            push is { Attempted: true } ? exportedAt : current.LastPushAt,
            push is { Attempted: true } ? push.Succeeded : current.LastPushSucceeded,
            push?.AheadCommits ?? current.AheadCommits,
            error,
            updatedAt ?? current.LastRemoteUpdateAt,
            updatedAt is not null ? push?.CommitsToPublish : current.LastPublishedBacklog));
        if (push is not null && evidence is not null) await evidence.ReplayWorkspacePushAsync(ct);
        return status.Current;
    }
}
