using AgentStudio.OrchestrationDecisions;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private static async Task<ReviewPlanFailure?> ReadCodingPreparationFailureAsync(
        SqliteConnection connection, SqliteTransaction transaction, string taskId, string hostId, CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT attempts, last_error, retry_at
              FROM coding_preparation_failures
             WHERE task_id = $task AND host_id = $host;
            """, transaction, ("$task", taskId), ("$host", hostId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new ReviewPlanFailure(reader.GetInt32(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : Parse(reader.GetString(2)))
            : null;
    }

    private async Task<bool> CodingPreparationWaitsAsync(SqliteConnection connection,
        SqliteTransaction transaction, string taskId, string hostId, CancellationToken ct)
        => (await ReadCodingPreparationFailureAsync(connection, transaction, taskId, hostId, ct))?.Waits(UtcNow) == true;

    private async Task RecordCodingPreparationFailureAsync(SqliteConnection connection, SqliteTransaction transaction,
        LeaseDto lease, string hostId, string diagnostic, CancellationToken ct)
    {
        var prior = await ReadCodingPreparationFailureAsync(connection, transaction, lease.TaskId, hostId, ct);
        var failure = CodingPreparationFailure.Next(prior, CredentialRedactor.Redact(diagnostic), UtcNow);
        await ExecuteAsync(connection, """
            INSERT INTO coding_preparation_failures(task_id, host_id, attempts, last_error, retry_at)
            VALUES ($task, $host, $attempts, $reason, $retry)
            ON CONFLICT(task_id, host_id) DO UPDATE SET attempts = excluded.attempts,
                last_error = excluded.last_error, retry_at = excluded.retry_at;
            """, ct, transaction, ("$task", lease.TaskId), ("$host", hostId), ("$attempts", failure.Count),
            ("$reason", failure.Reason), ("$retry", failure.RetryAtUtc is { } retry ? Iso(retry) : null));

        if (failure.RetryAtUtc is null && (prior is null || prior.RetryAtUtc is not null))
            await AppendLifecycleEventAsync(connection, transaction, lease.RunId, lease.TaskId, lease.Fence,
                TimelineEventKinds.CodingPreparationHeld, new
                {
                    host = hostId,
                    attempts = failure.Count,
                    reason = failure.Reason,
                    message = $"Coding on {hostId} is held after {failure.Count} repository preparation failures.",
                }, ct);
    }

    private static Task ClearCodingPreparationFailuresAsync(SqliteConnection connection,
        SqliteTransaction transaction, string taskId, CancellationToken ct)
        => ExecuteAsync(connection, "DELETE FROM coding_preparation_failures WHERE task_id = $task;",
            ct, transaction, ("$task", taskId));
}
