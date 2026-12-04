using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

internal sealed partial class ModelCallStore
{
    private const long ClockToleranceMs = 30_000;
    private const long MaxUtcMs = 253402300799999;
    // Keep live fence groups distinct from the bounded export's run ordinals.
    private const int LiveRunOffset = 100_000;
    private const int ReviewRunOffset = 1_500_000_000;

    internal static void Validate(CodexCallBatch batch)
    {
        if (batch is not { Version: CodexCallBatch.CurrentVersion, Launch: { } launch, Progress: { } progress }
            || !IsHash(launch.StreamId) || !IsReference(launch.ProjectId) || !IsReference(launch.RunId)
            || !IsReference(launch.LeaseId) || !IsReference(launch.InstanceId) || !IsReference(launch.HostId)
            || launch.Fence is < 1 or >= ReviewRunOffset - LiveRunOffset
            || launch.ReviewStepId is not null && (!IsReference(launch.ReviewStepId)
                || launch.ConflictResolution)
            || launch.ReviewDeliverySha is not null && (launch.ReviewStepId is null
                || !Matches(launch.ReviewDeliverySha, "[0-9a-f]{40}|[0-9a-f]{64}"))
            || launch.StartedAtMs is < 0 or > MaxUtcMs
            || launch.CliVersion is not null && !Matches(launch.CliVersion, "[0-9]{1,4}\\.[0-9]{1,4}\\.[0-9]{1,4}(?:-[a-z0-9.]{1,20})?")
            || launch.CgroupRef is not null && !IsHash(launch.CgroupRef)
            || progress.ObservedAtMs < launch.StartedAtMs || progress.ObservedAtMs > MaxUtcMs
            || progress.LastSourceAtMs < launch.StartedAtMs || progress.LastSourceAtMs > progress.ObservedAtMs + ClockToleranceMs
            || progress.RejectedFrames is < 0 or > int.MaxValue
            || (progress.GapFromMs is null) != (progress.GapUntilMs is null)
            || progress.GapFromMs < launch.StartedAtMs || progress.GapUntilMs < progress.GapFromMs
            || progress.GapUntilMs > progress.ObservedAtMs + ClockToleranceMs
            || progress.State is not ("open" or "closed" or "interrupted")
            || batch.Events is not { Count: <= CodexCallBatch.MaxEvents })
            throw new ArgumentException("The Codex batch contains an invalid manifest or coverage record.");

        long? previous = null;
        foreach (var call in batch.Events)
        {
            if (call is null || call.Sequence is < 1 or > int.MaxValue
                || previous.HasValue && call.Sequence != previous + 1
                || !IsHash(call.EventKey) || !IsHash(call.SessionRef)
                || call.ResponseAlias is not null && (!IsHash(call.ResponseAlias) || call.ResponseAlias != call.EventKey)
                || call.HappenedAtMs < launch.StartedAtMs || call.HappenedAtMs > progress.ObservedAtMs + ClockToleranceMs
                || call.Model is not null && !Matches(call.Model, "gpt-[a-z0-9][a-z0-9.-]*")
                || call.ReasoningLevel is not (null or "none" or "minimal" or "low" or "medium" or "high" or "xhigh")
                || (call.Kind, call.ClassificationReason) is not (("work", "work-item") or ("wait", "wait-operation")
                    or ("status", "repeated-status") or ("unknown", "ambiguous"))
                || new[] { call.PromptTokens, call.CachedInput, call.Output, call.Reasoning }.Any(n => n is < 0 or > 100_000_000)
                || call.CachedInput > call.PromptTokens || call.Reasoning > call.Output
                || !ValidPricingFacts(call.ServiceTier, call.PricingFacts, call.HappenedAtMs, call.PromptTokens, call.CachedInput))
                throw new ArgumentException("The Codex batch contains an invalid response record.");
            previous = call.Sequence;
        }
    }

    private static bool IsReference(string? value) => value is { Length: > 0 and <= 160 }
        && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':');

    private static string Digest<T>(T value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public async Task<CodexCallAck> IngestCodexAsync(CodexCallAuthority authority, CodexCallBatch batch, CancellationToken ct)
    {
        var launch = batch.Launch;
        var progress = batch.Progress;
        var project = authority.Project;
        var received = clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (launch.HostId != authority.HostId || launch.StartedAtMs < authority.FromMs - ClockToleranceMs
            || launch.StartedAtMs > (authority.UntilMs ?? received) + ClockToleranceMs
            || progress.ObservedAtMs > received + ClockToleranceMs)
            throw new StudioAuthorizationException("model-call-launch-time-denied", "The capture is outside the recorded coding claim.");

        await writer.WaitAsync(ct);
        try
        {
            await using var connection = await OpenAsync(ct);
            using var transaction = connection.BeginTransaction();
            var cutoff = await ReadSealedBeforeAsync(connection, transaction, ct, project);
            if (authority.UntilMs is { } finished && finished + ClockToleranceMs < cutoff
                && progress.ObservedAtMs < cutoff && batch.Events.All(call => call.HappenedAtMs < cutoff))
                return new(launch.StreamId, batch.Events.LastOrDefault()?.Sequence ?? 0,
                    progress.ObservedAtMs, 0, batch.Events.Count, 0);
            var manifest = Digest(new { launch, authority.RunnerId, authority.HostId });
            SqliteCommand Write(string sql, params (string, object?)[] values)
                => Command(connection, transaction, sql, [("$stream", launch.StreamId), .. values]);

            long sealedThrough = 0;
            if (launch.StartedAtMs < cutoff)
            {
                await using var sealedStream = Write("""
                    SELECT manifest_hash, through_sequence FROM model_call_stream_seal WHERE id = $stream;
                    """);
                await using var saved = await sealedStream.ExecuteReaderAsync(ct);
                if (await saved.ReadAsync(ct))
                {
                    if (saved.GetString(0) != manifest)
                        throw LiveConflict("The capture stream already has a different launch manifest.");
                    sealedThrough = saved.GetInt64(1);
                }
            }

            await using (var register = Write("""
                INSERT INTO codex_call_stream (id, workspace_id, project_id, run_id, host_id, runner_id,
                    manifest_hash, cli_version, cgroup_ref, started_ms, received_ms, through_sequence)
                VALUES ($stream, $workspace, $project, $run, $host, $runner, $manifest, $version, $cgroup, $start, $now, $sealed)
                ON CONFLICT (id) DO NOTHING;
                INSERT INTO model_call_import (workspace_id, project_id, fingerprint, first_received_ms, actor_id)
                VALUES ($workspace, $project, $stream, $now, $runner) ON CONFLICT DO NOTHING;
                """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId), ("$run", launch.RunId),
                ("$host", authority.HostId), ("$runner", authority.RunnerId), ("$manifest", manifest),
                ("$version", launch.CliVersion), ("$cgroup", launch.CgroupRef), ("$start", launch.StartedAtMs), ("$now", received), ("$sealed", sealedThrough)))
                await register.ExecuteNonQueryAsync(ct);

            long through;
            await using (var lookup = Write("""
                SELECT through_sequence FROM codex_call_stream WHERE id = $stream AND manifest_hash = $manifest;
                """, ("$manifest", manifest)))
            {
                if (await lookup.ExecuteScalarAsync(ct) is not long saved)
                    throw LiveConflict("The capture stream already has a different launch manifest.");
                through = saved;
            }

            var run = LiveRunOffset + (int)launch.Fence;
            if (launch.ReviewStepId is not null)
            {
                await using var reviewRun = Write("""
                    INSERT INTO model_call_review_run(number, attempt_id)
                    VALUES ((SELECT number + 1 FROM model_call_review_run_watermark WHERE singleton = 1), $attempt)
                    ON CONFLICT(attempt_id) DO NOTHING;
                    UPDATE model_call_review_run_watermark SET number = MAX(number,
                        (SELECT number FROM model_call_review_run WHERE attempt_id = $attempt)) WHERE singleton = 1;
                    SELECT number FROM model_call_review_run WHERE attempt_id = $attempt;
                    """, ("$attempt", launch.RunId));
                run = checked(ReviewRunOffset + Convert.ToInt32(await reviewRun.ExecuteScalarAsync(ct)));
            }

            if (authority.Provenance is { } provenance)
            {
                await using var bind = Write("""
                    INSERT INTO model_call_provenance(stream_id, provenance_json)
                    VALUES ($stream, $provenance) ON CONFLICT(stream_id) DO NOTHING;
                    """, ("$provenance", JsonSerializer.Serialize(provenance)));
                await bind.ExecuteNonQueryAsync(ct);
            }

            int inserted = 0, duplicate = 0, quarantined = 0, newQuarantined = 0;
            using var insert = new ImportCommands(connection, transaction, project, launch.StreamId, received);
            foreach (var call in batch.Events)
            {
                ct.ThrowIfCancellationRequested();
                var eventHash = Digest(call);
                if (call.Sequence <= sealedThrough && call.HappenedAtMs < cutoff)
                {
                    duplicate++;
                    continue;
                }
                if (call.Sequence <= through)
                {
                    await using var old = Write("""
                        SELECT disposition FROM codex_call_delivery
                         WHERE stream_id = $stream AND sequence = $seq AND event_hash = $hash;
                        """, ("$seq", call.Sequence), ("$hash", eventHash));
                    var disposition = await old.ExecuteScalarAsync(ct) as string;
                    if (disposition is null)
                    {
                        await using var conflict = Write("""
                            INSERT INTO codex_call_conflict (stream_id, sequence, event_hash)
                            VALUES ($stream, $seq, $hash) ON CONFLICT DO NOTHING;
                            """, ("$seq", call.Sequence), ("$hash", eventHash));
                        newQuarantined += await conflict.ExecuteNonQueryAsync(ct);
                    }
                    if (disposition is null or "quarantined") quarantined++;
                    else duplicate++;
                    continue;
                }
                if (call.Sequence != through + 1)
                    throw LiveConflict("A capture batch must continue the committed sequence.");

                var result = call.HappenedAtMs < cutoff ? "expired"
                    : call.HappenedAtMs > (authority.UntilMs ?? received) + ClockToleranceMs ? "quarantined"
                    : await AddLiveCallAsync(connection, transaction, authority, launch, run, call, insert, ct);
                if (result == "inserted") inserted++;
                else if (result is "duplicate" or "expired") duplicate++;
                else { quarantined++; newQuarantined++; }
                await using var delivery = Write("""
                    INSERT INTO codex_call_delivery (stream_id, sequence, event_hash, disposition)
                    VALUES ($stream, $seq, $hash, $result);
                    """, ("$seq", call.Sequence), ("$hash", eventHash), ("$result", result));
                await delivery.ExecuteNonQueryAsync(ct);
                through = call.Sequence;
            }

            // Intermediate outbox pages can share the final page's observation time.
            await using (var advance = Write("""
                UPDATE codex_call_stream SET through_sequence = $through, quarantined = quarantined + $quarantined
                 WHERE id = $stream;
                UPDATE codex_call_stream SET
                    received_ms = CASE WHEN observed_ms < $observed OR state != $state THEN $now ELSE received_ms END,
                    observed_ms = $observed, last_source_ms = $last,
                    rejected_frames = MAX(rejected_frames, $rejected),
                    gap_from_ms = $gapFrom, gap_until_ms = $gapUntil, state = $state
                 WHERE id = $stream AND (
                    (state = 'open' AND observed_ms <= $observed)
                    OR ($state != 'open' AND observed_ms < $observed)
                 );
                """, ("$through", through), ("$quarantined", newQuarantined), ("$now", received),
                ("$observed", progress.ObservedAtMs), ("$last", progress.LastSourceAtMs), ("$rejected", progress.RejectedFrames),
                ("$gapFrom", progress.GapFromMs), ("$gapUntil", progress.GapUntilMs), ("$state", progress.State)))
                await advance.ExecuteNonQueryAsync(ct);

            transaction.Commit();
            return new(launch.StreamId, through, progress.ObservedAtMs, inserted, duplicate, quarantined);
        }
        finally { writer.Release(); }
    }

    private async Task<string> AddLiveCallAsync(SqliteConnection connection, SqliteTransaction transaction,
        CodexCallAuthority authority, CodexCallLaunch launch, int run, CodexCallEvent call, ImportCommands write, CancellationToken ct)
    {
        var project = authority.Project;
        var id = LiveId(project, call.EventKey);
        var counters = new { call.HappenedAtMs, call.PromptTokens, call.CachedInput, call.Output, call.Reasoning };
        var usageHash = call.ServiceTier is null && EncodeFacts(call.PricingFacts) is null
            ? Digest(counters)
            : Digest(new { counters, call.ServiceTier, facts = EncodeFacts(call.PricingFacts) });
        await using (var existing = Command(connection, transaction, """
            SELECT c.task_id, live.usage_hash
              FROM codex_live_call live JOIN model_call c ON c.id = live.call_id WHERE live.call_id = $id;
            """, ("$id", id)))
        await using (var row = await existing.ExecuteReaderAsync(ct))
        {
            if (await row.ReadAsync(ct))
                return row.GetString(0) == authority.TaskId && row.GetString(1) == usageHash ? "duplicate" : "quarantined";
        }

        if (await IsSealedAliasAsync(connection, transaction, project, call.ResponseAlias, ct))
            return "expired";
        string? historical = null;
        if (call.ResponseAlias is not null)
        {
            await using var lookup = Command(connection, transaction, """
                SELECT c.id, c.task_id FROM model_call_alias a JOIN model_call c ON c.id = a.call_id
                 WHERE a.workspace_id = $workspace AND a.project_id = $project AND a.provider = 'openai'
                   AND a.response_alias = $alias;
                """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId), ("$alias", call.ResponseAlias));
            await using var row = await lookup.ExecuteReaderAsync(ct);
            if (await row.ReadAsync(ct))
            {
                if (row.GetString(1) != authority.TaskId) return "quarantined";
                historical = row.GetString(0);
            }
        }

        var usage = new HistoricalModelCall(authority.Card, run, (int)call.Sequence,
            call.HappenedAtMs, 1, call.Kind, call.Model, call.ReasoningLevel,
            call.PromptTokens, call.CachedInput, call.Output, call.Reasoning,
            ServiceTier: call.ServiceTier, PricingFacts: call.PricingFacts);
        write.Bind(id, authority.TaskId, usage);
        await write.Insert.ExecuteNonQueryAsync(ct);
        write.BindPrice(ResolvePrice(usage));
        await write.Revise.ExecuteNonQueryAsync(ct);
        await using var source = Command(connection, transaction, """
            INSERT INTO codex_live_call (call_id, stream_id, fence, session_ref, classification_reason, usage_hash,
                response_alias, historical_id)
            VALUES ($id, $stream, $fence, $session, $reason, $hash, $alias, $historical);
            """, ("$id", id), ("$stream", launch.StreamId), ("$fence", launch.Fence), ("$session", call.SessionRef),
            ("$reason", call.ClassificationReason), ("$hash", usageHash), ("$alias", call.ResponseAlias), ("$historical", historical));
        await source.ExecuteNonQueryAsync(ct);
        return "inserted";
    }

    private static string LiveId(ProjectDto project, string key)
        => "mc_" + Digest(new[] { "codex-live-v1", project.WorkspaceId, project.ProjectId, key });

    private static async Task LinkHistoricalAliasAsync(SqliteConnection connection, SqliteTransaction transaction,
        ProjectDto project, string alias, string historicalId, string taskId, CancellationToken ct)
    {
        var liveId = LiveId(project, alias);
        await using var lookup = Command(connection, transaction, """
            SELECT c.task_id FROM codex_live_call live JOIN model_call c ON c.id = live.call_id
             WHERE live.call_id = $id AND live.response_alias = $alias;
            """, ("$id", liveId), ("$alias", alias));
        if (await lookup.ExecuteScalarAsync(ct) is not string liveTask) return;
        if (liveTask != taskId) throw Conflict("Response alias already identifies a different live call.");
        await using var link = Command(connection, transaction, """
            UPDATE codex_live_call SET historical_id = $historical WHERE call_id = $id;
            """, ("$historical", historicalId), ("$id", liveId));
        await link.ExecuteNonQueryAsync(ct);
    }

    private static TaskServerConflictException LiveConflict(string message) => new("model-call-stream-conflict", message);

    public async Task<IReadOnlyList<CodexCaptureCoverage>> ReadCoverageAsync(
        ProjectDto project, long fromMs, long untilMs, CancellationToken ct)
    {
        await readers.WaitAsync(ct);
        try
        {
            await using var connection = await OpenReadAsync(ct);
            if (connection is null) return [];
            await using var command = Command(connection, null, """
                SELECT host_id, runner_id, run_id, id, started_ms, received_ms, through_sequence, quarantined,
                       observed_ms, last_source_ms, rejected_frames, gap_from_ms, gap_until_ms, state
                  FROM codex_call_stream
                 WHERE workspace_id = $workspace AND project_id = $project AND started_ms < $until
                   AND (observed_ms >= $from OR state = 'open')
                 ORDER BY started_ms DESC, id LIMIT 500;
                """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId), ("$from", fromMs), ("$until", untilMs));
            var result = new List<CodexCaptureCoverage>();
            await using var row = await command.ExecuteReaderAsync(ct);
            while (await row.ReadAsync(ct))
                result.Add(new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetInt64(4),
                    row.GetInt64(5), row.GetInt64(6), row.GetInt64(7),
                    new(row.GetInt64(8), Long(row, 9), row.GetInt64(10), Long(row, 11), Long(row, 12), row.GetString(13))));
            return result;
        }
        finally { readers.Release(); }
    }
}
