using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private sealed record ReviewCaptureClaim(ModelCallProvenance Provenance, IReadOnlyDictionary<string, string> CodexSteps);

    private static ModelCallTrigger ConflictTrigger(MechanicalRoundDelta delta)
        => new(ModelCallCause.MergeConflict, DecisionId: delta.DecisionId, ParentRunId: delta.ParentRunId,
            DeliverySha: delta.DeliverySha);

    private static async Task SaveCodingModelCallTriggerAsync(SqliteConnection connection, SqliteTransaction transaction,
        string runId, FollowUpDeliveryDto? followUp, MechanicalRoundDelta? delta, CancellationToken ct,
        SessionContinuationLedgerEntry? fallback = null)
    {
        var trigger = followUp?.Trigger ?? (followUp is null && delta is null
            ? new(ModelCallCause.Initial, Round: 0) : new(ModelCallCause.Unknown));
        ModelCallTrigger? conflict = null;
        if (delta is not null)
            conflict = ConflictTrigger(delta);
        else if (MechanicalFallbackBase(fallback).Sha is { } sha)
        {
            var (_, previousConflict) = await ReadCodingModelCallTriggerAsync(connection, transaction, fallback!.AttemptId, ct);
            conflict = previousConflict ?? new(ModelCallCause.MergeConflict, ParentRunId: fallback.AttemptId, DeliverySha: sha);
            if (followUp is null)
                trigger = new(ModelCallCause.TechnicalRetry, ParentRunId: fallback.AttemptId, DeliverySha: sha);
        }
        await ExecuteAsync(connection, """
            INSERT INTO model_call_coding_causes(run_id, trigger_json, conflict_json)
            VALUES ($run, $trigger, $conflict);
            """, ct, transaction, ("$run", runId), ("$trigger", JsonSerializer.Serialize(trigger)),
            ("$conflict", conflict is null ? null : JsonSerializer.Serialize(conflict)));
    }

    private static async Task<(ModelCallTrigger? Trigger, ModelCallTrigger? Conflict)> ReadCodingModelCallTriggerAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string runId, CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT trigger_json, conflict_json FROM model_call_coding_causes WHERE run_id = $run;
            """, transaction, ("$run", runId));
        await using var row = await command.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct)
            ? (JsonSerializer.Deserialize<ModelCallTrigger>(row.GetString(0)),
                row.IsDBNull(1) ? null : JsonSerializer.Deserialize<ModelCallTrigger>(row.GetString(1)))
            : (null, null);
    }

    private static async Task<string?> SaveReviewModelCallClaimAsync(SqliteConnection connection,
        SqliteTransaction transaction, ReviewSubjectDto subject, ReviewLeaseDto lease, int attemptNumber,
        string? principalId, IReadOnlyList<ReviewFindingClaim>? openFindings, CancellationToken ct,
        string? previousLeaseId = null)
    {
        if (principalId is null) return null;
        var project = (string)(await ScalarAsync(connection, "SELECT project_id FROM tasks WHERE id = $task;",
            ct, transaction, ("$task", subject.TaskId)))!;
        var saved = previousLeaseId is null ? null : await ScalarAsync(connection, """
            SELECT provenance_json FROM model_call_review_claims WHERE lease_id = $lease;
            """, ct, transaction, ("$lease", previousLeaseId)) as string;
        if (saved is null)
        {
            var (trigger, conflict) = await ReadCodingModelCallTriggerAsync(connection, transaction, subject.SourceRunId, ct);
            // The finalization evidence establishes when the mechanical instruction actually resolved a conflict.
            if (conflict is not null && await ScalarAsync(connection, """
                SELECT 1 FROM events WHERE run_id = $run AND kind = 'session.continuation'
                  AND json_extract(payload_json, '$.IntegrationConflictResolved') = 1 LIMIT 1;
                """, ct, transaction, ("$run", subject.SourceRunId)) is not null)
                trigger = conflict;

            string? retryOf = null, retryReason = null;
            await using (var prior = Command(connection, """
                SELECT id, failure_classification FROM review_attempts
                 WHERE subject_id = $subject AND attempt_number = $previous AND outcome = 'ReviewInfra';
                """, transaction, ("$subject", subject.SubjectId), ("$previous", attemptNumber - 1)))
            await using (var row = await prior.ExecuteReaderAsync(ct))
            {
                if (await row.ReadAsync(ct))
                {
                    retryOf = row.GetString(0);
                    retryReason = row.IsDBNull(1) ? null : row.GetString(1);
                }
            }

            var cause = trigger ?? new(ModelCallCause.Unknown);
            var provenance = new ModelCallProvenance(
                retryOf is null ? cause : new(ModelCallCause.TechnicalRetry, retryOf),
                ReviewSubjectId: subject.SubjectId, Round: cause.Round, ReviewAttemptNumber: attemptNumber,
                DeliverySha: subject.ExpectedResultSha, RetryOf: retryOf,
                VerificationFindingIds: openFindings?.Select(finding => finding.Id).OfType<string>()
                    .Distinct(StringComparer.Ordinal).ToArray(),
                ParentTrigger: retryOf is null ? null : cause, RetryReason: retryReason);
            var steps = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var command in subject.Plan.Commands)
            {
                AddStep(command);
                if (command.NonBlockingReviewer is { } reviewer) AddStep(reviewer);
                if (command.FindingVerifier is { Enabled: true } verifier
                    && string.Equals(verifier.CliType, "codex", StringComparison.OrdinalIgnoreCase))
                    steps.TryAdd(ReviewFindingVerificationPolicy.StepId, command.Aspect);
            }

            saved = JsonSerializer.Serialize(new ReviewCaptureClaim(provenance, steps));

            void AddStep(ReviewCommandDto step)
            {
                if (ReviewCommandKinds.IsAgent(step.ExecutionKind)
                    && string.Equals(step.CliType, "codex", StringComparison.OrdinalIgnoreCase))
                    steps.TryAdd(step.StepId, step.Aspect);
            }
        }

        await ExecuteAsync(connection, """
            INSERT INTO model_call_review_claims(lease_id, attempt_id, executor_id, principal_id,
                instance_id, host_id, fence, acquired_at, provenance_json)
            VALUES ($lease, $attempt, $executor, $principal, $instance, $host, $fence, $at, $provenance);
            """, ct, transaction, ("$lease", lease.LeaseId), ("$attempt", lease.AttemptId),
            ("$executor", lease.ExecutorId), ("$principal", principalId), ("$instance", lease.InstanceId),
            ("$host", lease.HostId), ("$fence", lease.Fence), ("$at", Iso(lease.AcquiredAt)), ("$provenance", saved));
        return project;
    }

    internal async Task<CodexCallAuthority> AuthorizeReviewCodexCaptureAsync(
        TaskServerPrincipal principal, CodexCallLaunch launch, CancellationToken ct)
    {
        if (launch.RunId.StartsWith("rpkg_", StringComparison.Ordinal))
            return await AuthorizePackageCodexCaptureAsync(principal, launch, ct);
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT t.id, t.task_key, c.host_id, c.acquired_at, a.reported_at, a.cleaned_at,
                   c.provenance_json
              FROM model_call_review_claims c
              JOIN review_attempts a ON a.id = c.attempt_id
              JOIN tasks t ON t.id = a.task_id
             WHERE c.attempt_id = $attempt AND t.project_id = $project AND c.executor_id = $runner
               AND c.principal_id = $principal AND c.fence = $fence AND c.lease_id = $lease AND c.instance_id = $instance;
            """, null, ("$attempt", launch.RunId), ("$project", launch.ProjectId), ("$runner", principal.RunnerId),
            ("$principal", principal.PrincipalId), ("$fence", launch.Fence), ("$lease", launch.LeaseId),
            ("$instance", launch.InstanceId));
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct))
            throw new StudioAuthorizationException("model-call-review-denied", "The recorded review claim does not authorize this capture.");

        var capture = JsonSerializer.Deserialize<ReviewCaptureClaim>(row.GetString(6))!;
        if (launch.ReviewStepId is not { } step || !capture.CodexSteps.TryGetValue(step, out var aspect))
            throw new StudioAuthorizationException("model-call-review-step-denied", "The review claim has no matching Codex step.");

        var provenance = capture.Provenance with
        {
            StepId = step,
            Aspect = aspect,
            VerificationFindingIds = step != ReviewFindingVerificationPolicy.StepId
                && string.Equals(aspect, ReviewFindingIdentity.Aspect, StringComparison.OrdinalIgnoreCase)
                ? capture.Provenance.VerificationFindingIds : null,
        };

        if (launch.TechnicalRetry)
            provenance = provenance with
            {
                Trigger = new(ModelCallCause.TechnicalRetry),
                ParentTrigger = provenance.ParentTrigger ?? provenance.Trigger,
                RetryOf = launch.RunId,
                RetryReason = "unparseable-verdict",
            };

        var task = row.GetString(0);
        var card = row.GetString(1);
        var host = row.GetString(2);
        var from = ModelCallTime(row.GetString(3));
        var until = !row.IsDBNull(4) ? ModelCallTime(row.GetString(4))
            : row.IsDBNull(5) ? (long?)null : ModelCallTime(row.GetString(5));
        await row.DisposeAsync();
        return new(await RequireProjectAsync(launch.ProjectId, ct), task, card, host,
            principal.RunnerId!, from, until, provenance);
    }

    private static long ModelCallTime(string value) => new DateTimeOffset(Parse(value)).ToUnixTimeMilliseconds();
}
