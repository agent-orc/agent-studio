using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private static readonly TimeSpan AccountBindingFreshness = TimeSpan.FromMinutes(3);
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
            var sameHost = previous is not null && previous.HostId == host;
            var sameInstance = sameHost && prior!.InstanceId == request.InstanceId;
            var requiresReconfirmation = sameHost && previous!.RequiresReconfirmation;
            if (requiresReconfirmation && observation.Generation is null)
                return;

            var claimedGeneration = observation.Generation;
            var evidence = await ReadProviderAccountEvidenceAsync(connection, transaction, host,
                request.InstanceId, provider, ct);
            var registry = evidence.Where(record => record.Generation == claimedGeneration).ToList();
            if (claimedGeneration is not null && registry.Count == 0
                && evidence.Any(record => SupersedesProviderAccountGeneration(record, claimedGeneration)))
                return;

            if (sameInstance
                && previous is { Confidence: "unknown" or "owner-confirmed" }
                && previous.Generation is { } currentGeneration && currentGeneration != claimedGeneration)
            {
                var currentEvidence = evidence.Where(record => record.Generation == currentGeneration).ToList();
                // A claim cannot replace the registry generation awaiting confirmation.
                if (claimedGeneration is null)
                {
                    if (previous.Confidence == "unknown" && currentEvidence.Count > 0)
                        return;
                }
                else if (requiresReconfirmation ? currentEvidence.Count > 0 || registry.Count == 0
                    : currentEvidence.Any(record => SupersedesProviderAccountGeneration(record, claimedGeneration)))
                    return;
            }

            var sameIdentity = sameHost && (sameInstance || observation.Digest is not null)
                && prior!.LastIdentifiedDigest == observation.Digest
                && prior!.IsAlias == observation.IsAlias;
            var conflict = (sameIdentity && prior!.RegistryConflict)
                || registry.Any(record => HasProviderAccountDigest(record)
                    && record.AccountRef != observation.Digest);
            var confidence = "unknown";
            if (sameHost && previous!.Confidence == "owner-confirmed" && observation.Generation is not null)
            {
                var priorIdentity = sameInstance || sameIdentity ? prior : null;
                requiresReconfirmation = registry.Any(record => ContradictsConfirmation(priorIdentity, record,
                    previous.SubscriptionKey));
                var digestlessRefresh = observation.Digest is null
                    && (sameInstance || registry.Any(record => record.AccountRef == previous.SubscriptionKey));
                if (!requiresReconfirmation && (sameIdentity || digestlessRefresh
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
            var keepIdentity = observation.Digest is null && sameInstance
                && (confidence == "owner-confirmed" || requiresReconfirmation
                    || previous!.Generation == observation.Generation);
            var isAlias = observation.IsAlias || (keepIdentity && prior!.IsAlias);
            var rememberedDigest = keepIdentity ? prior!.LastIdentifiedDigest : null;
            if (binding != previous || prior is null || prior.InstanceId != request.InstanceId
                || prior.IsAlias != isAlias || prior.RegistryConflict != conflict
                || prior.RememberedDigest != rememberedDigest)
                binding = binding with { Revision = Guid.NewGuid().ToString("N") };
            await SaveProviderAccountAsync(connection, transaction,
                new(binding with { ObservedAt = UtcNow }, request.InstanceId, isAlias, conflict, rememberedDigest), ct);
        }, ct);
        return key;
    }

    private async Task<IReadOnlyList<SelectionAccountBinding>> ReadSelectionAccountsAsync(
        SqliteConnection connection, SqliteTransaction transaction, string runnerId, CancellationToken ct)
    {
        var bindings = new List<SelectionAccountBinding>();
        await using var command = Command(connection, """
            SELECT b.payload_json, r.host_id, c.credential_generation, c.effective_source
              FROM provider_account_bindings b
             JOIN runners r ON r.id = b.runner_id AND r.instance_id = b.instance_id
             LEFT JOIN runner_capabilities c ON c.runner_id = r.id AND c.advertised_instance_id = r.instance_id
               AND c.capability_key = 'provider-auth:' || b.provider AND c.fresh_until > $now
             WHERE r.id = $runner AND r.status = 'active' ORDER BY b.provider;
            """, transaction, ("$runner", runnerId), ("$now", Iso(UtcNow)));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var cutoff = UtcNow - AccountBindingFreshness;
        while (await reader.ReadAsync(ct))
        {
            var account = JsonSerializer.Deserialize<StoredProviderAccount>(reader.GetString(0), CredentialRegistryJson)!.Binding;
            if ((!reader.IsDBNull(2) && reader.GetString(2) != account.Generation)
                || (!reader.IsDBNull(3) && reader.GetString(3) != "native-cli-store"))
                continue;
            if (account.HostId == reader.GetString(1) && account.ObservedAt > cutoff
                && account.Generation is not null && account.Confidence is "observed" or "owner-confirmed"
                && account.SubscriptionKey != ProviderAccountDigest.Create(account.Provider, null))
                bindings.Add(new(account.Provider, account.SubscriptionKey, account.Revision));
        }
        return bindings;
    }

    public async Task<IReadOnlyList<ProviderAccountBindingDto>> ListProviderAccountBindingsAsync(CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        var accounts = await ReadActiveProviderAccountsAsync(connection, null, ct);
        return accounts.Select(account => account.Binding).ToList();
    }

    private static async Task<List<StoredProviderAccount>> ReadActiveProviderAccountsAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct)
    {
        var accounts = new List<StoredProviderAccount>();
        await using var command = Command(connection, """
            SELECT b.payload_json FROM provider_account_bindings b
             JOIN runners r ON r.id = b.runner_id AND r.instance_id = b.instance_id
             WHERE r.status = 'active' ORDER BY r.host_id, b.runner_id, b.provider;
            """, transaction);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            accounts.Add(JsonSerializer.Deserialize<StoredProviderAccount>(reader.GetString(0), CredentialRegistryJson)!);
        return accounts;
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
                    ("$host", prior.Binding.HostId), ("$cutoff", Iso(UtcNow - AccountBindingFreshness))) is null)
                throw new TaskServerConflictException("stale-account-binding", "The provider account observation is no longer current.");
            var replay = prior.Binding is { Confidence: "owner-confirmed" }
                && prior.Binding.SubscriptionKey == request.AccountDigest;
            if (!replay && prior.Binding is not { Confidence: "unknown", Generation: not null })
                throw new TaskServerConflictException("account-confirmation-unavailable",
                    "Confirmation requires an unresolved observation of a native login generation.");
            var evidence = await ReadProviderAccountEvidenceAsync(connection, transaction, prior.Binding.HostId,
                prior.InstanceId, provider, ct);
            var registry = evidence.Where(record => record.Generation == prior.Binding.Generation).ToList();
            if (registry.Count == 0 && prior.Binding.Generation is { } generation
                && evidence.Any(record => SupersedesProviderAccountGeneration(record, generation)))
                throw new TaskServerConflictException("stale-account-binding", "The provider account observation is no longer current.");
            if (registry.Any(record => ContradictsConfirmation(prior, record, request.AccountDigest)))
                throw new TaskServerConflictException(replay ? "stale-account-binding" : "account-confirmation-conflict",
                    "The account digest must match the current registry evidence.");
            if (replay)
            {
                confirmed = prior.Binding;
                return;
            }

            await ConsumeStudioStepUpAsync(connection, transaction, session.SessionId, ct);
            confirmed = prior.Binding with
            {
                Confidence = "owner-confirmed",
                SubscriptionKey = request.AccountDigest,
                RegistryMatched = registry.Count > 0,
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
        SqliteTransaction transaction, CredentialRegistryRecordDto record, string instanceId,
        string? previousGeneration, CancellationToken ct)
    {
        if (!IsActiveNativeAccount(record, record.Provider)) return;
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
            var generationChanged = binding.Generation != record.Generation;
            if (binding.Generation is null || binding.Confidence == "observed")
                continue;
            // A role can observe and confirm a native login before its first registry entry arrives.
            if (generationChanged && binding.Generation != previousGeneration
                && !IsOlderNativeAccountGeneration(binding.Generation, record.Generation))
                continue;
            var requiresReconfirmation = binding.RequiresReconfirmation
                || (binding.Confidence == "owner-confirmed"
                    && ContradictsConfirmation(account, record, binding.SubscriptionKey));
            if (!generationChanged && binding.RegistryMatched && requiresReconfirmation == binding.RequiresReconfirmation)
                continue;

            await SaveProviderAccountAsync(connection, transaction, account with
            {
                Binding = binding with
                {
                    ObservedAccountDigest = generationChanged ? null : binding.ObservedAccountDigest,
                    Generation = record.Generation,
                    Confidence = requiresReconfirmation ? "unknown" : binding.Confidence,
                    SubscriptionKey = requiresReconfirmation
                        ? ProviderAccountDigest.Create(binding.Provider, null) : binding.SubscriptionKey,
                    RegistryMatched = true,
                    RequiresReconfirmation = requiresReconfirmation,
                    Revision = Guid.NewGuid().ToString("N"),
                    ObservedAt = UtcNow,
                },
                RememberedDigest = generationChanged ? account.LastIdentifiedDigest : account.RememberedDigest,
                RegistryConflict = account.RegistryConflict || requiresReconfirmation,
            }, ct);
        }
    }

    private static bool ContradictsConfirmation(StoredProviderAccount? account, CredentialRegistryRecordDto record,
        string confirmedKey)
        // A registry observation of the same alias adds no canonical account evidence.
        => HasProviderAccountDigest(record) && record.AccountRef != confirmedKey
            && (account is not { IsAlias: true } || record.AccountRef != account.LastIdentifiedDigest);

    private static bool HasProviderAccountDigest(CredentialRegistryRecordDto record)
        => HostQuotaCoordinator.Valid(record.Provider, record.AccountRef)
            && record.AccountRef != ProviderAccountDigest.Create(record.Provider, null);

    private static bool SupersedesProviderAccountGeneration(CredentialRegistryRecordDto record, string generation)
        => record.Supersedes == generation || IsOlderNativeAccountGeneration(generation, record.Generation);

    // Native generations contain the store's write time in Unix milliseconds.
    private static bool IsOlderNativeAccountGeneration(string candidate, string current)
    {
        const string prefix = "native-cli-store:";
        return candidate.StartsWith(prefix, StringComparison.Ordinal) && current.StartsWith(prefix, StringComparison.Ordinal)
            && long.TryParse(current.AsSpan(prefix.Length), out var currentTime)
            && long.TryParse(candidate.AsSpan(prefix.Length), out var candidateTime)
            && candidateTime < currentTime;
    }

    private static bool IsActiveNativeAccount(CredentialRegistryRecordDto record, string provider)
        => record.Provider == provider && record.Locator is { Adapter: "native-cli-store", EffectiveSource: "active" }
            && (provider, record.Kind) is ("codex", "codex_chatgpt_login") or ("claude", "claude_native_login");

    private static async Task<List<CredentialRegistryRecordDto>> ReadProviderAccountEvidenceAsync(
        SqliteConnection connection, SqliteTransaction transaction, string host, string instance,
        string provider, CancellationToken ct)
    {
        var records = new List<CredentialRegistryRecordDto>();
        await using var command = Command(connection, """
            SELECT payload_json FROM credential_registry
             WHERE host_id = $host AND source_instance_id = $instance;
            """, transaction, ("$host", host), ("$instance", instance));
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
