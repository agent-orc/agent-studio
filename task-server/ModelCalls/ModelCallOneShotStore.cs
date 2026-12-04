using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

internal sealed partial class ModelCallStore
{
    internal const string SharedOneShotCard = "PROJECT-SHARED";
    private const int OneShotRun = int.MaxValue;

    internal static void ValidateOneShot(OneShotLedgerDelivery delivery)
    {
        static bool Counter(long? value) => value is null or (>= 0 and <= 100_000_000);
        static bool Model(string? value) => value is null || Matches(value, "[a-zA-Z0-9][a-zA-Z0-9._:-]*");

        if (!IsReference(delivery.RunnerId) || !IsReference(delivery.InstanceId) ||
            !Matches(delivery.JobId, "osj_[0-9a-f]{32}") || !Matches(delivery.ClaimToken, "[0-9a-f]{32}") ||
            delivery.FinishedAtMs is < 0 or > 253402300799999 ||
            delivery.Outcome is not ("completed" or "failed" or "cancelled" or "interrupted") ||
            delivery.Responses is not { Count: <= 200 } ||
            !delivery.ProcessStarted && (delivery.Responses.Count > 0 || delivery.TurnUsage is not null) ||
            delivery.TurnUsage is { } turn && (!Counter(turn.PromptTokens) || !Counter(turn.FreshInput) ||
                !Counter(turn.CachedInput) || !Counter(turn.CacheWrite) || !Counter(turn.Output) ||
                !Counter(turn.Reasoning) || turn.CachedInput > turn.PromptTokens ||
                turn.Reasoning > turn.Output || !Model(turn.Model)))
            throw new ArgumentException("The one-shot usage envelope is invalid.");

        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var response in delivery.Responses)
        {
            if (response is null || !IsHash(response.Alias) || !aliases.Add(response.Alias) || !Model(response.Model) ||
                !Counter(response.FreshInput) || !Counter(response.CachedInput) || !Counter(response.CacheWrite) ||
                !Counter(response.Output) || !Counter(response.Reasoning) || response.Reasoning > response.Output ||
                !ValidPricingFacts(response.ServiceTier, null, delivery.FinishedAtMs, null, null) ||
                response.CacheWritePolicy is not (null or "5m" or "1h"))
                throw new ArgumentException("The one-shot response evidence is invalid.");
        }
    }

    internal async Task<OneShotLedgerAck> IngestOneShotAsync(OneShotCallAuthority authority,
        OneShotLedgerDelivery delivery, CancellationToken ct)
    {
        var received = clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (delivery.FinishedAtMs < authority.ClaimedAtMs - ClockToleranceMs ||
            delivery.FinishedAtMs > Math.Min(received, authority.DeadlineMs) + ClockToleranceMs)
            throw new StudioAuthorizationException("one-shot-capture-time-denied",
                "The usage observation is outside the recorded one-shot claim.");
        if (authority.Source.Cli != "claude" && delivery.Responses.Count != 0)
            throw new ArgumentException("This CLI supplies one-shot turn coverage.");

        var id = Digest(new[] { "one-shot-execution-v1", delivery.JobId,
            TaskServerStore.OneShotTokenHash(delivery.ClaimToken) });
        var hash = Digest(new { delivery.FinishedAtMs, delivery.Outcome, delivery.ProcessStarted,
            delivery.TurnUsage, delivery.Responses });

        await writer.WaitAsync(ct);
        try
        {
            await using var connection = await OpenAsync(ct);
            using var transaction = connection.BeginTransaction();
            await using (var lookup = Command(connection, transaction,
                "SELECT delivery_hash FROM one_shot_execution WHERE id = $id;", ("$id", id)))
            {
                if (await lookup.ExecuteScalarAsync(ct) is string saved)
                {
                    if (saved == hash) return new("replayed");
                    await QuarantineAsync(hash);
                    transaction.Commit();
                    return new("quarantined");
                }
            }

            var source = authority.Source with { Outcome = delivery.Outcome };
            var granularity = delivery.TurnUsage is not null ? "turn"
                : delivery.Outcome == "interrupted" ? "usage-gap"
                : delivery.Responses.Count > 0 ? "response-only"
                : delivery.ProcessStarted ? "usage-gap" : "no-process";
            await using (var execution = Command(connection, transaction, """
                INSERT INTO one_shot_execution
                    (id, workspace_id, project_id, task_id, card, creation_id, finished_ms,
                     source_json, delivery_hash, granularity, turn_usage_json, observed_responses)
                VALUES ($id, $workspace, $project, $task, $card, $creation, $at,
                        $source, $hash, $granularity, $usage, 0);
                """, ("$id", id), ("$workspace", authority.Workspace), ("$project", authority.Project),
                ("$task", authority.Task), ("$card", authority.Card), ("$creation", source.CreationId),
                ("$at", delivery.FinishedAtMs), ("$source", JsonSerializer.Serialize(source)), ("$hash", hash),
                ("$granularity", granularity),
                ("$usage", delivery.TurnUsage is null ? null : JsonSerializer.Serialize(delivery.TurnUsage))))
                await execution.ExecuteNonQueryAsync(ct);

            var scope = OneShotScope(authority.Workspace, authority.Project);
            await using (var import = Command(connection, transaction, """
                INSERT INTO model_call_import (workspace_id, project_id, fingerprint, first_received_ms, actor_id)
                VALUES ($workspace, $project, $id, $received, $actor);
                """, ("$workspace", authority.Workspace), ("$project", authority.Project), ("$id", id),
                ("$received", received), ("$actor", authority.Source.Actor)))
                await import.ExecuteNonQueryAsync(ct);

            var ordinal = 0;
            using var insert = new ImportCommands(connection, transaction, scope, id, received);
            foreach (var response in delivery.Responses)
            {
                // Anthropic message IDs identify individual provider responses. A second
                // observation of one message keeps the response under its first owning scope.
                var callId = "mc_" + Digest(new[] { "one-shot-anthropic-v1", authority.Workspace, response.Alias });
                var responseHash = Digest(response);
                await using (var existing = Command(connection, transaction,
                    "SELECT response_hash FROM one_shot_call_source WHERE call_id = $call;", ("$call", callId)))
                {
                    if (await existing.ExecuteScalarAsync(ct) is string saved)
                    {
                        if (saved != responseHash) await QuarantineAsync(responseHash);
                        continue;
                    }
                }

                var write = response.CacheWrite;
                var prompt = response.FreshInput + response.CachedInput + write;
                var facts = write is > 0 ? new ModelCallPricingFacts(
                    CacheWrite: new ModelCallCacheWrite(write.Value, response.CacheWritePolicy, "disjoint")) : null;
                var call = new HistoricalModelCall(authority.Card ?? SharedOneShotCard, OneShotRun, ++ordinal,
                    delivery.FinishedAtMs, 1, "unknown", response.Model, source.RequestedThinkingLevel,
                    prompt, response.CachedInput, response.Output, response.Reasoning, ServiceTier: response.ServiceTier,
                    PricingFacts: facts);
                insert.Bind(callId, authority.Task ?? "", call);
                await insert.Insert.ExecuteNonQueryAsync(ct);
                insert.BindPrice(ResolvePrice(call));
                await insert.Revise.ExecuteNonQueryAsync(ct);
                await using var save = Command(connection, transaction, """
                    INSERT INTO one_shot_call_source(call_id, execution_id, response_hash) VALUES ($call, $id, $hash);
                    UPDATE model_call_revision SET fresh_input = $fresh WHERE call_id = $call AND revision = 1;
                    """, ("$call", callId), ("$id", id), ("$hash", responseHash), ("$fresh", response.FreshInput));
                await save.ExecuteNonQueryAsync(ct);
            }
            await using (var count = Command(connection, transaction,
                "UPDATE one_shot_execution SET observed_responses = $count WHERE id = $id;",
                ("$count", ordinal), ("$id", id)))
                await count.ExecuteNonQueryAsync(ct);
            transaction.Commit();
            return new("committed");

            async Task QuarantineAsync(string evidenceHash)
            {
                await using var conflict = Command(connection, transaction, """
                    INSERT INTO one_shot_call_conflict(execution_id, delivery_hash)
                    VALUES ($id, $hash) ON CONFLICT DO NOTHING;
                    """, ("$id", id), ("$hash", evidenceHash));
                await conflict.ExecuteNonQueryAsync(ct);
            }
        }
        finally { writer.Release(); }
    }

    internal static ProjectDto OneShotScope(string workspace, string project) =>
        new(project, workspace, "", "", 0, default, default);

    internal async Task ReconcileOneShotCreationsAsync(ProjectDto project, TaskServerStore tasks,
        CancellationToken ct, long from = 0, long until = 253402300799999, string? call = null)
    {
        var correlations = new List<string>();
        await readers.WaitAsync(ct);
        try
        {
            await using var connection = await OpenReadAsync(ct);
            if (connection is null) return;
            await using var pending = Command(connection, null, """
                SELECT DISTINCT e.creation_id FROM one_shot_execution e
                 WHERE e.workspace_id = $workspace AND e.project_id = $project
                   AND e.task_id IS NULL AND e.creation_id IS NOT NULL AND e.finished_ms >= $from AND e.finished_ms < $until
                   AND ($call IS NULL OR e.id = (SELECT execution_id FROM one_shot_call_source WHERE call_id = $call));
                """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId),
                ("$from", from), ("$until", until), ("$call", call));
            await using var rows = await pending.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct)) correlations.Add(rows.GetString(0));
        }
        finally { readers.Release(); }

        if (correlations.Count == 0) return;
        var links = await tasks.ReadOneShotCreationLinksAsync(project.ProjectId, correlations, ct);
        if (links.Count == 0) return;
        await writer.WaitAsync(ct);
        try
        {
            await using var connection = await OpenAsync(ct);
            using var transaction = connection.BeginTransaction();
            foreach (var link in links)
            {
                await using var update = Command(connection, transaction, """
                    UPDATE model_call SET task_id = $task, card = $card
                     WHERE workspace_id = $workspace AND project_id = $project AND fingerprint IN (
                        SELECT id FROM one_shot_execution WHERE workspace_id = $workspace AND project_id = $project
                          AND creation_id = $creation AND task_id IS NULL);
                    UPDATE one_shot_execution SET task_id = $task, card = $card
                     WHERE workspace_id = $workspace AND project_id = $project AND creation_id = $creation AND task_id IS NULL;
                    """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId),
                    ("$creation", link.CreationId), ("$task", link.TaskId), ("$card", link.Card));
                await update.ExecuteNonQueryAsync(ct);
            }
            transaction.Commit();
        }
        finally { writer.Release(); }
    }

    internal async Task<IReadOnlyList<OneShotCoverageRow>> ReadOneShotCoverageAsync(ProjectDto project, long from,
        long until, string? card, CancellationToken ct)
    {
        await readers.WaitAsync(ct);
        try
        {
            var results = new List<OneShotCoverageRow>();
            await using var connection = await OpenReadAsync(ct);
            if (connection is null) return results;
            await using var query = Command(connection, null, """
                SELECT id, task_id, card, finished_ms, source_json, granularity, turn_usage_json, observed_responses,
                       (SELECT COUNT(*) FROM one_shot_call_conflict WHERE execution_id = e.id)
                  FROM one_shot_execution e WHERE workspace_id = $workspace AND project_id = $project
                   AND finished_ms >= $from AND finished_ms < $until AND ($card IS NULL OR COALESCE(card, $shared) = $card)
                 ORDER BY finished_ms DESC, id LIMIT 500;
                """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId),
                ("$from", from), ("$until", until), ("$card", card), ("$shared", SharedOneShotCard));
            await using var rows = await query.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
                results.Add(new(rows.GetString(0), String(rows, 1), String(rows, 2), rows.GetInt64(3),
                    JsonSerializer.Deserialize<OneShotCallSource>(rows.GetString(4))!, rows.GetString(5),
                    String(rows, 6) is { } usage ? JsonSerializer.Deserialize<OneShotTurnCoverage>(usage) : null,
                    rows.GetInt32(7), rows.GetInt32(8)));
            return results;
        }
        finally { readers.Release(); }
    }
}
