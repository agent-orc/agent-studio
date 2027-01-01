using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace AgentStudio.TaskServer;

/// <summary>
/// AGT-5038: the executor and capability choice of a coding, review or
/// verification attempt. The executor that holds the attempt lease writes it
/// once per fence before launch; a replay of the same choice is idempotent and
/// another choice for the same fence is refused. The value is the optional
/// <c>execution_choice_json</c> column of the attempt's own table, so attempts
/// recorded before this change keep a null value and load unchanged.
/// </summary>
public sealed partial class TaskServerStore
{
    private static readonly JsonSerializerOptions ExecutionChoiceJson = new(JsonSerializerDefaults.Web);

    private sealed record ExecutionAttemptAuthority(
        string? LeaseId, long Fence, string? ExecutorId, string? InstanceId, bool Live, string? ChoiceJson);

    private static async Task ApplyAttemptExecutionChoiceMigrationAsync(SqliteConnection connection, CancellationToken ct)
    {
        await EnsureColumnAsync(connection, "runs", "execution_choice_json", "TEXT", ct);
        await EnsureColumnAsync(connection, "review_attempts", "execution_choice_json", "TEXT", ct);
        await EnsureColumnAsync(connection, "gate_attempts", "execution_choice_json", "TEXT", ct);
    }

    public async Task<AttemptExecutionChoiceReceipt> RecordAttemptExecutionChoiceAsync(
        string role, string attemptId, AttemptExecutionChoiceRequest request, CancellationToken ct)
    {
        RequireWritable();
        if (!AttemptExecutionRoles.IsKnown(role)) throw new ArgumentException($"Unknown attempt role '{role}'.");
        if (string.IsNullOrWhiteSpace(request.ExecutorId) || string.IsNullOrWhiteSpace(request.InstanceId)
            || string.IsNullOrWhiteSpace(request.LeaseId) || request.Fence <= 0)
            throw new ArgumentException("An executor choice names the executor, instance, lease and fence.");
        AttemptExecutionContract.Validate(request.Choice);
        AttemptExecutionChoiceReceipt? receipt = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var authority = await ReadExecutionAttemptAuthorityAsync(connection, transaction, role, attemptId, ct)
                ?? throw new KeyNotFoundException("Attempt was not found.");
            var existing = ReadExecutionChoice(authority.ChoiceJson);
            if (authority.LeaseId != request.LeaseId || authority.Fence != request.Fence
                || authority.ExecutorId != request.ExecutorId || authority.InstanceId != request.InstanceId)
                throw new TaskServerConflictException("stale-fence", "Executor choice does not match the attempt authority.");
            switch (AttemptExecutionContract.Compare(existing, request.LeaseId, request.Fence, request.Choice))
            {
                case AttemptExecutionChoiceVerdict.Replay:
                    receipt = new(attemptId, role, existing!, true);
                    return;
                case AttemptExecutionChoiceVerdict.StaleFence:
                    throw new TaskServerConflictException("stale-fence", "A newer fence already recorded its executor choice.");
                case AttemptExecutionChoiceVerdict.Conflict:
                    throw new TaskServerConflictException(AttemptExecutionContract.ChoiceConflictCode,
                        "This fence already recorded a different executor and capability choice.");
            }
            // A first choice is recorded only before launch, while the lease is live.
            if (!authority.Live)
                throw new TaskServerConflictException("stale-fence", "Only a live attempt lease can record its executor choice.");
            var record = new AttemptExecutionRecord(request.LeaseId, request.Fence, request.Choice, UtcNow);
            var table = role switch
            {
                AttemptExecutionRoles.Coding => "runs",
                AttemptExecutionRoles.Review => "review_attempts",
                _ => "gate_attempts",
            };
            await ExecuteAsync(connection, $"UPDATE {table} SET execution_choice_json = $choice WHERE id = $id;", ct,
                transaction, ("$choice", JsonSerializer.Serialize(record, ExecutionChoiceJson)), ("$id", attemptId));
            receipt = new(attemptId, role, record, false);
        }, ct);
        return receipt!;
    }

    private async Task<ExecutionAttemptAuthority?> ReadExecutionAttemptAuthorityAsync(
        SqliteConnection connection, SqliteTransaction transaction, string role, string attemptId, CancellationToken ct)
    {
        var sql = role switch
        {
            AttemptExecutionRoles.Coding => """
                SELECT l.lease_id, l.fence, l.runner_id, l.instance_id,
                       CASE WHEN l.status = 'active' THEN 1 ELSE 0 END, r.execution_choice_json
                  FROM runs r JOIN leases l ON l.run_id = r.id
                 WHERE r.id = $id;
                """,
            AttemptExecutionRoles.Review => """
                SELECT lease_id, fence, executor_id, instance_id,
                       CASE WHEN status = 'leased' AND expires_at > $now THEN 1 ELSE 0 END, execution_choice_json
                  FROM review_attempts WHERE id = $id;
                """,
            _ => """
                SELECT lease_id, fence, executor_id, instance_id,
                       CASE WHEN state IN ('claimed', 'materializing', 'running') AND expires_at > $now
                            THEN 1 ELSE 0 END, execution_choice_json
                  FROM gate_attempts WHERE id = $id;
                """,
        };
        await using var command = Command(connection, sql, transaction, ("$id", attemptId), ("$now", Iso(UtcNow)));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new ExecutionAttemptAuthority(
            reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? 0 : reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetInt64(4) == 1, reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    /// <summary>Reads the optional column; a missing or unreadable value is no recorded choice.</summary>
    internal static AttemptExecutionRecord? ReadExecutionChoice(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<AttemptExecutionRecord>(json, ExecutionChoiceJson); }
        catch (JsonException) { return null; }
    }

    private static AttemptExecutionRecord? ReadExecutionChoice(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : ReadExecutionChoice(reader.GetString(ordinal));
}
