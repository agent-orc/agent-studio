using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    internal async Task<ReviewModelCallSettlement?> ReadReviewModelCallSettlementAsync(
        string projectId, string attemptId, CancellationToken ct)
    {
        if (attemptId.StartsWith("rpkg_", StringComparison.Ordinal))
            return await ReadPackageModelCallSettlementAsync(projectId, attemptId, ct);
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT a.subject_id, a.task_id, a.report_id, a.fence, s.expected_result_sha,
                   a.host_id, a.outcome, a.report_json, capture.provenance_json
              FROM review_attempts a
              JOIN review_subjects s ON s.id = a.subject_id
              JOIN tasks t ON t.id = a.task_id
              LEFT JOIN model_call_review_claims capture ON capture.lease_id = a.lease_id
             WHERE t.project_id = $project AND a.id = $attempt AND a.report_id IS NOT NULL;
            """, null, ("$project", projectId), ("$attempt", attemptId));
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;

        var report = JsonSerializer.Deserialize<ReviewReportRequest>(row.GetString(7), ReviewJson)!;
        var controls = report.Commands.Select(Control)
            .Concat(report.Verdicts.Where(verdict => verdict.CarriedOverFrom is null)
                .SelectMany(verdict => AdditionalControls(verdict, report.Commands)))
            .ToArray();
        var rechecks = (report.FindingRound?.Rechecks ?? [])
            .Select(recheck => new ReviewModelCallRecheck(recheck.Id, recheck.Disposition)).ToArray();
        var priorFindings = rechecks.Select(recheck => recheck.FindingId).ToHashSet(StringComparer.Ordinal);
        var discoveries = report.Verdicts.Where(verdict => verdict.CarriedOverFrom is null)
            .SelectMany(verdict => (verdict.FindingClaims ?? [])
                .Where(finding => ReviewFindingIdentity.IsId(finding.Id) && !priorFindings.Contains(finding.Id!))
                .Select(finding => new ReviewModelCallDiscovery(finding.Id!, verdict.Aspect)))
            .Distinct().ToArray();
        var provenance = row.IsDBNull(8) ? null : JsonSerializer.Deserialize<ReviewCaptureClaim>(row.GetString(8))?.Provenance;
        return new(attemptId, row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt64(3),
            row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5), row.GetString(6),
            controls, rechecks, report.Cost, [], [], false, provenance, discoveries);
    }

    private static ReviewModelCallControl Control(ReviewCommandEvidenceDto command)
    {
        var agent = ReviewCommandKinds.IsAgent(command.ExecutionKind);
        var usage = agent ? command.ModelUsage : null;
        if (agent && usage is null
            && (command.InputTokens > 0 || command.OutputTokens > 0 || command.CacheReadTokens > 0 || command.CacheCreationTokens > 0))
            usage = [new(command.Model, command.InputTokens, command.OutputTokens, command.CacheReadTokens,
                command.CacheCreationTokens, command.InputIncludesCached, command.PinnedModel)];
        var reused = command.VerifyReusedFromAttemptId ?? command.BaselineReusedFromAttemptId;
        return new(command.StepId, command.Aspect, command.Phase, command.WorkspaceRole,
            command.StartedAt, command.FinishedAt, agent ? "coverage-receipt" : "process-span", usage, command.ExitCode, reused);
    }

    private static IEnumerable<ReviewModelCallControl> AdditionalControls(
        ReviewVerdictDto verdict, IReadOnlyList<ReviewCommandEvidenceDto> commands)
    {
        if (verdict.NonBlockingReview?.Command is { } auxiliary)
            yield return Control(auxiliary);
        if (verdict.FindingVerification is { } verification)
        {
            if (verification.VerifierUsage is { } verifier)
                yield return Receipt(ReviewFindingVerificationPolicy.StepId, verifier);
            if (verification.InitialFinderUsage is { } initial
                && commands.FirstOrDefault(command => command.Aspect == verdict.Aspect && command.RetryPerformed)
                    is { } retried)
                yield return Receipt(retried.StepId, initial);
        }

        ReviewModelCallControl Receipt(string step, ReviewCallUsage usage)
            => new(step, verdict.Aspect, "verification", "candidate", null, usage.FinishedAt,
                "coverage-receipt", usage.Models, null);
    }
}

internal sealed partial class ModelCallStore
{
    internal async Task<ReviewModelCallSettlement> ReconcileReviewModelCallsAsync(
        ProjectDto project, ReviewModelCallSettlement settlement, CancellationToken ct)
    {
        await readers.WaitAsync(ct);
        try
        {
            await using var connection = await OpenReadAsync(ct);
            if (connection is null)
                return settlement with
                {
                    Reconciliation = settlement.Controls.Where(control => control.Kind == "coverage-receipt")
                        .Select(control => control.StepId).Distinct(StringComparer.Ordinal)
                        .Select(step => new ReviewModelCallReconciliation(step, 0, 0, 0, 0, 0, "no-response-evidence"))
                        .ToArray(),
                };
            using var transaction = connection.BeginTransaction(deferred: true);

            SqliteCommand Read(string projection, string suffix) => Command(connection, transaction, $"""
                SELECT {projection}
                  FROM codex_call_stream stream
                  JOIN codex_live_call live ON live.stream_id = stream.id
                  JOIN model_call c ON c.id = live.call_id
                  JOIN model_call_revision r ON r.call_id = c.id AND r.revision = c.current_revision
                  JOIN model_call_provenance context ON context.stream_id = stream.id
                 WHERE stream.workspace_id = $workspace AND stream.project_id = $project
                   AND stream.run_id = $attempt AND c.task_id = $task
                   AND json_extract(context.provenance_json, '$.DeliverySha') = $delivery
                {suffix}
                """,
                ("$workspace", project.WorkspaceId), ("$project", project.ProjectId),
                ("$attempt", settlement.AttemptId), ("$task", settlement.TaskId), ("$delivery", settlement.DeliverySha));

            var observed = new Dictionary<string, ReviewModelCallReconciliation>(StringComparer.Ordinal);
            await using (var usage = Read("""
                json_extract(context.provenance_json, '$.StepId'), COUNT(*),
                SUM(r.prompt_tokens IS NOT NULL AND r.cached_input IS NOT NULL AND r.output IS NOT NULL),
                COALESCE(SUM(r.prompt_tokens), 0), COALESCE(SUM(r.cached_input), 0), COALESCE(SUM(r.output), 0)
                """, "GROUP BY json_extract(context.provenance_json, '$.StepId');"))
            await using (var row = await usage.ExecuteReaderAsync(ct))
            {
                while (await row.ReadAsync(ct))
                {
                    var step = row.GetString(0);
                    observed.Add(step, new(step, row.GetInt64(1), row.GetInt64(2),
                        row.GetInt64(3), row.GetInt64(4), row.GetInt64(5), "unmatched"));
                }
            }

            var responseIds = new List<string>();
            await using (var ids = Read("c.id", "ORDER BY c.happened_at_ms, c.id LIMIT 51;"))
            await using (var row = await ids.ExecuteReaderAsync(ct))
                while (await row.ReadAsync(ct)) responseIds.Add(row.GetString(0));

            var controls = settlement.Controls.Where(control => control.Kind == "coverage-receipt")
                .ToLookup(control => control.StepId, StringComparer.Ordinal);
            var comparisons = controls.Select(group => group.Key).Union(observed.Keys, StringComparer.Ordinal)
                .Select(step =>
                {
                    var counters = observed.GetValueOrDefault(step) ?? new(step, 0, 0, 0, 0, 0, "unmatched");
                    return counters with { Comparison = Compare(controls[step], counters) };
                }).ToArray();
            return settlement with
            {
                ResponseIds = responseIds.Take(50).ToArray(),
                HasMoreResponses = responseIds.Count > 50,
                Reconciliation = comparisons,
            };
        }
        finally { readers.Release(); }
    }

    private static string Compare(IEnumerable<ReviewModelCallControl> controls, ReviewModelCallReconciliation observed)
    {
        if (observed.Responses == 0) return "no-response-evidence";
        if (observed.Responses != observed.CompleteResponses) return "incomplete-response-counters";
        var receipts = controls.ToArray();
        if (receipts.Length == 0 || receipts.Any(control => control.Usage is not { Count: > 0 }))
            return "no-complete-settlement-control";
        var rows = receipts.SelectMany(control => control.Usage!).ToArray();
        if (rows.Any(row => row.InputIncludesCached is null || row.CacheCreationTokens != 0
            || !ProviderUsageNormalization.IsOpenAiModel(row.Model ?? row.PinnedModel ?? string.Empty)))
            return "incomparable-settlement-control";
        return observed.PromptTokens == rows.Sum(row => row.InputTokens + (row.InputIncludesCached == true ? 0 : row.CacheReadTokens))
            && observed.CachedInput == rows.Sum(row => row.CacheReadTokens)
            && observed.Output == rows.Sum(row => row.OutputTokens)
            ? "counter-match" : "counter-mismatch";
    }
}
