using System.Text;
using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.Secrets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>Provider semantics over the built-in store: versions, rotation, revocation, resolution, audit and scrubbing.</summary>
public sealed class SecretProviderTests : IDisposable
{
    private static readonly SecretActor Owner = SecretActor.Human("first.owner");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "secret-provider-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 10, 19, 9, 0, 0, TimeSpan.Zero));
    private readonly SecretValueScrubber _scrubber;
    private readonly SecretAuditLog _audit;
    private readonly BuiltInSecretStore _store;
    private readonly SecretProvider _provider;
    private readonly SecretWorkload _stageDeploy = new(SecretWorkload.DeployJob, "stage-host", "memowikis", "stage", ["DATABASE_URL", "MAIL_KEY"]);

    public SecretProviderTests()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["Secrets:KeyFile"] = Path.Combine(_root, "keys", "secrets.kek"),
        }).Build();
        _scrubber = new SecretValueScrubber(_clock);
        _audit = new SecretAuditLog(configuration);
        _store = new BuiltInSecretStore(configuration, new ConfiguredKeyEncryptionKeySource(configuration, _ => null, _ => { }));
        _provider = new SecretProvider(_store, _audit, _scrubber, _clock, NullLogger<SecretProvider>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string NewValue() => "value-" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task Provisioning_reads_the_current_workspace_grant_and_denies_workloads()
    {
        var name = SecretProvisioningCredentialSource.TokenName;
        var source = new SecretProvisioningCredentialSource(_provider, new ConfigurationBuilder().Build());
        const string purpose = "github-repository-provision";
        var missing = await Assert.ThrowsAsync<RepositoryProvisioningException>(() => source.GetTokenAsync(purpose, default));
        Assert.Equal("missing-credential", missing.Code);

        var grant = NewValue();
        await _provider.PutAsync(SecretScope.Workspace, name, grant, Owner);
        Assert.Equal(grant, await source.GetTokenAsync(purpose, default));
        Assert.DoesNotContain(grant, _scrubber.Scrub("request failed: " + grant), StringComparison.Ordinal);
        Assert.Contains(_audit.Read(SecretScope.Workspace, 10), item => item.Purpose == purpose && item.Outcome == "ok");

        var workload = _stageDeploy with { DeclaredNames = [name] };
        var denied = await Assert.ThrowsAsync<SecretAccessDeniedException>(() => _provider.GetForWorkloadAsync(
            new SecretReference(SecretScope.ForEnvironment("memowikis", "stage"), name), workload, "deploy:stage"));
        Assert.Equal("platform-secret", denied.Code);

        var rotated = NewValue();
        await _provider.RotateAsync(SecretScope.Workspace, name, rotated, Owner);
        Assert.Equal(rotated, await source.GetTokenAsync("github-repository-rollback", default));
        await _provider.RevokeAsync(SecretScope.Workspace, name, null, Owner);
        var revoked = await Assert.ThrowsAsync<RepositoryProvisioningException>(() => source.GetTokenAsync(purpose, default));
        Assert.Equal("missing-credential", revoked.Code);
    }

    [Fact]
    public async Task Rotation_keeps_the_old_version_until_revoke_and_records_who_and_when()
    {
        var scope = SecretScope.ForEnvironment("memowikis", "stage");
        var (first, second) = (NewValue(), NewValue());
        await _provider.PutAsync(scope, "DATABASE_URL", first, Owner);
        _clock.Advance(TimeSpan.FromDays(30));
        var rotated = await _provider.RotateAsync(scope, "DATABASE_URL", second, SecretActor.Human("second.admin"));

        Assert.Equal(_clock.GetUtcNow().UtcDateTime, rotated.RotatedAt);
        Assert.Equal("human:second.admin", rotated.RotatedBy);
        Assert.Equal("human:first.owner", rotated.CreatedBy);
        Assert.Equal(second, (await Resolve("secret://memowikis/stage/DATABASE_URL")).Value);
        Assert.Equal(first, (await Resolve("secret://memowikis/stage/DATABASE_URL@1")).Value);

        await _provider.RevokeAsync(scope, "DATABASE_URL", 1, Owner);
        await Assert.ThrowsAsync<SecretRevokedException>(() => Resolve("secret://memowikis/stage/DATABASE_URL@1"));
        Assert.Equal(second, (await Resolve("secret://memowikis/stage/DATABASE_URL")).Value);

        var record = Assert.Single((await _provider.ListAsync(scope)).Records);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, record.LastUsedAt);
        Assert.Equal("workload:stage-host", record.LastUsedBy);
        Assert.Equal("deploy:stage", record.LastUsedPurpose);
    }

    [Fact]
    public async Task Put_on_an_existing_secret_replaces_it_and_revokes_earlier_versions()
    {
        var scope = SecretScope.ForProject("memowikis");
        var replacement = NewValue();
        await _provider.PutAsync(scope, "MAIL_KEY", NewValue(), Owner);
        await _provider.PutAsync(scope, "MAIL_KEY", replacement, Owner);

        await Assert.ThrowsAsync<SecretRevokedException>(() => Resolve("secret://memowikis/MAIL_KEY@1"));
        Assert.Equal(replacement, (await Resolve("secret://memowikis/MAIL_KEY")).Value);
    }

    [Fact]
    public async Task Revoking_every_version_stops_issuance_and_delete_removes_the_secret()
    {
        var scope = SecretScope.Workspace;
        await _provider.PutAsync(scope, "MAIL_KEY", NewValue(), Owner);
        var revoked = await _provider.RevokeAsync(scope, "MAIL_KEY", null, Owner);
        Assert.Null(SecretVersionPolicy.CurrentVersion(revoked));
        await Assert.ThrowsAsync<SecretRevokedException>(() => Resolve("secret://workspace/MAIL_KEY"));

        await _provider.DeleteAsync(scope, "MAIL_KEY", Owner);
        Assert.Empty((await _provider.ListAsync()).Records);
        await Assert.ThrowsAsync<SecretNotFoundException>(() => Resolve("secret://workspace/MAIL_KEY"));
        await Assert.ThrowsAsync<SecretNotFoundException>(() => _provider.DeleteAsync(scope, "MAIL_KEY", Owner));
    }

    [Fact]
    public async Task Deeper_scopes_inherit_and_override()
    {
        var (workspace, prod) = (NewValue(), NewValue());
        await _provider.PutAsync(SecretScope.Workspace, "MAIL_KEY", workspace, Owner);
        await _provider.PutAsync(SecretScope.ForEnvironment("memowikis", "prod"), "MAIL_KEY", prod, Owner);
        var prodDeploy = _stageDeploy with { Environment = "prod" };

        var inherited = await Resolve("secret://memowikis/stage/MAIL_KEY");
        Assert.Equal(workspace, inherited.Value);
        Assert.Equal("secret://workspace/MAIL_KEY@1", inherited.Resolved.ToString());
        var overridden = await _provider.GetForWorkloadAsync(SecretReference.Parse("secret://memowikis/prod/MAIL_KEY"), prodDeploy, "deploy:prod");
        Assert.Equal(prod, overridden.Value);
        Assert.Equal("secret://memowikis/prod/MAIL_KEY@1", overridden.Resolved.ToString());
    }

    [Fact]
    public async Task Resolution_outside_the_workload_scope_is_denied_and_audited()
    {
        await _provider.PutAsync(SecretScope.ForEnvironment("memowikis", "prod"), "DATABASE_URL", NewValue(), Owner);
        await _provider.PutAsync(SecretScope.ForProject("other"), "DATABASE_URL", NewValue(), Owner);

        Assert.Equal("environment-scope-denied",
            (await Assert.ThrowsAsync<SecretAccessDeniedException>(() => Resolve("secret://memowikis/prod/DATABASE_URL"))).Code);
        Assert.Equal("project-scope-denied",
            (await Assert.ThrowsAsync<SecretAccessDeniedException>(() => Resolve("secret://other/DATABASE_URL"))).Code);
        Assert.Equal("reference-not-declared",
            (await Assert.ThrowsAsync<SecretAccessDeniedException>(() => Resolve("secret://memowikis/stage/STRIPE_KEY"))).Code);

        var outcomes = _audit.Read(null, 10).Where(entry => entry.Action == SecretAuditActions.Resolve).Select(entry => entry.Outcome).ToList();
        Assert.Equal(["denied:reference-not-declared", "denied:project-scope-denied", "denied:environment-scope-denied"], outcomes);
    }

    [Fact]
    public void Refusals_merge_only_when_actor_reference_and_outcome_match_and_the_window_is_open()
    {
        SecretAuditEntry Refusal(string actor, string reference) => new()
        {
            At = _clock.GetUtcNow().UtcDateTime, Action = SecretAuditActions.Rotate, Actor = actor, Scope = "workspace",
            Reference = reference, Outcome = "denied:role-denied"
        };

        _audit.AppendRefusal(Refusal("human:viewer.one", "secret://workspace/MAIL"));
        _clock.Advance(TimeSpan.FromSeconds(20));
        _audit.AppendRefusal(Refusal("human:viewer.one", "secret://workspace/MAIL"));
        _audit.AppendRefusal(Refusal("human:viewer.two", "secret://workspace/MAIL"));
        _audit.AppendRefusal(Refusal("human:viewer.one", "secret://workspace/OTHER"));
        _clock.Advance(TimeSpan.FromSeconds(20));
        var lastMerged = _clock.GetUtcNow().UtcDateTime;
        _audit.AppendRefusal(Refusal("human:viewer.one", "secret://workspace/MAIL"));
        Assert.Equal(3, _audit.Read(null, 10).Count);

        _clock.Advance(SecretAuditLog.RefusalMergeWindow);
        _audit.AppendRefusal(Refusal("human:viewer.one", "secret://workspace/MAIL"));

        var entries = _audit.Read(null, 10);
        Assert.Equal(
        [
            ("human:viewer.one", "secret://workspace/MAIL", (int?)null),
            ("human:viewer.one", "secret://workspace/MAIL", 2),
            ("human:viewer.one", "secret://workspace/OTHER", null),
            ("human:viewer.two", "secret://workspace/MAIL", null),
            ("human:viewer.one", "secret://workspace/MAIL", null),
        ], entries.Select(entry => (entry.Actor, entry.Reference, entry.Repeated)));
        Assert.Equal(lastMerged, entries[1].At);
    }

    [Fact]
    public async Task Workloads_cannot_write_and_people_cannot_resolve()
    {
        Assert.Equal("human-required", (await Assert.ThrowsAsync<SecretAccessDeniedException>(() =>
            _provider.PutAsync(SecretScope.Workspace, "MAIL_KEY", NewValue(), SecretActor.Workload("stage-host")))).Code);
        Assert.Equal("human-required", (await Assert.ThrowsAsync<SecretAccessDeniedException>(() =>
            _provider.RevokeAsync(SecretScope.Workspace, "MAIL_KEY", null, SecretActor.Workload("stage-host")))).Code);
        Assert.Equal([("revoke", "denied:human-required"), ("put", "denied:human-required")],
            _audit.Read(null, 10).Select(entry => (entry.Action, entry.Outcome)));
        Assert.DoesNotContain(typeof(ISecretProvider).GetMethods(), method =>
            method.GetParameters().Any(parameter => parameter.ParameterType == typeof(SecretActor))
            && method.ReturnType.GenericTypeArguments.Any(type => type == typeof(ResolvedSecret)));
    }

    [Fact]
    public async Task Every_operation_is_audited_with_actor_scope_reference_purpose_and_outcome_but_no_value()
    {
        var scope = SecretScope.ForEnvironment("memowikis", "stage");
        var (first, second) = (NewValue(), NewValue());
        await _provider.PutAsync(scope, "DATABASE_URL", first, Owner);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _provider.RotateAsync(scope, "DATABASE_URL", second, Owner);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Resolve("secret://memowikis/stage/DATABASE_URL");
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _provider.RevokeAsync(scope, "DATABASE_URL", 1, Owner);
        await Assert.ThrowsAsync<SecretNotFoundException>(() => _provider.RotateAsync(scope, "MISSING", NewValue(), Owner));

        var entries = _audit.Read(null, 50).Reverse().ToList();
        Assert.Equal(["put", "rotate", "resolve", "revoke", "rotate"], entries.Select(entry => entry.Action));
        Assert.Equal(["ok", "ok", "ok", "ok", "failed:secret-not-found"], entries.Select(entry => entry.Outcome));
        Assert.Equal([1, 2, 2, 1, (int?)null], entries.Select(entry => entry.Version));
        var resolve = entries[2];
        Assert.Equal("workload:stage-host", resolve.Actor);
        Assert.Equal("memowikis/stage", resolve.Scope);
        Assert.Equal("secret://memowikis/stage/DATABASE_URL", resolve.Reference);
        Assert.Equal("deploy:stage", resolve.Purpose);
        Assert.Equal("deploy-job:memowikis/stage", resolve.Workload);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime.AddMinutes(-1), resolve.At);
        Assert.Equal("human:first.owner", entries[0].Actor);

        var raw = string.Join("\n", Directory.EnumerateFiles(Path.Combine(_root, "workspace"), "*.jsonl", SearchOption.AllDirectories)
            .Select(File.ReadAllText));
        Assert.DoesNotContain(first, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(second, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(first, JsonSerializer.Serialize(await _provider.ListAsync()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resolved_values_are_scrubbed_from_workload_output_verbatim_by_line_and_in_base64()
    {
        var pem = "line-one-" + Guid.NewGuid().ToString("N") + "\nline-two-" + Guid.NewGuid().ToString("N");
        await _provider.PutAsync(SecretScope.ForEnvironment("memowikis", "stage"), "DATABASE_URL", pem, Owner);
        Assert.Equal(pem, Assert.IsType<string>(_scrubber.Scrub(pem)));

        await Resolve("secret://memowikis/stage/DATABASE_URL");
        var lines = pem.Split('\n');
        var output = $"connecting with {pem}; second {lines[1]}; encoded {Convert.ToBase64String(Encoding.UTF8.GetBytes(pem))}";
        var scrubbed = _scrubber.Scrub(output);

        Assert.DoesNotContain(lines[0], scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain(lines[1], scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(pem)), scrubbed, StringComparison.Ordinal);
        Assert.Contains("[secret:secret://memowikis/stage/DATABASE_URL]", scrubbed, StringComparison.Ordinal);

        _clock.Advance(TimeSpan.FromHours(25));
        Assert.Equal(output, _scrubber.Scrub(output));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task A_secret_with_a_final_newline_is_masked_in_single_line_output(string ending)
    {
        var line = NewValue();
        await _provider.PutAsync(SecretScope.ForEnvironment("memowikis", "stage"), "DATABASE_URL", line + ending, Owner);
        await Resolve("secret://memowikis/stage/DATABASE_URL");

        Assert.Equal("output: [secret:secret://memowikis/stage/DATABASE_URL]", _scrubber.Scrub("output: " + line));
    }

    [Fact]
    public async Task Values_are_validated_before_anything_is_stored()
    {
        Assert.Equal("value-required", (await Assert.ThrowsAsync<SecretValidationException>(() =>
            _provider.PutAsync(SecretScope.Workspace, "MAIL_KEY", "", Owner))).Code);
        Assert.Equal("value-too-large", (await Assert.ThrowsAsync<SecretValidationException>(() =>
            _provider.PutAsync(SecretScope.Workspace, "MAIL_KEY", new string('x', SecretProvider.MaximumValueBytes + 1), Owner))).Code);
        Assert.Equal("invalid-name", (await Assert.ThrowsAsync<SecretValidationException>(() =>
            _provider.PutAsync(SecretScope.Workspace, "../escape", NewValue(), Owner))).Code);
        Assert.Empty((await _provider.ListAsync()).Records);
    }

    [Fact]
    public async Task A_version_revoked_after_selection_is_refused_by_the_store()
    {
        var scope = SecretScope.ForEnvironment("memowikis", "stage");
        await _provider.PutAsync(scope, "DATABASE_URL", NewValue(), Owner);
        var racing = new RacingStore(_store, beforeRead: () => _provider.RevokeAsync(scope, "DATABASE_URL", null, Owner));
        var provider = new SecretProvider(racing, _audit, _scrubber, _clock, NullLogger<SecretProvider>.Instance);

        await Assert.ThrowsAsync<SecretRevokedException>(() =>
            provider.GetForWorkloadAsync(SecretReference.Parse("secret://memowikis/stage/DATABASE_URL"), _stageDeploy, "deploy:stage"));
        Assert.Equal(0, _scrubber.Count);
        Assert.Equal("failed:secret-revoked", _audit.Read(null, 1).Single().Outcome);
    }

    [Fact]
    public async Task Replacement_after_read_refuses_the_old_value_before_issuance()
    {
        var scope = SecretScope.ForEnvironment("memowikis", "stage");
        await _provider.PutAsync(scope, "DATABASE_URL", NewValue(), Owner);
        var replacement = NewValue();
        var racing = new RacingStore(_store, afterRead: () => _provider.PutAsync(scope, "DATABASE_URL", replacement, Owner));
        var provider = new SecretProvider(racing, _audit, _scrubber, _clock, NullLogger<SecretProvider>.Instance);

        await Assert.ThrowsAsync<SecretRevokedException>(() =>
            provider.GetForWorkloadAsync(SecretReference.Parse("secret://memowikis/stage/DATABASE_URL"), _stageDeploy, "deploy:stage"));

        Assert.Equal(0, _scrubber.Count);
        Assert.Equal("failed:secret-revoked", _audit.Read(null, 1).Single().Outcome);
        Assert.Null((await _store.FindAsync(scope, "DATABASE_URL", default))!.LastUsedAt);
        Assert.Equal(replacement, (await Resolve("secret://memowikis/stage/DATABASE_URL")).Value);
    }

    [Fact]
    public async Task Unexpected_store_failures_and_invalid_values_are_audited()
    {
        var provider = new SecretProvider(new FailingStore(), _audit, _scrubber, _clock, NullLogger<SecretProvider>.Instance);

        await Assert.ThrowsAsync<IOException>(() => provider.PutAsync(SecretScope.Workspace, "MAIL_KEY", NewValue(), Owner));
        await Assert.ThrowsAsync<IOException>(() => provider.RevokeAsync(SecretScope.Workspace, "MAIL_KEY", null, Owner));
        await Assert.ThrowsAsync<SecretValidationException>(() => provider.PutAsync(SecretScope.Workspace, "MAIL_KEY", "", Owner));

        Assert.Equal(
            [("put", "failed:value-required"), ("revoke", "failed:error"), ("put", "failed:error")],
            _audit.Read(null, 10).Select(entry => (entry.Action, entry.Outcome)));
    }

    private Task<ResolvedSecret> Resolve(string reference)
        => _provider.GetForWorkloadAsync(SecretReference.Parse(reference), _stageDeploy, "deploy:stage");

    private sealed class RacingStore(ISecretStore inner, Func<Task>? beforeRead = null, Func<Task>? afterRead = null) : ISecretStore
    {
        public string StoreId => inner.StoreId;
        public Task<SecretListing> ListAsync(CancellationToken ct) => inner.ListAsync(ct);
        public Task<SecretRecord?> FindAsync(SecretScope s, string n, CancellationToken ct) => inner.FindAsync(s, n, ct);

        public Task<SecretRecord> AppendVersionAsync(SecretScope s, string n, ReadOnlyMemory<byte> value,
            Func<SecretRecord?, SecretRecord> transition, CancellationToken ct) => inner.AppendVersionAsync(s, n, value, transition, ct);

        public Task<SecretRecord> UpdateAsync(SecretScope s, string n, Func<SecretRecord, SecretRecord> transition, CancellationToken ct)
            => inner.UpdateAsync(s, n, transition, ct);

        public async Task<byte[]> ReadValueAsync(SecretScope s, string n, int version, CancellationToken ct)
        {
            if (beforeRead is not null) await beforeRead();
            var bytes = await inner.ReadValueAsync(s, n, version, ct);
            if (afterRead is not null) await afterRead();
            return bytes;
        }

        public Task<bool> DeleteAsync(SecretScope s, string n, CancellationToken ct) => inner.DeleteAsync(s, n, ct);
        public Task EnsureWritableAsync(SecretScope s, CancellationToken ct) => inner.EnsureWritableAsync(s, ct);
    }

    private sealed class FailingStore : ISecretStore
    {
        public string StoreId => "failing";
        public Task<SecretListing> ListAsync(CancellationToken ct) => throw new IOException("disk unavailable");
        public Task<SecretRecord?> FindAsync(SecretScope scope, string name, CancellationToken ct) => throw new IOException("disk unavailable");

        public Task<SecretRecord> AppendVersionAsync(SecretScope scope, string name, ReadOnlyMemory<byte> value,
            Func<SecretRecord?, SecretRecord> transition, CancellationToken ct) => throw new IOException("disk unavailable");

        public Task<SecretRecord> UpdateAsync(SecretScope scope, string name, Func<SecretRecord, SecretRecord> transition, CancellationToken ct)
            => throw new IOException("disk unavailable");

        public Task<byte[]> ReadValueAsync(SecretScope scope, string name, int version, CancellationToken ct) => throw new IOException("disk unavailable");
        public Task<bool> DeleteAsync(SecretScope scope, string name, CancellationToken ct) => throw new IOException("disk unavailable");
        public Task EnsureWritableAsync(SecretScope scope, CancellationToken ct) => throw new IOException("disk unavailable");
    }
}
