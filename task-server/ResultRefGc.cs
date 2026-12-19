using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Contracts.GitHubApp;
using Microsoft.Extensions.Options;

namespace AgentStudio.TaskServer;

public enum ResultRefGcAction
{
    Deleted,
    Spared,
    Failed,
}

public sealed record ResultRefGcDecision(
    string RunId,
    string TaskKey,
    string RepositoryId,
    string ImmutableRemoteRef,
    ResultRefGcAction Action,
    string Reason);

public sealed record ResultRefGcSweepResult(
    DateTime SweptAt,
    IReadOnlyList<ResultRefGcDecision> Decisions)
{
    public int Deleted => Decisions.Count(item => item.Action == ResultRefGcAction.Deleted);
    public int Spared => Decisions.Count(item => item.Action == ResultRefGcAction.Spared);
    public int Failed => Decisions.Count(item => item.Action == ResultRefGcAction.Failed);
}

public sealed record ResultRefDeleteResult(bool Success, string? Error = null,
    IReadOnlyList<GitHubOperationTarget>? UpdatedTargets = null);

public interface IResultRefDeleter
{
    Task<ResultRefDeleteResult> DeleteAsync(
        string projectId,
        string repositoryId,
        string repositoryUrl,
        string immutableRemoteRef,
        CancellationToken ct);
}

/// <summary>Deletes an immutable result ref using the project's current repository authorization.</summary>
public sealed class GitResultRefDeleter(
    TaskServerStore store, IOptions<TaskServerOptions> options, GitHubRepositoryGit git) : IResultRefDeleter
{
    public async Task<ResultRefDeleteResult> DeleteAsync(
        string projectId, string repositoryId, string repositoryUrl, string immutableRemoteRef, CancellationToken ct)
    {
        var registered = await store.GetProjectRepositoryAsync(projectId, ct);
        if (registered is null || registered.RepositoryId != repositoryId
            || GitHubRepositoryName.TryParse(registered.RepositoryUrl) is not { } repository
            || GitHubRepositoryName.TryParse(repositoryUrl)?.Canonical != repository.Canonical)
            return new(false, "result-repository-not-authorized");

        var timeout = TimeSpan.FromSeconds(Math.Clamp(options.Value.ResultRefGcDeleteTimeoutSeconds, 5, 300));
        var deletion = await git.RunAsync(repository, RepositoryAccess.Write, null, timeout, ct,
            url => ["push", "--porcelain", "--", url, $":{immutableRemoteRef}"]);
        if (deletion.Code == 0)
        {
            var updated = GitHubPushPorcelain.TryFindUpdate(deletion.Output, immutableRemoteRef, ['-'], out _);
            return new(true, UpdatedTargets: updated ? [new("https", repository.Canonical)] : []);
        }

        // A previous attempt can lose its acknowledgement after GitHub removes the ref.
        if (deletion.Code > 0)
        {
            var probe = await git.RunAsync(repository, RepositoryAccess.Read, null, timeout, ct,
                url => ["ls-remote", "--refs", "--exit-code", "--", url, immutableRemoteRef]);
            if (probe.Code == 2) return new(true);
        }
        return new(false, deletion.Error);
    }
}

public sealed partial class TaskServerStore
{
    /// <summary>
    /// Applies the immutable result-ref retention policy once. Selection is
    /// fail-closed: a ref is eligible only after retention, accepted/archive,
    /// a terminal non-infrastructure review, and supersession by a newer
    /// result-bearing RunAttempt. The current review subject is therefore
    /// never deleted.
    /// </summary>
    public async Task<ResultRefGcSweepResult> SweepResultRefsAsync(
        IResultRefDeleter deleter,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(deleter);
        if (!AuthorityReady || _mode is TaskServerMode.ReadOnly or TaskServerMode.Maintenance)
            return new ResultRefGcSweepResult(UtcNow, []);

        var sweptAt = UtcNow;
        var inventory = await ReadResultRefGcInventoryAsync(ct);
        var decisions = new List<ResultRefGcDecision>(inventory.Count);
        var candidates = new List<ResultRefGcInventoryRow>();

        foreach (var item in inventory)
        {
            var sparedReason = SparedReason(item, sweptAt);
            if (sparedReason is null)
            {
                candidates.Add(item);
                continue;
            }

            decisions.Add(ToDecision(
                item,
                ResultRefGcAction.Spared,
                sparedReason));
        }

        foreach (var item in candidates.Take(
                     Math.Clamp(_options.ResultRefGcBatchSize, 1, 500)))
        {
            ct.ThrowIfCancellationRequested();
            var deleted = await deleter.DeleteAsync(
                item.ProjectId,
                item.RepositoryId,
                item.RepositoryUrl!,
                item.ImmutableRemoteRef,
                ct);
            var action = deleted.Success
                ? ResultRefGcAction.Deleted
                : ResultRefGcAction.Failed;
            var reason = deleted.Success
                ? "retention-expired"
                : NormalizeGcError(deleted.Error);
            var completedAt = UtcNow;
            var observations = deleted.Success ? (deleted.UpdatedTargets ?? []).Select(target =>
                new GitHubWriteObservation("task-server-ref-gc", target, completedAt)) : [];
            await RecordResultRefGcAttemptAsync(item, action, reason, sweptAt, observations, ct);
            decisions.Add(ToDecision(item, action, reason));
        }

        foreach (var deferred in candidates.Skip(
                     Math.Clamp(_options.ResultRefGcBatchSize, 1, 500)))
        {
            decisions.Add(ToDecision(
                deferred,
                ResultRefGcAction.Spared,
                "batch-limit"));
        }

        return new ResultRefGcSweepResult(sweptAt, decisions);
    }

    private async Task<IReadOnlyList<ResultRefGcInventoryRow>> ReadResultRefGcInventoryAsync(
        CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT h.run_id,
                   t.task_key,
                   h.repository_id,
                   h.repository_url,
                   h.immutable_remote_ref,
                   h.result_sha,
                   h.fence,
                   h.retain_until,
                   t.state,
                   h.run_id = (
                       SELECT current_run.id
                         FROM runs current_run
                         JOIN result_handoffs current_handoff
                           ON current_handoff.run_id = current_run.id
                        WHERE current_run.task_id = h.task_id
                        ORDER BY current_run.created_at DESC, current_run.rowid DESC
                        LIMIT 1
                   ) AS is_current_attempt,
                   EXISTS (
                       SELECT 1
                         FROM review_subjects subject
                         JOIN review_attempts attempt
                           ON attempt.subject_id = subject.id
                        WHERE subject.source_run_id = h.run_id
                          AND attempt.reported_at IS NOT NULL
                          AND attempt.outcome IN ('Pass', 'ProductFailure')
                   ) AS has_terminal_review,
                   EXISTS (
                       SELECT 1
                         FROM review_subjects subject
                         JOIN review_attempts attempt
                           ON attempt.subject_id = subject.id
                        WHERE subject.source_run_id = h.run_id
                          AND attempt.status IN ('queued', 'leased', 'process-unknown')
                   ) AS has_active_review,
                   t.project_id
              FROM result_handoffs h
              JOIN tasks t ON t.id = h.task_id
              LEFT JOIN result_ref_gc gc ON gc.run_id = h.run_id
             WHERE h.immutable_remote_ref IS NOT NULL
               AND gc.deleted_at IS NULL
             ORDER BY gc.attempted_at, h.retain_until, h.run_id;
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<ResultRefGcInventoryRow>();
        while (await reader.ReadAsync(ct))
        {
            result.Add(new ResultRefGcInventoryRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetInt64(6),
                Parse(reader.GetString(7)),
                reader.GetString(8),
                reader.GetBoolean(9),
                reader.GetBoolean(10),
                reader.GetBoolean(11),
                reader.GetString(12)));
        }
        return result;
    }

    private async Task RecordResultRefGcAttemptAsync(
        ResultRefGcInventoryRow item,
        ResultRefGcAction action,
        string reason,
        DateTime attemptedAt,
        IEnumerable<GitHubWriteObservation> observations,
        CancellationToken ct)
    {
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            await ExecuteAsync(connection, """
                INSERT INTO result_ref_gc(
                    run_id, immutable_remote_ref, status, attempted_at,
                    deleted_at, last_error)
                VALUES (
                    $run, $ref, $status, $attempted,
                    $deleted, $error)
                ON CONFLICT(run_id) DO UPDATE SET
                    immutable_remote_ref = excluded.immutable_remote_ref,
                    status = excluded.status,
                    attempted_at = excluded.attempted_at,
                    deleted_at = coalesce(result_ref_gc.deleted_at, excluded.deleted_at),
                    last_error = excluded.last_error;
                """, ct, transaction,
                ("$run", item.RunId),
                ("$ref", item.ImmutableRemoteRef),
                ("$status", action.ToString().ToLowerInvariant()),
                ("$attempted", Iso(attemptedAt)),
                ("$deleted", action == ResultRefGcAction.Deleted
                    ? Iso(attemptedAt)
                    : null),
                ("$error", action == ResultRefGcAction.Failed
                    ? reason
                    : null));
            await RecordGitHubWritesAsync(connection, transaction, observations, ct);
            await AuditAsync(
                connection,
                transaction,
                "result-ref-gc",
                $"result-ref-gc.{action.ToString().ToLowerInvariant()}",
                "run",
                item.RunId,
                JsonSerializer.Serialize(new
                {
                    item.TaskKey,
                    item.RepositoryId,
                    item.ImmutableRemoteRef,
                    action = action.ToString().ToLowerInvariant(),
                    reason,
                }),
                ct);
        }, ct);
    }

    private static string? SparedReason(
        ResultRefGcInventoryRow item,
        DateTime now)
    {
        if (!ValidImmutableResultRef(
                item.ImmutableRemoteRef,
                item.RunId,
                item.Fence,
                item.ResultSha))
            return "invalid-result-ref";
        if (item.IsCurrentAttempt)
            return "current-attempt";
        if (item.State is not ("6-completed" or "7-archive"))
            return "card-not-accepted";
        if (item.HasActiveReview)
            return "review-active";
        if (!item.HasTerminalReview)
            return "review-not-terminal";
        if (item.RetainUntil > now)
            return "retention-window";
        if (string.IsNullOrWhiteSpace(item.RepositoryUrl))
            return "repository-url-missing";
        return null;
    }

    private static bool ValidImmutableResultRef(
        string value,
        string runId,
        long fence,
        string resultSha)
        => string.Equals(
            value,
            FencedGitRefs.ImmutableResult(runId, fence, resultSha),
            StringComparison.Ordinal);

    private static ResultRefGcDecision ToDecision(
        ResultRefGcInventoryRow item,
        ResultRefGcAction action,
        string reason)
        => new(
            item.RunId,
            item.TaskKey,
            item.RepositoryId,
            item.ImmutableRemoteRef,
            action,
            reason);

    private static string NormalizeGcError(string? value)
    {
        var normalized = string.IsNullOrWhiteSpace(value)
            ? "git deletion failed"
            : string.Join(
                " ",
                value.Split(
                    ['\r', '\n'],
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return normalized.Length <= 1000 ? normalized : normalized[..1000];
    }

    private sealed record ResultRefGcInventoryRow(
        string RunId,
        string TaskKey,
        string RepositoryId,
        string? RepositoryUrl,
        string ImmutableRemoteRef,
        string ResultSha,
        long Fence,
        DateTime RetainUntil,
        string State,
        bool IsCurrentAttempt,
        bool HasTerminalReview,
        bool HasActiveReview,
        string ProjectId);
}

public sealed class ResultRefGcHostedService(
    TaskServerStore store,
    IResultRefDeleter deleter,
    IOptions<TaskServerOptions> options,
    TaskServerStartupExecutionAdmission executionAdmission,
    ILogger<ResultRefGcHostedService> logger) : BackgroundService
{
    public bool ExecutionSuppressed => executionAdmission.IsPublicDemo;

    public async Task<ResultRefGcSweepResult> RunOnceAsync(
        CancellationToken ct = default)
    {
        if (ExecutionSuppressed)
            return new ResultRefGcSweepResult(DateTime.UtcNow, []);

        var result = await store.SweepResultRefsAsync(deleter, ct);
        foreach (var item in result.Decisions)
        {
            logger.LogInformation(
                "result-ref-gc action={Action} reason={Reason} ref={ResultRef} run={RunId} task={TaskKey} repository={RepositoryId}",
                item.Action.ToString().ToLowerInvariant(),
                item.Reason,
                item.ImmutableRemoteRef,
                item.RunId,
                item.TaskKey,
                item.RepositoryId);
        }
        logger.LogInformation(
            "result-ref-gc sweep-completed deleted={Deleted} spared={Spared} failed={Failed}",
            result.Deleted,
            result.Spared,
            result.Failed);
        return result;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (ExecutionSuppressed) return;

        if (!options.Value.ResultRefGcEnabled)
        {
            logger.LogInformation("result-ref-gc disabled");
            return;
        }

        var interval = TimeSpan.FromMinutes(
            Math.Clamp(options.Value.ResultRefGcSweepMinutes, 5, 7 * 24 * 60));
        using var timer = new PeriodicTimer(interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "result-ref-gc sweep-failed");
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
