using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private static readonly Regex NativeAccountGeneration = new(
        @"\Anative-cli-store:[0-9]{1,16}\z", RegexOptions.Compiled);

    internal async Task<string> ObserveProviderAccountAsync(string runnerId, HostQuotaClaimRequest request,
        CancellationToken ct)
    {
        var provider = request.Provider;
        var fallback = ProviderAccountDigest.Create(provider, null);
        if (request.Account is not { } observation || _mode is TaskServerMode.ReadOnly or TaskServerMode.Maintenance)
            return fallback;
        if ((observation.Generation is { } generation && !NativeAccountGeneration.IsMatch(generation))
            || (observation.Digest is { } digest && (!HostQuotaCoordinator.Valid(provider, digest) || digest == fallback))
            || (observation.Digest is not null && observation.Generation is null)
            || (observation.IsAlias && observation.Digest is null))
            throw new ArgumentException("Invalid provider account observation.");

        var key = fallback;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            RequireWritable();
            var host = await ScalarAsync(connection, """
                SELECT host_id FROM runners
                 WHERE id = $runner AND instance_id = $instance AND status = 'active';
                """, ct, transaction, ("$runner", runnerId), ("$instance", request.InstanceId)) as string;
            if (host is null)
                throw new TaskServerConflictException("stale-account-instance", "Runner instance is no longer active.");

            var prior = await ReadProviderAccountAsync(connection, transaction, runnerId, provider, ct);
            var previous = prior?.Binding;
            var registry = await ReadProviderAccountEvidenceAsync(connection, transaction, host,
                request.InstanceId, provider, observation.Generation, ct);
            var sameRoleLogin = previous is not null && previous.HostId == host;
            var requiresReconfirmation = sameRoleLogin && previous!.RequiresReconfirmation;
            if (requiresReconfirmation && observation.Generation is null)
                return;
            // A quota claim can arrive after the registry has already advanced the binding generation.
            if (sameRoleLogin && (requiresReconfirmation || previous!.Confidence == "owner-confirmed")
                && observation.Generation is not null && previous!.Generation != observation.Generation
                && registry.Count == 0 && (await ReadProviderAccountEvidenceAsync(connection, transaction, host,
                    request.InstanceId, provider, previous.Generation, ct)).Any(record => record.Supersedes == observation.Generation))
                return;

            var sameIdentity = sameRoleLogin && prior!.LastIdentifiedDigest == observation.Digest
                && prior!.IsAlias == observation.IsAlias;
            var conflict = (sameIdentity && prior!.RegistryConflict)
                || registry.Any(record => HasProviderAccountDigest(record)
                    && record.AccountRef != observation.Digest);
            var confidence = "unknown";
            if (sameRoleLogin && previous!.Confidence == "owner-confirmed" && observation.Generation is not null)
            {
                requiresReconfirmation = registry.Any(record => ContradictsConfirmation(prior!, record,
                    previous.SubscriptionKey));
                if (!requiresReconfirmation && (sameIdentity || observation.Digest is null
                    || (!observation.IsAlias && observation.Digest == previous.SubscriptionKey)))
                {
                    key = previous.SubscriptionKey;
                    confidence = previous.Confidence;
                }
            }
            if (!requiresReconfirmation && confidence == "unknown" && !conflict
                && !observation.IsAlias && observation.Digest is { } stableDigest)
            {
                key = stableDigest;
                confidence = "observed";
            }

            var binding = new ProviderAccountBindingDto(host, runnerId, provider, observation.Digest,
                observation.Generation, confidence, key, registry.Count > 0,
                previous?.Revision ?? "", previous?.ObservedAt ?? UtcNow, requiresReconfirmation);
            var isAlias = observation.IsAlias || (observation.Digest is null && confidence == "owner-confirmed"
                && prior!.IsAlias);
            var rememberedDigest = observation.Digest is null && confidence == "owner-confirmed"
                ? prior!.LastIdentifiedDigest : null;
            if (binding != previous || prior is null || prior.InstanceId != request.InstanceId
                || prior.IsAlias != isAlias || prior.RegistryConflict != conflict || prior.RememberedDigest != rememberedDigest)
                await SaveProviderAccountAsync(connection, transaction,
                    new(binding with { Revision = Guid.NewGuid().ToString("N"), ObservedAt = UtcNow },
                        request.InstanceId, isAlias, conflict, rememberedDigest), ct);
        }, ct);
        return key;
    }

    public async Task<IReadOnlyList<ProviderAccountBindingDto>> ListProviderAccountBindingsAsync(CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        return await ReadActiveProviderAccountBindingsAsync(connection, ct);
    }

    private static async Task<List<ProviderAccountBindingDto>> ReadActiveProviderAccountBindingsAsync(
        SqliteConnection connection, CancellationToken ct)
    {
        var bindings = new List<ProviderAccountBindingDto>();
        await using var command = Command(connection, """
            SELECT b.payload_json FROM provider_account_bindings b
             JOIN runners r ON r.id = b.runner_id AND r.instance_id = b.instance_id
             WHERE r.status = 'active' ORDER BY r.host_id, b.runner_id, b.provider;
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            bindings.Add(JsonSerializer.Deserialize<StoredProviderAccount>(reader.GetString(0), CredentialRegistryJson)!.Binding);
        return bindings;
    }

    internal async Task<string?> ReadBoundProviderQuotaKeyAsync(string runnerId, string instanceId, string provider,
        CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        var account = await ReadProviderAccountAsync(connection, null, runnerId, provider, ct);
        return account?.InstanceId == instanceId ? account.Binding.SubscriptionKey : null;
    }

    public async Task<ProviderAccountBindingDto> ConfirmProviderAccountAsync(string runnerId, string provider,
        ConfirmProviderAccountRequest request, string? sessionToken, CancellationToken ct)
    {
        RequireWritable();
        if (!HostQuotaCoordinator.Valid(provider, request.AccountDigest)
            || request.AccountDigest == ProviderAccountDigest.Create(provider, null)
            || !Guid.TryParseExact(request.Revision, "N", out _))
            throw new ArgumentException("Invalid account digest or binding revision.");

        ProviderAccountBindingDto? confirmed = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            RequireWritable();
            var session = await ResolveStudioSessionAsync(connection, transaction, sessionToken, ct)
                ?? throw new StudioAuthenticationException("authentication-required", "A Studio session is required.");
            if (session.EnrollmentOnly || session.User.Role != StudioUserRoles.Owner)
                throw new StudioAuthorizationException("owner-required", "Only the Owner can confirm a provider account.");

            var prior = await ReadProviderAccountAsync(connection, transaction, runnerId, provider, ct);
            if (prior is null || prior.Binding.Revision != request.Revision
                || await ScalarAsync(connection, """
                    SELECT 1 FROM runners WHERE id = $runner AND instance_id = $instance
                       AND host_id = $host AND status = 'active' AND last_seen_at > $cutoff;
                    """, ct, transaction, ("$runner", runnerId), ("$instance", prior.InstanceId),
                    ("$host", prior.Binding.HostId), ("$cutoff", Iso(UtcNow.AddMinutes(-3)))) is null)
                throw new TaskServerConflictException("stale-account-binding", "The provider account observation is no longer current.");
            var registry = await ReadProviderAccountEvidenceAsync(connection, transaction, prior.Binding.HostId,
                prior.InstanceId, provider, prior.Binding.Generation, ct);
            if (prior.Binding is { Confidence: "owner-confirmed" } && prior.Binding.SubscriptionKey == request.AccountDigest)
            {
                if (registry.Any(record => ContradictsConfirmation(prior, record, request.AccountDigest)))
                    throw new TaskServerConflictException("stale-account-binding", "The registry identified a different provider account.");
                confirmed = prior.Binding;
                return;
            }
            if (prior.Binding is not { Confidence: "unknown", Generation: not null })
                throw new TaskServerConflictException("account-confirmation-unavailable",
                    "Confirmation requires an unresolved observation of a native login generation.");
            if (prior.Binding.RequiresReconfirmation && registry.Any(record => ContradictsConfirmation(prior, record, request.AccountDigest)))
                throw new TaskServerConflictException("account-confirmation-conflict",
                    "The account digest must match the current registry evidence.");

            await ConsumeStudioStepUpAsync(connection, transaction, session.SessionId, ct);
            confirmed = prior.Binding with
            {
                Confidence = "owner-confirmed",
                SubscriptionKey = request.AccountDigest,
                RequiresReconfirmation = false,
                Revision = Guid.NewGuid().ToString("N")
            };
            await SaveProviderAccountAsync(connection, transaction, prior with { Binding = confirmed }, ct);
            await AuditAsync(connection, transaction, session.User.Id, "provider-account.confirmed", "runner",
                runnerId, JsonSerializer.Serialize(new { provider, confirmed.Revision, confirmed.Generation }), ct);
        }, ct);
        return confirmed!;
    }

    private static async Task<StoredProviderAccount?> ReadProviderAccountAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string runnerId, string provider, CancellationToken ct)
    {
        var payload = await ScalarAsync(connection, """
            SELECT payload_json FROM provider_account_bindings WHERE runner_id = $runner AND provider = $provider;
            """, ct, transaction, ("$runner", runnerId), ("$provider", provider)) as string;
        return payload is null ? null : JsonSerializer.Deserialize<StoredProviderAccount>(payload, CredentialRegistryJson);
    }

    private static Task SaveProviderAccountAsync(SqliteConnection connection, SqliteTransaction transaction,
        StoredProviderAccount account, CancellationToken ct)
        => ExecuteAsync(connection, """
            INSERT INTO provider_account_bindings(runner_id, provider, instance_id, payload_json)
            VALUES ($runner, $provider, $instance, $payload)
            ON CONFLICT(runner_id, provider) DO UPDATE SET
                instance_id = excluded.instance_id, payload_json = excluded.payload_json;
            """, ct, transaction, ("$runner", account.Binding.RunnerId), ("$provider", account.Binding.Provider),
            ("$instance", account.InstanceId), ("$payload", JsonSerializer.Serialize(account, CredentialRegistryJson)));

    private async Task ReconcileProviderAccountConfirmationAsync(SqliteConnection connection,
        SqliteTransaction transaction, CredentialRegistryRecordDto record, string instanceId, CancellationToken ct)
    {
        if (!IsActiveNativeAccount(record, record.Provider) || !HasProviderAccountDigest(record)) return;
        var accounts = new List<StoredProviderAccount>();
        await using (var command = Command(connection, """
            SELECT b.payload_json FROM provider_account_bindings b
             JOIN runners r ON r.id = b.runner_id AND r.instance_id = b.instance_id
             WHERE r.host_id = $host AND r.status = 'active' AND b.instance_id = $instance
               AND b.provider = $provider;
            """, transaction, ("$host", record.HostId), ("$instance", instanceId), ("$provider", record.Provider)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                accounts.Add(JsonSerializer.Deserialize<StoredProviderAccount>(reader.GetString(0), CredentialRegistryJson)!);

        foreach (var account in accounts)
        {
            var binding = account.Binding;
            if (binding.Generation is null
                || (binding.Generation != record.Generation && binding.Generation != record.Supersedes))
                continue;
            if (!(binding.Confidence == "owner-confirmed" && ContradictsConfirmation(account, record, binding.SubscriptionKey))
                && !(binding.RequiresReconfirmation && binding.Generation != record.Generation))
                continue;

            var generationChanged = binding.Generation != record.Generation;
            await SaveProviderAccountAsync(connection, transaction, account with
            {
                Binding = binding with
                {
                    ObservedAccountDigest = generationChanged ? null : binding.ObservedAccountDigest,
                    Generation = record.Generation,
                    Confidence = "unknown",
                    SubscriptionKey = ProviderAccountDigest.Create(binding.Provider, null),
                    RegistryMatched = true,
                    RequiresReconfirmation = true,
                    Revision = Guid.NewGuid().ToString("N"),
                    ObservedAt = UtcNow,
                },
                RememberedDigest = generationChanged ? account.LastIdentifiedDigest : account.RememberedDigest,
                RegistryConflict = true,
            }, ct);
        }
    }

    private static bool ContradictsConfirmation(StoredProviderAccount account, CredentialRegistryRecordDto record,
        string confirmedKey)
        // A registry observation of the same alias adds no canonical account evidence.
        => HasProviderAccountDigest(record) && record.AccountRef != confirmedKey
            && (!account.IsAlias || record.AccountRef != account.LastIdentifiedDigest);

    private static bool HasProviderAccountDigest(CredentialRegistryRecordDto record)
        => HostQuotaCoordinator.Valid(record.Provider, record.AccountRef)
            && record.AccountRef != ProviderAccountDigest.Create(record.Provider, null);

    private static bool IsActiveNativeAccount(CredentialRegistryRecordDto record, string provider)
        => record.Provider == provider && record.Locator is { Adapter: "native-cli-store", EffectiveSource: "active" }
            && (provider, record.Kind) is ("codex", "codex_chatgpt_login") or ("claude", "claude_native_login");

    private static async Task<List<CredentialRegistryRecordDto>> ReadProviderAccountEvidenceAsync(
        SqliteConnection connection, SqliteTransaction transaction, string host, string instance,
        string provider, string? generation, CancellationToken ct)
    {
        var records = new List<CredentialRegistryRecordDto>();
        if (generation is null) return records;
        await using var command = Command(connection, """
            SELECT payload_json FROM credential_registry
             WHERE host_id = $host AND source_instance_id = $instance AND generation = $generation;
            """, transaction, ("$host", host), ("$instance", instance), ("$generation", generation));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var record = JsonSerializer.Deserialize<CredentialRegistryRecordDto>(reader.GetString(0), CredentialRegistryJson);
            if (record is not null && IsActiveNativeAccount(record, provider))
                records.Add(record);
        }
        return records;
    }

    private sealed record StoredProviderAccount(ProviderAccountBindingDto Binding, string InstanceId, bool IsAlias,
        bool RegistryConflict, string? RememberedDigest = null)
    {
        internal string? LastIdentifiedDigest => Binding.ObservedAccountDigest ?? RememberedDigest;
    }
}
