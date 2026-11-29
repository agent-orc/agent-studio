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
            var registry = await ReadProviderAccountEvidenceAsync(connection, transaction, host,
                request.InstanceId, provider, observation.Generation, ct);
            var sameIdentity = previous is not null && previous.HostId == host
                && previous.ObservedAccountDigest == observation.Digest && prior!.IsAlias == observation.IsAlias
                && (observation.Digest is not null || previous.Generation == observation.Generation);
            var conflict = (sameIdentity && prior!.RegistryConflict)
                || registry.Any(record => HostQuotaCoordinator.Valid(provider, record.AccountRef)
                    && record.AccountRef != observation.Digest);
            var confidence = "unknown";
            if (sameIdentity && previous!.Confidence == "owner-confirmed")
            {
                key = previous.SubscriptionKey;
                confidence = previous.Confidence;
            }
            else if (!conflict && !observation.IsAlias && observation.Digest is { } stableDigest)
            {
                key = stableDigest;
                confidence = "observed";
            }

            var binding = new ProviderAccountBindingDto(host, runnerId, provider, observation.Digest,
                observation.Generation, confidence, key, registry.Count > 0,
                previous?.Revision ?? "", previous?.ObservedAt ?? UtcNow);
            if (binding != previous || prior is null || prior.InstanceId != request.InstanceId
                || prior.IsAlias != observation.IsAlias || prior.RegistryConflict != conflict)
                binding = binding with { Revision = Guid.NewGuid().ToString("N") };
            await SaveProviderAccountAsync(connection, transaction,
                new(binding with { ObservedAt = UtcNow }, request.InstanceId, observation.IsAlias, conflict), ct);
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
            if (prior.Binding is { Confidence: "owner-confirmed" } && prior.Binding.SubscriptionKey == request.AccountDigest)
            {
                confirmed = prior.Binding;
                return;
            }
            if (prior.Binding is not { Confidence: "unknown", Generation: not null })
                throw new TaskServerConflictException("account-confirmation-unavailable",
                    "Confirmation requires an unresolved observation of a native login generation.");

            await ConsumeStudioStepUpAsync(connection, transaction, session.SessionId, ct);
            confirmed = prior.Binding with
            {
                Confidence = "owner-confirmed",
                SubscriptionKey = request.AccountDigest,
                Revision = Guid.NewGuid().ToString("N")
            };
            await SaveProviderAccountAsync(connection, transaction, prior with { Binding = confirmed }, ct);
            await AuditAsync(connection, transaction, session.User.Id, "provider-account.confirmed", "runner",
                runnerId, JsonSerializer.Serialize(new { provider, confirmed.Revision, confirmed.Generation }), ct);
        }, ct);
        return confirmed!;
    }

    private static async Task<StoredProviderAccount?> ReadProviderAccountAsync(SqliteConnection connection,
        SqliteTransaction transaction, string runnerId, string provider, CancellationToken ct)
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

    private static async Task<List<CredentialRegistryRecordDto>> ReadProviderAccountEvidenceAsync(
        SqliteConnection connection, SqliteTransaction transaction, string host, string instance,
        string provider, string? generation, CancellationToken ct)
    {
        var records = new List<CredentialRegistryRecordDto>();
        if (generation is null) return records;
        var kind = provider == "codex" ? "codex_chatgpt_login" : "claude_native_login";
        await using var command = Command(connection, """
            SELECT payload_json FROM credential_registry
             WHERE host_id = $host AND source_instance_id = $instance AND generation = $generation;
            """, transaction, ("$host", host), ("$instance", instance), ("$generation", generation));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var record = JsonSerializer.Deserialize<CredentialRegistryRecordDto>(reader.GetString(0), CredentialRegistryJson);
            if (record?.Provider == provider && record.Kind == kind
                && record.Locator is { Adapter: "native-cli-store", EffectiveSource: "active" })
                records.Add(record);
        }
        return records;
    }

    private sealed record StoredProviderAccount(ProviderAccountBindingDto Binding, string InstanceId, bool IsAlias,
        bool RegistryConflict);
}
