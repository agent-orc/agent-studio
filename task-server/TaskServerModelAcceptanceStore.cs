using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

/// <summary>
/// Host model acceptance for coding claims. Older daemons without this protocol
/// remain claimable; an advertised protocol requires a fresh model verdict.
/// </summary>
public sealed partial class TaskServerStore
{
    private const string ModelRefusedDetail = "The provider refused this model for the host login.";
    private static readonly TimeSpan ModelCapacityHold = TimeSpan.FromMinutes(15);

    private static async Task<DateTime> RecordModelCapacityAsync(
        SqliteConnection connection, SqliteTransaction transaction, string runnerId,
        string capabilityKey, DateTime now, DateTime? retryAt, CancellationToken ct)
    {
        var hostId = Convert.ToString(await ScalarAsync(connection,
            "SELECT host_id FROM runners WHERE id = $runner;", ct, transaction,
            ("$runner", runnerId)), CultureInfo.InvariantCulture) ?? runnerId;
        var expiresAt = retryAt is { } hint && hint > now ? hint : now.Add(ModelCapacityHold);
        await ExecuteAsync(connection, """
            INSERT INTO host_model_capacity(host_id, capability_key, expires_at)
            VALUES ($host, $key, $expires)
            ON CONFLICT(host_id, capability_key) DO UPDATE SET expires_at = excluded.expires_at;
            """, ct, transaction, ("$host", hostId), ("$key", capabilityKey),
            ("$expires", Iso(expiresAt)));
        return expiresAt;
    }

    private static async Task<bool> ModelCapacityActiveAsync(
        SqliteConnection connection, SqliteTransaction transaction, string runnerId,
        string provider, string model, DateTime now, CancellationToken ct)
    {
        var deadline = Convert.ToString(await ScalarAsync(connection, """
            SELECT capacity.expires_at FROM host_model_capacity capacity
              JOIN runners runner ON runner.host_id = capacity.host_id
             WHERE runner.id = $runner AND capacity.capability_key = $key;
            """, ct, transaction, ("$runner", runnerId),
            ("$key", CapabilityProtocol.ModelAcceptance(provider, model))), CultureInfo.InvariantCulture);
        return !string.IsNullOrWhiteSpace(deadline) && Parse(deadline) > now;
    }

    private static async Task<IReadOnlyList<string>> ClearExpiredModelCapacityAsync(
        SqliteConnection connection, SqliteTransaction transaction, string runnerId,
        DateTime now, CancellationToken ct)
    {
        var keys = new List<string>();
        await using (var command = Command(connection, """
            SELECT capacity.capability_key FROM host_model_capacity capacity
              JOIN runners runner ON runner.host_id = capacity.host_id
             WHERE runner.id = $runner AND capacity.expires_at <= $now;
            """, transaction, ("$runner", runnerId), ("$now", Iso(now))))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) keys.Add(reader.GetString(0));
        if (keys.Count > 0)
            await ExecuteAsync(connection, """
                DELETE FROM host_model_capacity
                 WHERE host_id = (SELECT host_id FROM runners WHERE id = $runner)
                   AND expires_at <= $now;
                """, ct, transaction, ("$runner", runnerId), ("$now", Iso(now)));
        return keys;
    }

    private async Task<bool> CandidateModelAcceptedAsync(
        SqliteConnection connection, SqliteTransaction transaction, string runnerId,
        string provider, string model, bool requireProof, CancellationToken ct)
    {
        var gatedClaude = provider == "claude" && ClaudeCliRelease.MinimumVersionForModel(model) is not null;
        if (gatedClaude && !ClaudeCliRelease.Offers(model,
                await ReadReadyClaudeVersionAsync(connection, transaction, runnerId, ct)))
            return false;
        if (await ModelCapacityActiveAsync(connection, transaction, runnerId,
                provider, model, UtcNow, ct)) return false;
        var key = CapabilityProtocol.ModelAcceptance(provider, model);
        var rejected = Convert.ToInt64(await ScalarAsync(connection, """
            SELECT count(*) FROM runner_model_rejections rejection
              JOIN runners marked ON marked.id = rejection.runner_id
              JOIN runners target ON target.host_id = marked.host_id
             WHERE target.id = $runner AND rejection.capability_key = $key;
            """, ct, transaction, ("$runner", runnerId), ("$key", key)),
            CultureInfo.InvariantCulture) > 0;
        if (rejected) return false;
        var protocol = Convert.ToInt64(await ScalarAsync(connection, """
            SELECT count(*) FROM runner_capabilities capability JOIN runners runner
              ON runner.id = capability.runner_id
             WHERE runner.id = $runner
               AND capability.advertised_instance_id = runner.instance_id
               AND capability.capability_key LIKE 'model-acceptance:%';
            """, ct, transaction, ("$runner", runnerId)), CultureInfo.InvariantCulture) > 0;
        if (!protocol) return !requireProof && !gatedClaude;
        var status = Convert.ToString(await ScalarAsync(connection, """
            SELECT capability.advertised_status FROM runner_capabilities capability JOIN runners runner
              ON runner.id = capability.runner_id
             WHERE runner.id = $runner
               AND capability.advertised_instance_id = runner.instance_id
               AND capability.capability_key = $key
               AND capability.fresh_until > $now;
            """, ct, transaction, ("$runner", runnerId), ("$key", key),
            ("$now", Iso(UtcNow))), CultureInfo.InvariantCulture);
        return string.Equals(status, "ready", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> ReadReadyClaudeVersionAsync(
        SqliteConnection connection, SqliteTransaction transaction, string runnerId, CancellationToken ct)
        => await ScalarAsync(connection, """
            SELECT c.version FROM runner_capabilities c JOIN runners r ON r.id = c.runner_id
             WHERE c.runner_id = $runner AND c.advertised_instance_id = r.instance_id
               AND c.capability_key = $key AND c.fresh_until > $now
               AND c.advertised_status IN ('ready', 'degraded')
               AND c.health_state NOT IN ('draining', 'blocked', 'held');
            """, ct, transaction, ("$runner", runnerId), ("$key", CapabilityProtocol.CliExecution("claude")),
            ("$now", Iso(UtcNow))) as string;

    private async Task<bool> MeetsClaudeVersionFloorAsync(
        SqliteConnection connection, SqliteTransaction transaction, string runnerId,
        string provider, string model, CancellationToken ct)
        => provider != "claude" || ClaudeCliRelease.MinimumVersionForModel(model) is not { } minimum
            || InstalledCliVersionPolicy.IsAtLeast(
                await ReadReadyClaudeVersionAsync(connection, transaction, runnerId, ct), minimum);

    private const string ActiveProviderAuthorizationVetoSql = """
          FROM runner_capabilities capability
          JOIN runners failed ON failed.id = capability.runner_id
         WHERE capability.capability_key LIKE 'provider-auth:%'
           AND capability.health_state = 'draining'
           AND capability.reason LIKE 'ProviderUnauthorized:%'
           AND capability.cooldown_until > $now
        """;

    private async Task<bool> ProviderUnauthorizedOnHostAsync(
        SqliteConnection connection, SqliteTransaction transaction, string runnerId,
        string provider, CancellationToken ct)
    {
        var count = Convert.ToInt64(await ScalarAsync(connection, $"""
            SELECT count(*) {ActiveProviderAuthorizationVetoSql}
               AND failed.host_id = (SELECT host_id FROM runners WHERE id = $runner)
               AND capability.capability_key = $key;
            """, ct, transaction, ("$runner", runnerId),
            ("$key", CapabilityProtocol.ProviderAuthentication(provider)),
            ("$now", Iso(UtcNow))), CultureInfo.InvariantCulture);
        return count > 0;
    }

    private async Task<PinnedCodingProviderReadinessDto> ReadPinnedCodingProviderReadinessAsync(
        SqliteConnection connection, SqliteTransaction transaction, string runnerId,
        string provider, CancellationToken ct)
    {
        var execution = CapabilityProtocol.CliExecution(provider);
        var executionUntil = await RunnerCapabilityReadyUntilAsync(connection, transaction, runnerId, execution, ct);
        if (executionUntil is null)
            return new(provider, null, $"Required capability '{execution}' is not ready on runner '{runnerId}'.");

        if (await ProviderUnauthorizedOnHostAsync(connection, transaction, runnerId, provider, ct))
            return new(provider, null, $"Provider authorization for '{provider}' is blocked on this host.");

        var auth = CapabilityProtocol.ProviderAuthentication(provider);
        var authUntil = await RunnerCapabilityReadyUntilAsync(connection, transaction, runnerId, auth, ct);
        if (authUntil is null)
            return new(provider, null, $"Required capability '{auth}' is not ready on runner '{runnerId}'.");

        return new(provider, executionUntil < authUntil ? executionUntil : authUntil, null);
    }

    private static async Task RecordModelRejectionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string runnerId,
        string capabilityKey,
        DateTime now,
        CancellationToken ct)
        => await ExecuteAsync(connection, """
            UPDATE runner_capabilities
               SET advertised_status = 'unavailable', detail = $detail
             WHERE runner_id = $runner AND capability_key = $key;
            INSERT INTO runner_model_rejections(runner_id, capability_key, rejected_at)
            VALUES ($runner, $key, $now)
            ON CONFLICT(runner_id, capability_key) DO UPDATE SET
                rejected_at = excluded.rejected_at,
                acknowledged_instance_id = NULL,
                acknowledged_sequence = NULL;
            """, ct, transaction,
            ("$runner", runnerId), ("$key", capabilityKey),
            ("$detail", ModelRefusedDetail), ("$now", Iso(now)));

    /// <summary>
    /// Applies the rejection ledger to one advertised model-acceptance entry and
    /// returns the status to store. Server receipt time is never evidence.
    /// </summary>
    private static async Task<string> ApplyModelRejectionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CapabilityAdvertisementRequest request,
        string capabilityKey,
        string advertisedStatus,
        long? probeSequence,
        CancellationToken ct)
    {
        ModelRejectionAcknowledgement? acknowledgement = null;
        await using (var command = Command(connection, """
            SELECT acknowledged_instance_id, acknowledged_sequence FROM runner_model_rejections
             WHERE runner_id = $runner AND capability_key = $key;
            """, transaction, ("$runner", request.RunnerId), ("$key", capabilityKey)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
                acknowledgement = new ModelRejectionAcknowledgement(
                    reader.IsDBNull(0) ? null : reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetInt64(1));
        }
        if (acknowledgement is null) return advertisedStatus;

        var (cleared, next) = ModelAcceptanceRecovery.Evaluate(
            acknowledgement, request.InstanceId, advertisedStatus, probeSequence);
        await ExecuteAsync(connection, cleared
            ? "DELETE FROM runner_model_rejections WHERE runner_id = $runner AND capability_key = $key;"
            : """
              UPDATE runner_model_rejections
                 SET acknowledged_instance_id = $instance, acknowledged_sequence = $sequence
               WHERE runner_id = $runner AND capability_key = $key;
              """, ct, transaction,
            ("$runner", request.RunnerId), ("$key", capabilityKey),
            ("$instance", next.InstanceId), ("$sequence", next.Sequence));
        return cleared || advertisedStatus != "ready" ? advertisedStatus : "unavailable";
    }

    /// <summary>Keeps claim order and skips tasks whose effective model this runner has not proven.</summary>
    private async IAsyncEnumerable<TaskDto> WhereModelAcceptedAsync(
        IAsyncEnumerable<TaskDto> tasks,
        SqliteConnection connection,
        SqliteTransaction transaction,
        string runnerId,
        Action<string> onRefusal,
        Action<SelectionResult> onRouteWait,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var task in tasks.WithCancellation(ct))
        {
            var refusal = await ModelAcceptanceRefusalAsync(
                connection, transaction, task.TaskId, runnerId, ct, onRouteWait, requirePrimaryProvider: true);
            if (refusal is null)
                yield return task;
            else onRefusal(refusal);
        }
    }

    /// <summary>
    /// Null when the runner may launch the task's effective route now; otherwise
    /// the refusal. For the CLI's implicit default model, a saved CLI pin on a
    /// coding claim requires fresh provider capabilities.
    /// </summary>
    private async Task<string?> ModelAcceptanceRefusalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string taskId,
        string runnerId,
        CancellationToken ct,
        Action<SelectionResult>? onRouteWait = null,
        Action<SelectionResult>? onRouteSelected = null,
        bool requirePrimaryProvider = false, Action<EffectiveClaimRoute>? onEffectiveRoute = null)
    {
        var effective = await ReadEffectiveModelRouteAsync(connection, transaction, taskId, runnerId, ct);
        var (provider, model, isPrimary, thinking, fixedRoute, cleanContext, usesSavedCli) = effective;
        onEffectiveRoute?.Invoke(effective);
        var selected = await SelectTaskRouteAsync(connection, transaction, taskId, runnerId, provider, model,
            thinking, ct, fixedRoute: fixedRoute);
        if (selected is { ShouldLaunch: false })
        {
            onRouteWait?.Invoke(selected);
            return selected.Reason;
        }
        if (selected is not null)
        {
            provider = selected.Route.CliType;
            model = selected.Route.Model;
            isPrimary = !selected.IsFallback;
            onRouteSelected?.Invoke(selected with { RequiresCleanContext = cleanContext });
        }
        if (provider == "claude"
            && await ReadCapabilityRowAsync(connection, transaction, runnerId,
                CapabilityProtocol.ProviderAuthentication(provider), ct) is
                { Signal: ProviderAccessClassifier.SignInExpiredSignal or ProviderAccessClassifier.InteractiveSignInUnsupportedSignal } signIn)
            return signIn.Reason ?? ProviderAccessClassifier.ClaudeSignInExpiredDetail;
        if (string.IsNullOrWhiteSpace(model))
        {
            if (selected is not null || !requirePrimaryProvider || !usesSavedCli)
                return null;
            return (await ReadPinnedCodingProviderReadinessAsync(connection, transaction, runnerId, provider, ct)).Refusal;
        }
        var claudeMinimum = provider == "claude" ? ClaudeCliRelease.MinimumVersionForModel(model) : null;
        if (claudeMinimum is not null)
        {
            var installed = await ReadReadyClaudeVersionAsync(connection, transaction, runnerId, ct);
            if (!InstalledCliVersionPolicy.IsAtLeast(installed, claudeMinimum))
                return $"This CLI version does not offer {model}: Claude Code {installed ?? "unknown"} " +
                       $"requires {claudeMinimum} or newer.";
        }
        if (provider == "codex" && CodexCliRelease.MinimumVersionForModel(model) is { } minimum)
        {
            var installed = Convert.ToString(await ScalarAsync(connection, """
                SELECT capability.version FROM runner_capabilities capability JOIN runners runner
                  ON runner.id = capability.runner_id
                 WHERE capability.runner_id = $runner
                   AND capability.advertised_instance_id = runner.instance_id
                   AND capability.capability_key = $cli;
                """, ct, transaction, ("$runner", runnerId), ("$cli", CapabilityProtocol.CliExecution(provider))),
                CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(installed)
                && InstalledCliVersionPolicy.IsBelow(installed, minimum))
                return $"This CLI version does not offer {model}: codex-cli {installed} " +
                       $"requires {minimum} or newer.";
        }
        var key = CapabilityProtocol.ModelAcceptance(provider, model);
        var now = UtcNow;
        if (await ModelCapacityActiveAsync(connection, transaction, runnerId,
                provider, model, now, ct))
            return $"Model {model} is at capacity on this host until its retry window ends.";
        var protocolAdvertised = Convert.ToInt64(await ScalarAsync(connection, """
            SELECT count(*) FROM runner_capabilities capability JOIN runners runner
              ON runner.id = capability.runner_id
             WHERE capability.runner_id = $runner
               AND capability.advertised_instance_id = runner.instance_id
               AND capability.capability_key LIKE 'model-acceptance:%';
            """, ct, transaction, ("$runner", runnerId)), CultureInfo.InvariantCulture) > 0;
        string? status = null;
        DateTime? freshUntil = null;
        DateTime startedAt = now;
        string host = runnerId;
        await using (var command = Command(connection, """
            SELECT runner.host_id, COALESCE(runner.instance_started_at, runner.registered_at),
                   capability.advertised_status, capability.fresh_until
              FROM runners runner LEFT JOIN runner_capabilities capability
                ON capability.runner_id = runner.id AND capability.capability_key = $key
               AND capability.advertised_instance_id = runner.instance_id
             WHERE runner.id = $runner;
            """, transaction, ("$runner", runnerId), ("$key", key)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                host = reader.GetString(0);
                startedAt = Parse(reader.GetString(1));
                status = reader.IsDBNull(2) ? null : reader.GetString(2);
                freshUntil = reader.IsDBNull(3) ? null : Parse(reader.GetString(3));
            }
        }
        var rejected = Convert.ToInt64(await ScalarAsync(connection, """
            SELECT count(*) FROM runner_model_rejections rejection
              JOIN runners marked ON marked.id = rejection.runner_id
              JOIN runners target ON target.host_id = marked.host_id
             WHERE target.id = $runner AND rejection.capability_key = $key;
            """, ct, transaction, ("$runner", runnerId), ("$key", key)), CultureInfo.InvariantCulture) > 0;
        var decision = ModelAcceptanceAdmissionPolicy.Evaluate(model, claudeMinimum is not null || protocolAdvertised,
            status, freshUntil, rejected, startedAt, now);
        if (decision == ModelAcceptanceAdmission.Legacy && !isPrimary)
            decision = ModelAcceptanceAdmission.Refused;
        return decision is ModelAcceptanceAdmission.Accepted or ModelAcceptanceAdmission.Legacy
            ? null : ModelAcceptanceAdmissionPolicy.Refusal(host, key, decision);
    }

    /// <summary>
    /// The route a claim launches, in the runner's precedence: a mechanical
    /// fresh route, an explicitly selected continuation, a provider-rejection
    /// fallback, then the card's primary fields.
    /// </summary>
    private sealed record EffectiveClaimRoute(string Provider, string? Model, bool IsPrimary,
        string? Thinking, bool FixedRoute, bool CleanContext, bool UsesSavedCli = false)
    {
        public required SessionRouteOrigin Origin { get; init; }
    }

    private async Task<EffectiveClaimRoute> ReadEffectiveModelRouteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string taskId,
        string runnerId,
        CancellationToken ct)
    {
        string? savedCli;
        string? primaryModel;
        string? primaryThinking;
        await using (var command = Command(connection, """
            SELECT NULLIF(lower(trim(cli_type)), ''), NULLIF(trim(model), ''), thinking_level
              FROM task_studio_fields WHERE task_id = $task;
            """, transaction, ("$task", taskId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            var found = await reader.ReadAsync(ct);
            savedCli = found && !reader.IsDBNull(0) ? reader.GetString(0) : null;
            primaryModel = found && !reader.IsDBNull(1) ? reader.GetString(1) : null;
            primaryThinking = found && !reader.IsDBNull(2) ? reader.GetString(2) : null;
        }
        var primaryCli = savedCli ?? "claude";
        var delta = await ReadUnclaimedMechanicalDeltaAsync(connection, transaction, taskId, ct);
        var previous = await ReadPreviousSessionAsync(connection, transaction, taskId, ct);
        var mechanical = await ReadMechanicalFreshRouteAsync(connection, transaction, taskId, delta, previous, ct);
        var intent = mechanical is null ? await ReadNextContinuationAsync(connection, transaction, taskId, ct) : null;
        var fallback = mechanical is null && intent?.Receipt.ExplicitSelection != true
            ? await ReadProviderFallbackForClaimAsync(connection, transaction, taskId, runnerId, ct) : null;
        var route = ModelSelectionPlanner.ClaimRoute(mechanical, intent, fallback?.Fallback);
        var origin = new SessionRouteOrigin(new(primaryCli, primaryModel, primaryThinking), fallback?.Fallback is not null);
        if (!route.HasRoute)
            return new(primaryCli, primaryModel, true, null, false, false, savedCli is not null) { Origin = origin };
        var provider = string.IsNullOrWhiteSpace(route.CliType) ? primaryCli : route.CliType.Trim().ToLowerInvariant();
        return new(provider, route.Model, provider == primaryCli
            && string.Equals(route.Model, primaryModel, StringComparison.OrdinalIgnoreCase),
            route.ThinkingLevel, true, route.CleanContext) { Origin = origin };
    }

    /// <summary>
    /// Named models the operator configured as quota routes or pinned on ready
    /// cards. Hosts probe these in addition to their built-in candidates.
    /// </summary>
    private async Task<IReadOnlyList<ConfiguredModelRouteDto>> ReadConfiguredModelRoutesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DateTime now,
        CancellationToken ct)
    {
        var routes = new List<ConfiguredModelRouteDto>();
        await using (var command = Command(connection, """
            SELECT DISTINCT COALESCE(NULLIF(lower(trim(fields.cli_type)), ''), 'claude'), trim(fields.model)
              FROM task_studio_fields fields
              JOIN tasks task ON task.id = fields.task_id
             WHERE task.state = '2-ready' AND NULLIF(trim(fields.model), '') IS NOT NULL
             ORDER BY 1, 2 LIMIT 32;
            """, transaction))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                routes.Add(new ConfiguredModelRouteDto(reader.GetString(0), reader.GetString(1)));
        }
        await using (var demand = Command(connection, """
            SELECT cli, model FROM one_shot_model_demands
             WHERE observed_at > $cutoff ORDER BY observed_at DESC LIMIT 32;
            """, transaction, ("$cutoff", Iso(now.AddDays(-1)))))
        await using (var reader = await demand.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                routes.Add(new ConfiguredModelRouteDto(reader.GetString(0), reader.GetString(1)));
        var routesJson = Convert.ToString(await ScalarAsync(connection,
            "SELECT quota_model_routes_json FROM studio_cli_settings WHERE id = 1;", ct, transaction),
            CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(routesJson))
        {
            try
            {
                using var document = JsonDocument.Parse(routesJson);
                CollectQuotaRoutes(document.RootElement, routes);
            }
            catch (JsonException) { /* An unreadable routes document configures no probe. */ }
        }
        return routes.Concat(_modelRouteAdmission?.ConfiguredRoutes ?? []).Distinct().ToArray();
    }

    private static void CollectQuotaRoutes(JsonElement element, List<ConfiguredModelRouteDto> routes)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) CollectQuotaRoutes(item, routes);
            return;
        }
        if (element.ValueKind != JsonValueKind.Object) return;
        string? Text(string name) => element.TryGetProperty(name, out var value)
                                     && value.ValueKind == JsonValueKind.String
                                     && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim() : null;
        if (Text("cliType") is { } cli)
        {
            if (Text("primaryModel") is { } primary)
                routes.Add(new ConfiguredModelRouteDto(cli.ToLowerInvariant(), primary));
            if (Text("fallbackModel") is { } fallback)
                routes.Add(new ConfiguredModelRouteDto(
                    (Text("fallbackCliType") ?? cli).ToLowerInvariant(), fallback));
            return;
        }
        foreach (var property in element.EnumerateObject()) CollectQuotaRoutes(property.Value, routes);
    }
}
