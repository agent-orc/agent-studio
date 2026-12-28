using System.Text;

namespace AgentStudio.Secrets;

/// <summary>
/// Default <see cref="ISecretProvider"/>: validates input, applies the pure
/// version and access policies, persists through the configured
/// <see cref="ISecretStore"/>, and audits every attempt with its outcome. Values
/// are decrypted only by <see cref="GetForWorkloadAsync"/> and, for the platform's
/// own root material, <see cref="GetForPlatformAsync"/>.
/// </summary>
public sealed class SecretProvider : ISecretProvider
{
    public const int MaximumValueBytes = 64 * 1024;

    private readonly ISecretStore _store;
    private readonly SecretAuditLog _audit;
    private readonly SecretValueScrubber _scrubber;
    private readonly TimeProvider _clock;
    private readonly ILogger<SecretProvider> _logger;
    private readonly SecretProjectKeys _keys;

    public SecretProvider(ISecretStore store, SecretAuditLog audit, SecretValueScrubber scrubber, TimeProvider clock,
        ILogger<SecretProvider> logger, SecretProjectKeys? keys = null)
    {
        _keys = keys ?? SecretProjectKeys.Identity;
        _store = store;
        _audit = audit;
        _scrubber = scrubber;
        _clock = clock;
        _logger = logger;
    }

    public string StoreId => _store.StoreId;
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public Task<SecretRecord> PutAsync(SecretScope scope, string name, string value, SecretActor actor, CancellationToken ct = default)
        => WriteAsync(SecretAuditActions.Put, scope, name, value, actor,
            current => SecretVersionPolicy.Put(current, current?.Id ?? string.Empty, scope, name, actor, Now), ct);

    public Task<SecretRecord> RotateAsync(SecretScope scope, string name, string value, SecretActor actor, CancellationToken ct = default)
        => WriteAsync(SecretAuditActions.Rotate, scope, name, value, actor,
            current => SecretVersionPolicy.Rotate(current, new SecretReference(scope, name), actor, Now), ct);

    public async Task<SecretRecord> RevokeAsync(SecretScope scope, string name, int? version, SecretActor actor, CancellationToken ct = default)
    {
        var reference = new SecretReference(scope, SecretReference.ValidateName(name), version);
        return await AuditedAsync(SecretAuditActions.Revoke, reference, actor, null, null, async () =>
        {
            RequireHuman(actor, SecretAuditActions.Revoke);
            var before = await _store.FindAsync(scope, name, ct) ?? throw new SecretNotFoundException(reference.ToString());
            var after = await _store.UpdateAsync(scope, name, current => SecretVersionPolicy.Revoke(current, version, actor, Now), ct);
            return (after, ReferenceEquals(before, after) || before.Versions.SequenceEqual(after.Versions) ? "already-revoked" : "ok");
        });
    }

    public async Task DeleteAsync(SecretScope scope, string name, SecretActor actor, CancellationToken ct = default)
    {
        var reference = new SecretReference(scope, SecretReference.ValidateName(name));
        await AuditedAsync(SecretAuditActions.Delete, reference, actor, null, null, async () =>
        {
            RequireHuman(actor, SecretAuditActions.Delete);
            if (!await _store.DeleteAsync(scope, name, ct)) throw new SecretNotFoundException(reference.ToString());
            return (true, "ok");
        });
    }

    public Task EnsureWritableAsync(SecretScope scope, CancellationToken ct = default) => _store.EnsureWritableAsync(scope, ct);

    public async Task<SecretListing> ListAsync(SecretScope? scope = null, CancellationToken ct = default)
    {
        var listing = await _store.ListAsync(ct);
        if (scope is null) return listing;
        return new SecretListing(
            listing.Records.Where(record => record.ParsedScope == scope).ToList(),
            listing.Unreadable.Where(item => SecretScope.TryParse(item.Scope, out var claimed) && claimed == scope).ToList());
    }

    public Task<IReadOnlyList<SecretAuditEntry>> ReadAuditAsync(SecretScope? scope, int limit, CancellationToken ct = default)
        => Task.FromResult(_audit.Read(scope, limit));

    public async Task<ResolvedSecret> GetForWorkloadAsync(SecretReference reference, SecretWorkload workload, string purpose, CancellationToken ct = default)
    {
        var decision = SecretAccessPolicy.ForWorkload(reference, workload, purpose);
        if (!decision.Allowed)
        {
            // Only a validated purpose enters the audit; caller text is not trusted.
            Audit(SecretAuditActions.Resolve, reference, workload.Actor,
                SecretAccessPolicy.IsValidPurpose(purpose) ? purpose : null, workload, "denied:" + decision.Code);
            throw new SecretAccessDeniedException(decision.Code, decision.Reason);
        }

        return await AuditedAsync(SecretAuditActions.Resolve, reference, workload.Actor, purpose, workload, async () =>
        {
            SecretRecord? record = null;
            foreach (var candidate in _keys.LookupChain(reference.Scope))
            {
                record = await _store.FindAsync(candidate, reference.Name, ct);
                if (record is not null) break;
            }
            if (record is null) throw new SecretNotFoundException(reference.ToString());

            var version = SecretVersionPolicy.Select(record, reference.Version);
            var bytes = await _store.ReadValueAsync(record.ParsedScope, record.Name, version.Version, ct);
            string value;
            try { value = Encoding.UTF8.GetString(bytes); }
            finally { Array.Clear(bytes); }
            await _store.UpdateAsync(record.ParsedScope, record.Name,
                current => SecretVersionPolicy.MarkUsed(current, version.Version, workload, purpose, Now), ct);
            var resolved = new SecretReference(record.ParsedScope, record.Name, version.Version);
            _scrubber.Register(resolved, value);
            return (new ResolvedSecret(reference, resolved, value), "ok", version.Version);
        });
    }

    public Task<ResolvedSecret> GetForPlatformAsync(SecretReference reference, string purpose, CancellationToken ct = default)
    {
        if (reference.Scope != SecretScope.Workspace || !SecretAccessPolicy.IsPlatformReadable(reference.Name))
            throw new SecretAccessDeniedException("platform-scope-denied", "The platform reads only its own workspace-level secrets.");
        var platform = new SecretWorkload("platform", "studio-platform", SecretScope.Workspace.Key, null);
        return AuditedAsync(SecretAuditActions.Resolve, reference, platform.Actor, purpose, platform, async () =>
        {
            var record = await _store.FindAsync(reference.Scope, reference.Name, ct)
                         ?? throw new SecretNotFoundException(reference.ToString());
            var version = SecretVersionPolicy.Select(record, reference.Version);
            var bytes = await _store.ReadValueAsync(record.ParsedScope, record.Name, version.Version, ct);
            string value;
            try { value = Encoding.UTF8.GetString(bytes); }
            finally { Array.Clear(bytes); }
            await _store.UpdateAsync(record.ParsedScope, record.Name,
                current => SecretVersionPolicy.MarkUsed(current, version.Version, platform, purpose, Now), ct);
            var resolved = new SecretReference(record.ParsedScope, record.Name, version.Version);
            _scrubber.Register(resolved, value);
            return (new ResolvedSecret(reference, resolved, value), "ok", (int?)version.Version);
        });
    }

    private async Task<SecretRecord> WriteAsync(string action, SecretScope scope, string name, string value, SecretActor actor,
        Func<SecretRecord?, SecretRecord> transition, CancellationToken ct)
    {
        var reference = new SecretReference(scope, SecretReference.ValidateName(name));
        return await AuditedAsync(action, reference, actor, null, null, async () =>
        {
            RequireHuman(actor, action);
            var bytes = ValidateValue(value);
            try
            {
                var record = await _store.AppendVersionAsync(scope, name, bytes, transition, ct);
                return (record, "ok", (int?)record.Versions.Max(item => item.Version));
            }
            finally { Array.Clear(bytes); }
        });
    }

    private static byte[] ValidateValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
            throw new SecretValidationException("value-required", "A secret value is required.");
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > MaximumValueBytes)
        {
            Array.Clear(bytes);
            throw new SecretValidationException("value-too-large", $"A secret value may hold at most {MaximumValueBytes} bytes.");
        }
        return bytes;
    }

    /// <summary>Workloads only resolve. Management writes retain their human or service-account actor.</summary>
    private static void RequireHuman(SecretActor actor, string action)
    {
        if (actor.Kind is not (SecretActorKind.Human or SecretActorKind.ServiceAccount) || string.IsNullOrWhiteSpace(actor.Id))
            throw new SecretAccessDeniedException("human-required", $"A signed-in person or service account is required to {action} a secret.");
    }

    private Task<T> AuditedAsync<T>(string action, SecretReference reference, SecretActor actor, string? purpose,
        SecretWorkload? workload, Func<Task<(T Result, string Outcome)>> operation)
        => AuditedAsync(action, reference, actor, purpose, workload, async () =>
        {
            var (result, outcome) = await operation();
            return (result, outcome, reference.Version);
        });

    /// <summary>Runs one operation and audits it exactly once, whatever it throws.</summary>
    private async Task<T> AuditedAsync<T>(string action, SecretReference reference, SecretActor actor, string? purpose,
        SecretWorkload? workload, Func<Task<(T Result, string Outcome, int? Version)>> operation)
    {
        (T Result, string Outcome, int? Version) completed;
        try
        {
            completed = await operation();
        }
        catch (Exception ex)
        {
            Audit(action, reference, actor, purpose, workload, FailureOutcome(action, reference, ex));
            throw;
        }
        Audit(action, reference, actor, purpose, workload, completed.Outcome, completed.Version);
        return completed.Result;
    }

    private string FailureOutcome(string action, SecretReference reference, Exception exception)
    {
        switch (exception)
        {
            case SecretAccessDeniedException denied:
                return "denied:" + denied.Code;
            case SecretValidationException invalid:
                return "failed:" + invalid.Code;
            case SecretIntegrityException:
                _logger.LogError("Secret {Reference} failed an integrity check during {Action}: {Reason}", reference.Unpinned(), action, exception.Message);
                return "failed:integrity";
            case SecretKeyUnavailableException:
                _logger.LogError("Secret {Action} for {Reference} has no usable key-encryption key: {Reason}", action, reference.Unpinned(), exception.Message);
                return "failed:key-unavailable";
            case SecretBackendException backend:
                _logger.LogWarning("Secret {Action} for {Reference} failed at the selected backend: {Code}", action, reference.Unpinned(), backend.Code);
                return "failed:" + backend.Code;
            case OperationCanceledException:
                return "failed:cancelled";
            default:
                _logger.LogError(exception, "Secret {Action} for {Reference} failed unexpectedly", action, reference.Unpinned());
                return "failed:error";
        }
    }

    private void Audit(string action, SecretReference reference, SecretActor actor, string? purpose, SecretWorkload? workload,
        string outcome, int? version = null)
        => _audit.Append(new SecretAuditEntry
        {
            At = Now,
            Action = action,
            Actor = actor.ToString(),
            Scope = reference.Scope.Key,
            Reference = reference.Unpinned().ToString(),
            Version = version ?? reference.Version,
            Purpose = purpose,
            Workload = workload is null ? null : $"{workload.Kind}:{workload.Project}{(workload.Environment is null ? "" : "/" + workload.Environment)}",
            Outcome = outcome
        });
}
