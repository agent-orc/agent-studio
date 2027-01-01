using System.Globalization;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private async Task RecordClaimModelSelectionAsync(SqliteConnection connection, SqliteTransaction transaction,
        string runId, string taskId, long fence, string executorId, string host, SelectionResult? selection,
        SessionRouteOrigin origin, CancellationToken ct)
    {
        if (selection is null)
        {
            // A claim without a selector still needs fenced evidence at completion.
            await ExecuteAsync(connection, "UPDATE runs SET route_origin_json = $origin WHERE id = $run;",
                ct, transaction, ("$origin", JsonSerializer.Serialize(origin)), ("$run", runId));
            return;
        }

        await StoreModelRouteAssignmentsAsync(connection, transaction, taskId, runId, executorId, host,
            [(selection, null, null)], ct);
        if (selection.IsFallback) origin = origin with { IsFallback = true };
        await AppendLifecycleEventAsync(connection, transaction, runId, taskId, fence, "run.model-selection",
            new { selectionId = selection.LedgerId, provider = selection.Route.CliType, selection, routeOrigin = origin }, ct);
    }

    private static async Task<SessionRouteOrigin?> ReadSessionRouteOriginAsync(
        SqliteConnection connection, SqliteTransaction transaction, string runId, CancellationToken ct)
    {
        var json = await ScalarAsync(connection, """
            SELECT COALESCE(route_origin_json, (
                SELECT json_extract(payload_json, '$.routeOrigin') FROM events
                 WHERE run_id = $run AND kind = 'run.model-selection' ORDER BY rowid DESC LIMIT 1
            )) FROM runs WHERE id = $run;
            """, ct, transaction, ("$run", runId)) as string;
        return json is null ? null : JsonSerializer.Deserialize<SessionRouteOrigin>(json);
    }

    private async Task<SelectionResult?> SelectTaskRouteAsync(SqliteConnection connection, SqliteTransaction transaction,
        string taskId, string runnerId, string provider, string? model, string? thinking, CancellationToken ct,
        string consumer = SelectionConsumers.Coding, string? stepId = null, string? taskMode = null,
        bool codexCheckoutUnavailable = false, bool fixedRoute = false, string? reviewDecision = null)
    {
        if (_modelRouteAdmission is null) return null;
        string? project = null;
        string? key = null;
        string? taskType = null;
        string? title = null;
        string? prompt = null;
        string? hostId = null;
        long version = 0;
        var started = UtcNow;
        await using (var command = Command(connection, """
            SELECT p.name, t.task_key, f.task_type, f.thinking_level, t.title, t.body, t.version, r.host_id,
                   COALESCE(r.instance_started_at, r.registered_at)
              FROM tasks t JOIN projects p ON p.id = t.project_id
              JOIN runners r ON r.id = $runner
              LEFT JOIN task_studio_fields f ON f.task_id = t.id WHERE t.id = $task;
            """, transaction, ("$task", taskId), ("$runner", runnerId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct))
            {
                project = reader.GetString(0);
                key = reader.GetString(1);
                taskType = reader.IsDBNull(2) ? null : reader.GetString(2);
                title = reader.GetString(4);
                prompt = reader.IsDBNull(5) ? null : reader.GetString(5);
                version = reader.GetInt64(6);
                hostId = reader.GetString(7);
                started = Parse(reader.GetString(8));
                if (consumer == SelectionConsumers.Coding && !fixedRoute && thinking is null && !reader.IsDBNull(3))
                    thinking = reader.GetString(3);
            }
        var now = UtcNow;
        var accepted = new List<SelectionRoute>();
        var refused = new List<SelectionRoute>();
        var unavailable = new List<string>();
        var checking = new List<string>();
        var auth = new Dictionary<string, (string Status, string? Outcome, bool Fresh)>();
        await using (var command = Command(connection, """
            SELECT c.capability_key, c.advertised_status, c.fresh_until > $now,
                   COALESCE(c.health_outcome, c.signal)
              FROM runner_capabilities c JOIN runners r ON r.id = c.runner_id
             WHERE c.runner_id = $runner AND c.advertised_instance_id = r.instance_id
               AND (c.capability_key LIKE 'model-acceptance:%' OR c.capability_key LIKE 'provider-auth:%')
             ORDER BY c.capability_key;
            """, transaction, ("$runner", runnerId), ("$now", Iso(now))))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var parts = reader.GetString(0).Split(':', 3);
                var status = reader.GetString(1);
                var fresh = reader.GetBoolean(2);
                if (parts.Length == 2 && parts[0] == "provider-auth")
                    auth[parts[1]] = (status, reader.IsDBNull(3) ? null : reader.GetString(3), fresh);
                if (parts.Length != 3 || parts[0] != "model-acceptance") continue;
                var route = new SelectionRoute(parts[1], parts[2], null);
                if (status == "unavailable"
                    || !await MeetsClaudeVersionFloorAsync(connection, transaction, runnerId, parts[1], parts[2], ct)
                    || await ModelCapacityActiveAsync(connection, transaction, runnerId, parts[1], parts[2], now, ct))
                    refused.Add(route);
                else if (status == "ready" && fresh)
                    accepted.Add(route);
            }
        foreach (var cli in new[] { "claude", "codex" })
        {
            var report = auth.GetValueOrDefault(cli);
            if ((cli == "codex" && codexCheckoutUnavailable) || report.Status == "unavailable"
                || report.Outcome is "credential_invalid" or "provider_incident"
                || await ProviderUnauthorizedOnHostAsync(connection, transaction, runnerId, cli, ct))
                unavailable.Add(cli);
            else if (ModelAcceptanceAdmissionPolicy.CheckingSignIn(report.Status, report.Outcome, report.Fresh))
            {
                checking.Add(cli);
                unavailable.Add(cli);
            }
            else if (!await IsRunnerCapabilityReadyAsync(connection, transaction, runnerId,
                         CapabilityProtocol.ProviderAuthentication(cli), ct))
                unavailable.Add(cli);
        }
        var previous = consumer == SelectionConsumers.Coding && !fixedRoute
            ? await ReadPreviousSessionAsync(connection, transaction, taskId, ct) : null;
        var decisionId = reviewDecision ?? $"{taskId}:{version}";
        var decision = await _modelRouteAdmission.SelectAsync(new(new SelectionRequest
        {
            Consumer = consumer, Project = project, StepId = stepId, TaskKey = key,
            TaskType = taskType, TaskMode = taskMode, TaskTitle = title, TaskPrompt = prompt, IsExplicitPin = true,
            AttemptId = decisionId, ExecutorId = runnerId,
            Host = new(hostId), Pins = new(provider, model, thinking,
                fixedRoute ? SelectionPinMode.Hard : SelectionPinMode.Preference),
            AccountBindings = await ReadSelectionAccountsAsync(connection, transaction, runnerId, ct),
            Continuation = previous is { CapturedSessionId.Length: > 0, Model.Length: > 0 }
                && previous.RouteOrigin?.IsFallback != true
                ? new(previous.Provider, previous.Model, previous.ThinkingLevel) : null,
            Required = new(SameClassOnly: SelectionConsumers.IsReview(consumer)),
        }, accepted, unavailable)
        {
            HostProbes = consumer == SelectionConsumers.Coding
                ? new(ModelAcceptanceAdmissionPolicy.MissingAnswer(started, now) == ModelAcceptanceAdmission.Pending,
                    checking, refused) : null,
        }, ct);
        return decision with { DecisionId = decisionId };
    }

    private async Task<bool> IsRunnerCapabilityReadyAsync(SqliteConnection connection, SqliteTransaction transaction,
        string runnerId, string key, CancellationToken ct)
        => await RunnerCapabilityReadyUntilAsync(connection, transaction, runnerId, key, ct) is not null;

    private async Task<DateTime?> RunnerCapabilityReadyUntilAsync(SqliteConnection connection,
        SqliteTransaction transaction, string runnerId, string key, CancellationToken ct)
        => await ScalarAsync(connection, """
            SELECT c.fresh_until FROM runner_capabilities c JOIN runners r ON r.id = c.runner_id
             WHERE c.runner_id = $runner AND c.advertised_instance_id = r.instance_id
               AND c.capability_key = $key AND c.advertised_status = 'ready'
               AND c.fresh_until > $now AND c.health_state NOT IN ('draining', 'held', 'blocked');
            """, ct, transaction, ("$runner", runnerId), ("$key", key), ("$now", Iso(UtcNow))) is string freshUntil
            ? Parse(freshUntil) : null;

    private async Task<(ReviewSubjectDto? Subject, string? Reason, string? ReasonCode)> RouteReviewAsync(
        SqliteConnection connection, SqliteTransaction transaction, ReviewSubjectDto subject, string attemptId,
        string runnerId, IReadOnlySet<string> capabilities, CancellationToken ct)
    {
        if (_modelRouteAdmission is null) return (subject, null, null);
        var commands = new List<ReviewCommandDto>();
        string? waitReason = null;
        string? reasonCode = null;
        for (var index = 0; index < subject.Plan.Commands.Count; index++)
        {
            var command = subject.Plan.Commands[index];
            if (!ReviewCommandKinds.IsAgent(command.ExecutionKind)) { commands.Add(command); continue; }
            var selected = await SelectTaskRouteAsync(connection, transaction, subject.TaskId, runnerId,
                command.CliType ?? command.FileName, command.Model, command.ThinkingLevel, ct,
                command.Aspect == "deep-review" ? SelectionConsumers.ReviewDeep
                    : command.Aspect.Contains("grade", StringComparison.Ordinal) ? SelectionConsumers.ReviewGrade : SelectionConsumers.ReviewAspect,
                command.StepId, subject.Plan.TaskMode,
                codexCheckoutUnavailable: !ReviewCheckoutReadPolicy.Allows(command, "codex", capabilities),
                reviewDecision: $"{attemptId}:{index}");
            if (selected is not { ShouldLaunch: true })
            {
                if (waitReason is null)
                {
                    waitReason = selected?.Reason ?? "Model route unavailable.";
                    reasonCode = selected?.Rule == SelectionRules.AccountQuota ? SelectionRules.AccountQuota : null;
                }
                continue;
            }
            if (!ReviewCheckoutReadPolicy.Allows(command, selected.Route.CliType, capabilities))
            {
                waitReason ??= $"Host lacks {ReviewCapabilities.CodexCheckoutRead}.";
                continue;
            }
            commands.Add(command with { FileName = selected.Route.CliType, CliType = selected.Route.CliType,
                Model = selected.Route.Model, ThinkingLevel = selected.Route.ThinkingLevel, ModelSelection = selected });
        }
        return waitReason is not null ? (null, waitReason, reasonCode)
            : (subject with { Plan = subject.Plan with { Commands = commands } }, null, null);
    }

    private static async Task ApplyModelRouteAssignmentMigrationAsync(SqliteConnection connection, CancellationToken ct)
    {
        await EnsureColumnAsync(connection, "runs", "route_origin_json", "TEXT", ct);
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS model_route_assignments(
                attempt_id TEXT NOT NULL,
                task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
                selection_id TEXT NOT NULL,
                assignment_json TEXT NOT NULL,
                review_aspect TEXT,
                provider_failure INTEGER,
                PRIMARY KEY(attempt_id, selection_id)
            );
            CREATE INDEX IF NOT EXISTS ix_model_route_assignments_pending
                ON model_route_assignments(attempt_id) WHERE provider_failure IS NOT NULL;
            """, ct);
        await EnsureColumnAsync(connection, "model_route_assignments", "publish_after", "TEXT", ct);
        await EnsureColumnAsync(connection, "model_route_assignments", "cause", "TEXT", ct);
    }

    private static async Task StoreModelRouteAssignmentsAsync(SqliteConnection connection, SqliteTransaction transaction,
        string taskId, string attemptId, string executorId, string host,
        IEnumerable<(SelectionResult? Selection, string? StepId, string? Aspect)> routes, CancellationToken ct)
    {
        var issued = routes.Where(route => route.Selection is { ShouldLaunch: true, LedgerId: not null, DecisionId: not null }).ToArray();
        if (issued.Length == 0) return;
        string project, key;
        await using (var command = Command(connection, """
            SELECT p.name, t.task_key FROM tasks t JOIN projects p ON p.id = t.project_id WHERE t.id = $task;
            """, transaction, ("$task", taskId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Claim task is missing.");
            project = reader.GetString(0);
            key = reader.GetString(1);
        }
        foreach (var (selection, step, aspect) in issued)
        {
            var assignment = new ModelRouteAssignment(selection!.LedgerId!, selection.DecisionId!, attemptId,
                executorId, host, project, key, step, selection.Route);
            await ExecuteAsync(connection, """
                INSERT INTO model_route_assignments(attempt_id, task_id, selection_id, assignment_json, review_aspect)
                VALUES ($attempt, $task, $selection, $json, $aspect);
                """, ct, transaction, ("$attempt", attemptId), ("$task", taskId), ("$selection", assignment.SelectionId),
                ("$json", JsonSerializer.Serialize(assignment)), ("$aspect", aspect));
        }
    }

    private static async Task CompleteModelRouteAssignmentsAsync(SqliteConnection connection, SqliteTransaction transaction,
        string attemptId, Func<ModelRouteAssignment, string?, string?> classifyCause, CancellationToken ct)
    {
        var reports = new List<(string SelectionId, string? Cause)>();
        await using (var command = Command(connection, """
            SELECT selection_id, assignment_json, review_aspect FROM model_route_assignments
             WHERE attempt_id = $attempt AND provider_failure IS NULL;
            """, transaction, ("$attempt", attemptId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var assignment = JsonSerializer.Deserialize<ModelRouteAssignment>(reader.GetString(1))!;
                reports.Add((reader.GetString(0), classifyCause(assignment, reader.IsDBNull(2) ? null : reader.GetString(2))));
            }

        foreach (var (selection, cause) in reports)
        {
            if (cause is null)
                await RemoveModelRouteAssignmentAsync(connection, transaction, attemptId, selection, ct);
            else
                await ExecuteAsync(connection, """
                    UPDATE model_route_assignments SET provider_failure = $failure, cause = $cause
                     WHERE attempt_id = $attempt AND selection_id = $selection;
                    """, ct, transaction, ("$attempt", attemptId), ("$selection", selection), ("$failure", ProviderOutagePolicy.IsOutage(cause)), ("$cause", cause));
        }
    }

    private static Task RemoveModelRouteAssignmentAsync(SqliteConnection connection, SqliteTransaction transaction,
        string attemptId, string selectionId, CancellationToken ct) => ExecuteAsync(connection, """
            DELETE FROM model_route_assignments WHERE attempt_id = $attempt AND selection_id = $selection;
            """, ct, transaction, ("$attempt", attemptId), ("$selection", selectionId));

    private readonly SemaphoreSlim _modelRoutePublishGate = new(1);
    private static readonly TimeSpan RejectedRouteReceiptRetry = TimeSpan.FromMinutes(15);

    internal async Task PublishPendingModelRouteExecutionsAsync(string? attemptId, CancellationToken ct)
    {
        if (_selectionPoster is null || !AuthorityReady || !await _modelRoutePublishGate.WaitAsync(0, ct)) return;
        try
        {
            var reports = new List<ModelRouteExecutionReport>();
            await using (var connection = await OpenReadyAsync(ct))
            await using (var command = Command(connection, """
                SELECT assignment_json, provider_failure, cause FROM model_route_assignments
                 WHERE provider_failure IS NOT NULL AND ($attempt IS NULL OR attempt_id = $attempt)
                   AND (publish_after IS NULL OR publish_after <= $now)
                 ORDER BY rowid LIMIT 16;
                """, ("$attempt", attemptId), ("$now", Iso(UtcNow))))
            await using (var reader = await command.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    reports.Add(new(JsonSerializer.Deserialize<ModelRouteAssignment>(reader.GetString(0))!, reader.GetBoolean(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2)));

            foreach (var report in reports)
            {
                var result = await _selectionPoster.PostExecutionAsync(report, ct);
                if (result == ModelSelectionPublishResult.Unavailable) return;

                var assignment = report.Assignment;
                if (result == ModelSelectionPublishResult.Delivered)
                    await InWriteTransactionAsync((connection, transaction) => RemoveModelRouteAssignmentAsync(
                        connection, transaction, assignment.AttemptId, assignment.SelectionId, ct), ct);
                else
                    await InWriteTransactionAsync((connection, transaction) => ExecuteAsync(connection, """
                        UPDATE model_route_assignments SET publish_after = $after
                         WHERE attempt_id = $attempt AND selection_id = $selection;
                        """, ct, transaction, ("$after", Iso(UtcNow.Add(RejectedRouteReceiptRetry))),
                        ("$attempt", assignment.AttemptId), ("$selection", assignment.SelectionId)), ct);
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is (SqliteException or IOException))
        {
            _logger?.LogWarning("Could not drain model route execution receipts ({ErrorType})", error.GetType().Name);
        }
        finally { _modelRoutePublishGate.Release(); }
    }
}

internal sealed class ModelRouteExecutionPublisher(TaskServerStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            await store.PublishPendingModelRouteExecutionsAsync(null, stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
