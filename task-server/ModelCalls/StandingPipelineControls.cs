using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    internal async Task<IReadOnlyList<ModelCallStandingRow>> ReadStandingControlsAsync(ProjectDto project,
        long from, long until, TaskDto? task, ExplorerScope scope, long detailFrom, bool isLifecycle, CancellationToken ct)
    {
        if (scope.Model is not null || scope.Level is not null || scope.Cause is not null ||
            scope.Kind is not null || scope.CardClass is not null)
            return [];

        var start = Math.Max(from, detailFrom);
        var rows = new List<ModelCallStandingRow>();
        if (isLifecycle && task is not null)
        {
            var created = StandingTime(task.CreatedAt);
            if (created >= start && created < until && scope.Host is null && scope.Step is null or "card-created")
                rows.Add(new("unknown", "card-created", created, created, Source: "Task register"));
        }

        if (start >= until) return rows;
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT a.id, a.host_id, a.report_json, 'Review settlement', a.outcome
            FROM review_attempts a JOIN tasks t ON t.id = a.task_id
            WHERE t.project_id = $project AND ($task IS NULL OR t.id = $task)
              AND a.report_json IS NOT NULL AND a.reported_at >= $start
            UNION ALL
            SELECT a.id, a.host_id, a.report_json, 'Gate settlement', a.outcome
            FROM gate_attempts a JOIN gate_subjects s ON s.id = a.subject_id JOIN tasks t ON t.id = s.task_id
            WHERE t.project_id = $project AND ($task IS NULL OR t.id = $task)
              AND a.report_json IS NOT NULL AND a.reported_at >= $start
            UNION ALL
            SELECT c.id, NULL, c.report_response_json, 'Integration settlement', c.last_outcome
            FROM integration_commands c
            WHERE c.project_id = $project AND ($task IS NULL OR c.task_id = $task)
              AND c.report_response_json IS NOT NULL AND c.updated_at >= $start
            UNION ALL
            SELECT c.attempt_id, c.host_id, p.report_json, 'Package settlement', NULL
            FROM model_call_package_claims c JOIN review_package_subjects p ON p.id = c.package_id
            WHERE c.project_id = $project AND $task IS NULL AND p.report_json IS NOT NULL
              AND json_extract(p.state_json, '$.attemptId') = c.attempt_id
              AND julianday(json_extract(p.state_json, '$.reportedAt')) >= julianday($start)
            ORDER BY 1;
            """, null, ("$project", project.ProjectId), ("$task", task?.TaskId),
            ("$start", Iso(DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime)));
        var cells = new Dictionary<(string Host, string Step, string Source), ModelCallStandingRow>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var attempt = reader.GetString(0);
            var host = reader.IsDBNull(1) ? "unknown" : reader.GetString(1);
            var json = reader.GetString(2);
            var source = reader.GetString(3);
            var outcome = reader.IsDBNull(4) ? null : reader.GetString(4);
            if (source == "Integration settlement")
            {
                var report = JsonSerializer.Deserialize<IntegrationReportResponse>(json)!;
                var at = StandingTime(report.Command.UpdatedAt);
                if (isLifecycle && at >= start && at < until && scope.Host is null or "unknown" &&
                    scope.Step is null or "integration")
                    rows.Add(new(host, "integration", at, at, Source: source, Attempt: attempt, Outcome: report.Command.LastOutcome));
                continue;
            }

            if (source == "Package settlement")
            {
                var report = JsonSerializer.Deserialize<ReviewPackageReportRequest>(json, ReviewJson)!;
                foreach (var item in report.Commands)
                    Add(host, item.StepId, item.StartedAt, item.FinishedAt, item.CliType is not null,
                        source, attempt, report.Outcome);
                continue;
            }

            if (source == "Gate settlement")
            {
                var report = JsonSerializer.Deserialize<GateReport>(json, GateJson)!;
                foreach (var item in report.Commands)
                    Add(host, item.StepId, item.StartedAt, item.FinishedAt, false, source, attempt, outcome);
                continue;
            }

            var review = JsonSerializer.Deserialize<ReviewReportRequest>(json, ReviewJson)!;
            foreach (var item in review.Commands.Concat(review.Verdicts.Where(v => v.CarriedOverFrom is null)
                .Select(v => v.NonBlockingReview?.Command).OfType<ReviewCommandEvidenceDto>()))
            {
                var control = Control(item);
                if (control.ReusedFromAttemptId is not null) continue;
                Add(item.HostId ?? host, control.StepId, item.StartedAt, item.FinishedAt,
                    control.Kind == "coverage-receipt", source, attempt, outcome);
            }

            if (isLifecycle && (scope.Host is null || scope.Host == host))
            {
                foreach (var verdict in review.Verdicts.Where(v => v.CarriedOverFrom is null))
                {
                    if (scope.Step is not null && scope.Step != verdict.Aspect) continue;
                    var linked = (review.FindingRound?.Rechecks ?? []).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
                    var findings = (verdict.FindingClaims ?? []).Where(item =>
                            ReviewFindingIdentity.IsId(item.Id) && !linked.Contains(item.Id!))
                        .Select(item => item.Id!).Distinct(StringComparer.Ordinal).ToArray();
                    var finished = review.Commands.Where(item => item.Aspect == verdict.Aspect)
                        .Select(item => StandingTime(item.FinishedAt)).DefaultIfEmpty().Max();
                    if (findings.Length > 0 && finished >= start && finished < until)
                        rows.Add(new(host, verdict.Aspect, finished, finished, Source: source,
                            Discoveries: findings, Attempt: attempt));
                }
            }

            if (rows.Count > ModelCallStore.StandingLimit || cells.Count > ModelCallStore.StandingLimit) break;
        }
        return isLifecycle ? rows : cells.Values.ToArray();

        void Add(string host, string step, DateTime started, DateTime finished, bool agent, string source,
            string attempt, string? outcome)
        {
            if (scope.Host is not null && scope.Host != host || scope.Step is not null && scope.Step != step) return;
            var ended = StandingTime(finished);
            var began = StandingTime(started);
            var first = agent ? ended : Math.Max(start, began);
            var last = agent ? ended : Math.Min(until, ended);
            if (agent ? ended < start || ended >= until : last <= first) return;

            var row = new ModelCallStandingRow(host, step, first, last, Source: source,
                Executions: agent ? 1 : null, ProcessMs: agent ? null : last - first, ProcessIntervals: agent ? null : 1,
                Attempt: isLifecycle ? attempt : null, Outcome: isLifecycle ? outcome : null);
            if (isLifecycle)
            {
                rows.Add(row);
                return;
            }
            var key = (host, step, source);
            if (cells.TryGetValue(key, out var previous))
                row = row with
                {
                    FirstMs = Math.Min(previous.FirstMs, first),
                    LastMs = Math.Max(previous.LastMs, last),
                    Executions = Sum(previous.Executions, row.Executions),
                    ProcessMs = Sum(previous.ProcessMs, row.ProcessMs),
                    ProcessIntervals = Sum(previous.ProcessIntervals, row.ProcessIntervals),
                };
            cells[key] = row;
        }
    }

    private static long? Sum(long? first, long? second) =>
        first is null && second is null ? null : first.GetValueOrDefault() + second.GetValueOrDefault();

    private static long StandingTime(DateTime value) =>
        new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
}
