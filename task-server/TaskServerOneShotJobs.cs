using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private static async Task ApplyOneShotJobMigrationAsync(SqliteConnection connection, CancellationToken ct)
        => await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS one_shot_jobs(
                id TEXT PRIMARY KEY, request_json TEXT NOT NULL, status TEXT NOT NULL,
                capability TEXT NOT NULL, created_at TEXT NOT NULL, expires_at TEXT NOT NULL,
                runner_id TEXT, claim_instance_id TEXT, claim_token TEXT, claim_expires_at TEXT,
                text TEXT, error TEXT, usage_json TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_one_shot_jobs_pending
                ON one_shot_jobs(status, created_at);
            CREATE TABLE IF NOT EXISTS one_shot_model_demands(
                cli TEXT NOT NULL, model TEXT NOT NULL, observed_at TEXT NOT NULL,
                PRIMARY KEY(cli, model)
            );
            """ + OneShotLedgerTables, ct);

    public async Task<OneShotJobDto> CreateOneShotJobAsync(OneShotJobRequest request, CancellationToken ct,
        string actor = "service", bool relayUsage = false)
    {
        RequireWritable();
        var promptBytes = Encoding.UTF8.GetByteCount(request.Prompt ?? string.Empty);
        var images = request.Images ?? [];
        if (request.Cli is not ("claude" or "codex") || string.IsNullOrWhiteSpace(request.Model)
            || request.Model.Length > 100
            || promptBytes is < 1 or > 220_000 || request.TimeoutSeconds is < 1 or > 300
            || request.MaxOutputBytes is < 1 or > 65_536 || images.Count > 4
            || request.ClaudeMaxOutputTokens is < 1 or > 32_768
            || request.ClaudeMaxOutputTokens != null && request.Cli != "claude"
            || images.Sum(image => (long)(image.Base64?.Length ?? 0)) > 5_600_000
            || images.Any(image => image.MediaType is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif")
                || image.Base64 is null || image.Base64.Length > 5_600_000))
            throw new ArgumentException("One-shot job exceeds its bounded request envelope.");
        if (request.Ledger is { } context)
        {
            _ = CreationId(context.CreationId);
            if (context.Step is not { Length: > 0 and <= 100 }
                || context.CreationId is not null && (context.Project is null || context.Task is not null)
                || new[] { context.Project, context.Task, context.Workspace, context.Template, context.Consumer,
                    context.Actor, context.CardClass, context.CardMode }.Any(value => value is { Length: > 200 })
                || context.Invocation is { } invocation && !ModelCallStore.ValidInvocationContext(invocation))
                throw new ArgumentException("The one-shot ledger context is invalid.");
        }
        var capability = CapabilityProtocol.ModelAcceptance(request.Cli, request.Model);
        OneShotJobDto result = new(string.Empty, "waiting", capability,
            Error: $"waiting for a host with {capability}");
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            await ExecuteAsync(connection,
                "DELETE FROM one_shot_jobs WHERE expires_at < $cutoff;", ct, transaction,
                ("$cutoff", Iso(UtcNow.AddDays(-7))));
            await ExecuteAsync(connection, """
                DELETE FROM one_shot_call_context WHERE NOT EXISTS (
                    SELECT 1 FROM one_shot_jobs WHERE id = one_shot_call_context.job_id);
                DELETE FROM one_shot_call_claim WHERE expires_at < $now;
                DELETE FROM one_shot_model_demands WHERE observed_at < $cutoff;
                INSERT INTO one_shot_model_demands(cli, model, observed_at)
                VALUES ($cli, $model, $now)
                ON CONFLICT(cli, model) DO UPDATE SET observed_at = excluded.observed_at;
                """, ct, transaction, ("$cutoff", Iso(UtcNow.AddDays(-1))),
                ("$cli", request.Cli), ("$model", request.Model), ("$now", Iso(UtcNow)));
            await using var candidates = Command(connection, """
                SELECT r.id FROM runner_capabilities c JOIN runners r ON r.id = c.runner_id
                 WHERE c.capability_key = $capability AND c.advertised_status = 'ready'
                   AND c.health_state = 'healthy' AND c.fresh_until > $now
                   AND c.advertised_instance_id = r.instance_id AND r.status = 'active';
                """, transaction, ("$capability", capability), ("$now", Iso(UtcNow)));
            var available = false;
            await using (var reader = await candidates.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    if (await MeetsClaudeVersionFloorAsync(connection, transaction, reader.GetString(0),
                            request.Cli, request.Model, ct))
                    {
                        available = true;
                        break;
                    }
            if (!available) return;
            var id = $"osj_{Guid.NewGuid():N}";
            await ExecuteAsync(connection, """
                INSERT INTO one_shot_jobs(id, request_json, status, capability, created_at, expires_at)
                VALUES ($id, $request, 'pending', $capability, $now, $expires);
                """, ct, transaction, ("$id", id), ("$request", JsonSerializer.Serialize(request)),
                ("$capability", capability), ("$now", Iso(UtcNow)),
                ("$expires", Iso(UtcNow.AddSeconds(request.TimeoutSeconds + 30))));
            if (!relayUsage || request.Ledger?.Invocation is null)
                await RecordOneShotContextAsync(connection, transaction, id, request, actor, ct);
            result = new(id, "pending", capability);
        }, ct);
        return result;
    }

    public async Task<OneShotJobDto?> GetOneShotJobAsync(string id, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT status, capability, text, error, usage_json, expires_at, cause
              FROM one_shot_jobs WHERE id = $id;
            """, ("$id", id));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var status = reader.GetString(0);
        var error = reader.IsDBNull(3) ? null : reader.GetString(3);
        var cause = reader.IsDBNull(6) ? null : reader.GetString(6);
        if (status is "pending" or "claimed" && Parse(reader.GetString(5)) <= UtcNow)
        {
            status = "failed";
            error = "one-shot job timed out";
            // The runner reports a provider timeout itself. An expired job had no host or lost it.
            cause = ProviderCallCauses.Unknown;
        }
        return new(id, status, reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
            error, reader.IsDBNull(4) ? null : JsonSerializer.Deserialize<OneShotJobUsage>(reader.GetString(4)), cause);
    }

    // Both selection and the fenced update evaluate eligibility at their own timestamp.
    private const string OneShotRunnerEligible = """
        EXISTS (
            SELECT 1 FROM runners r
            JOIN runner_capabilities c ON c.runner_id = r.id AND c.capability_key = j.capability
            WHERE r.id = $runner AND r.instance_id = $instance AND r.status = 'active'
              AND c.advertised_instance_id = r.instance_id
              AND c.advertised_status = 'ready' AND c.health_state = 'healthy' AND c.fresh_until > $now
              AND (
                  NOT EXISTS (
                      SELECT 1 FROM runner_capabilities a
                      WHERE a.runner_id = r.id AND a.capability_key GLOB 'provider-auth:*'
                  )
                  OR EXISTS (
                      SELECT 1 FROM runner_capabilities a
                      WHERE a.runner_id = r.id
                        AND a.capability_key = 'provider-auth:' || json_extract(j.request_json, '$.Cli')
                        AND a.advertised_instance_id = r.instance_id
                        AND a.advertised_status = 'ready' AND a.health_state = 'healthy'
                        AND a.fresh_until > $now
                  )
              )
        )
        """;

    public async Task<OneShotJobWork?> ClaimOneShotJobAsync(OneShotJobClaimRequest request, CancellationToken ct,
        string principal = "local", bool relayUsage = false)
    {
        RequireWritable();
        if (string.IsNullOrWhiteSpace(request.InstanceId)) return null;
        OneShotJobWork? result = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            await using var command = Command(connection, $"""
                SELECT j.id, j.capability, j.request_json FROM one_shot_jobs j
                WHERE j.status IN ('pending', 'claimed') AND j.expires_at > $now
                  AND (j.status = 'pending' OR j.claim_expires_at <= $now)
                  AND {OneShotRunnerEligible}
                ORDER BY j.created_at;
                """, transaction, ("$runner", request.RunnerId), ("$now", Iso(UtcNow)),
                ("$instance", request.InstanceId));
            string? id = null, payload = null;
            await using (var reader = await command.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                {
                    var route = reader.GetString(1).Split(':', 3);
                    if (!await MeetsClaudeVersionFloorAsync(connection, transaction, request.RunnerId,
                            route[1], route[2], ct))
                        continue;
                    id = reader.GetString(0);
                    payload = reader.GetString(2);
                    break;
                }
            if (id is null || payload is null) return;
            var token = Guid.NewGuid().ToString("N");
            var jobRequest = JsonSerializer.Deserialize<OneShotJobRequest>(payload)!;
            var claimedAt = UtcNow;
            var claimed = await ExecuteAsync(connection, $"""
                UPDATE one_shot_jobs AS j SET status = 'claimed', runner_id = $runner,
                    claim_instance_id = $instance,
                    claim_token = $token, claim_expires_at = $claimExpires, error = NULL,
                    expires_at = $jobExpires
                WHERE j.id = $id AND j.status IN ('pending', 'claimed')
                  AND j.expires_at > $now
                  AND (j.status = 'pending' OR j.claim_expires_at <= $now)
                  AND {OneShotRunnerEligible};
                """, ct, transaction, ("$runner", request.RunnerId),
                ("$instance", request.InstanceId), ("$token", token),
                ("$claimExpires", Iso(claimedAt.AddSeconds(jobRequest.TimeoutSeconds + 20))),
                ("$jobExpires", Iso(claimedAt.AddSeconds(jobRequest.TimeoutSeconds + 30))),
                ("$now", Iso(claimedAt)), ("$id", id));
            if (claimed == 1)
            {
                var capture = await RecordOneShotClaimAsync(connection, transaction, id, token, request,
                    jobRequest, principal, claimedAt, ct);
                jobRequest = jobRequest with { Heavy = jobRequest.Heavy || SelectionConsumers.IsReview(jobRequest.Ledger?.Consumer) };
                result = new(id, token, relayUsage ? jobRequest : jobRequest with { Ledger = null }, capture);
            }
        }, ct);
        return result;
    }

    public async Task<bool> UpdateOneShotJobCapacityAsync(OneShotJobCapacityUpdate update, CancellationToken ct)
    {
        RequireWritable();
        if (string.IsNullOrWhiteSpace(update.InstanceId)) return false;
        var accepted = false;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var now = UtcNow;
            var payload = await ScalarAsync(connection, """
                SELECT j.request_json FROM one_shot_jobs j JOIN runners r ON r.id = j.runner_id
                WHERE j.id = $id AND j.runner_id = $runner AND j.claim_instance_id = $instance
                  AND r.instance_id = $instance AND r.status = 'active'
                  AND j.claim_token = $token AND j.status = 'claimed'
                  AND j.claim_expires_at > $now AND j.expires_at > $now;
                """, ct, transaction, ("$id", update.JobId), ("$runner", update.RunnerId),
                ("$instance", update.InstanceId), ("$token", update.ClaimToken), ("$now", Iso(now))) as string;
            if (payload is null) return;
            var request = JsonSerializer.Deserialize<OneShotJobRequest>(payload)!;
            if (!request.Heavy && !SelectionConsumers.IsReview(request.Ledger?.Consumer)) return;
            if (update.Reason is not null && !(request.Cli switch
                {
                    "codex" => update.Reason is "codex-sign-in-busy" or "codex-sign-in-required",
                    "claude" => update.Reason == "claude-parallel-cap",
                    _ => false,
                })) return;
            var deadline = now.AddSeconds(request.TimeoutSeconds + 20);
            await ExecuteAsync(connection, """
                UPDATE one_shot_jobs SET error = $reason, claim_expires_at = $claimExpires,
                    expires_at = $jobExpires WHERE id = $id;
                UPDATE one_shot_call_claim SET authority_json = json_set(authority_json, '$.DeadlineMs', $deadline),
                    expires_at = $ledgerExpires WHERE job_id = $id AND token_hash = $tokenHash;
                """, ct, transaction, ("$reason", update.Reason), ("$claimExpires", Iso(deadline)),
                ("$jobExpires", Iso(now.AddSeconds(request.TimeoutSeconds + 30))), ("$id", update.JobId),
                ("$deadline", new DateTimeOffset(deadline).ToUnixTimeMilliseconds()),
                ("$ledgerExpires", Iso(deadline.AddDays(180))), ("$tokenHash", OneShotTokenHash(update.ClaimToken)));
            accepted = true;
        }, ct);
        return accepted;
    }

    public async Task<bool> CompleteOneShotJobAsync(OneShotJobCompletion completion, CancellationToken ct)
    {
        RequireWritable();
        if (string.IsNullOrWhiteSpace(completion.InstanceId)) return false;
        var accepted = false;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var bytes = Encoding.UTF8.GetByteCount(completion.Text ?? string.Empty);
            var limit = Convert.ToInt32(await ScalarAsync(connection, """
                SELECT json_extract(j.request_json, '$.MaxOutputBytes') FROM one_shot_jobs j
                JOIN runners r ON r.id = j.runner_id
                 WHERE j.id = $id AND j.runner_id = $runner AND j.claim_instance_id = $instance
                   AND r.instance_id = $instance AND r.status = 'active'
                   AND j.claim_token = $token AND j.status = 'claimed'
                   AND j.claim_expires_at > $now AND j.expires_at > $now;
                """, ct, transaction, ("$id", completion.JobId), ("$runner", completion.RunnerId),
                ("$instance", completion.InstanceId), ("$token", completion.ClaimToken),
                ("$now", Iso(UtcNow))) ?? 0);
            if (limit == 0) return;
            var oversized = bytes > limit;
            var successful = completion.Success && !oversized && !string.IsNullOrWhiteSpace(completion.Text);
            accepted = await ExecuteAsync(connection, """
                UPDATE one_shot_jobs AS j SET status = $status, text = $text, error = $error,
                    usage_json = $usage, cause = $cause WHERE j.id = $id AND j.runner_id = $runner
                    AND j.claim_instance_id = $instance AND j.claim_token = $token
                    AND j.status = 'claimed' AND j.claim_expires_at > $now
                    AND j.expires_at > $now AND EXISTS (
                        SELECT 1 FROM runners r WHERE r.id = $runner
                          AND r.instance_id = $instance AND r.status = 'active'
                    );
                """, ct, transaction, ("$status", successful ? "completed" : "failed"),
                ("$text", oversized ? null : completion.Text),
                ("$error", oversized ? OneShotJobErrors.OutputByteLimit
                    : successful ? null : completion.Error ?? "one-shot response was empty"),
                ("$cause", oversized ? ProviderCallCauses.OutputLimitReached
                    : completion.Cause is { } cause ? ProviderCallCauses.Normalize(cause) : null),
                ("$usage", completion.Usage is null ? null : JsonSerializer.Serialize(completion.Usage)),
                ("$id", completion.JobId), ("$runner", completion.RunnerId),
                ("$instance", completion.InstanceId), ("$token", completion.ClaimToken),
                ("$now", Iso(UtcNow))) == 1;
        }, ct);
        return accepted;
    }
}
