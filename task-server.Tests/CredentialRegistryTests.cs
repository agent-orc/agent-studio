using AgentStudio.Security;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Xunit;

namespace TaskServer.Tests;

public sealed class CredentialRegistryTests
{
    [Fact]
    public async Task Deploy_key_registration_metadata_round_trips_without_secret_material()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var now = new DateTimeOffset(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            new ManualTimeProvider(now));
        await store.InitializeAsync();
        var record = Fixture("github_deploy_key") with {
            GitHubKeyId = 12345, ProvisioningCredentialId = "workstation-oauth-record",
            RepositoryPurpose = "workspace", RepositoryWriteGrant = true
        };
        await store.UpsertCredentialRegistryAsync(new(record, "instance-a", null,
            now.UtcDateTime), "test", default);

        var stored = Assert.Single(await store.ListCredentialRegistryAsync(default));
        Assert.Equal(12345, stored.GitHubKeyId);
        Assert.Equal("workstation-oauth-record", stored.ProvisioningCredentialId);
        Assert.Equal("workspace", stored.RepositoryPurpose);
        Assert.True(stored.RepositoryWriteGrant);
        Assert.DoesNotContain("fixture-secret", JsonSerializer.Serialize(stored));
    }

    [Fact]
    public async Task GitHub_relationship_cannot_be_attached_to_an_unrelated_credential_kind()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var now = new DateTimeOffset(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            new ManualTimeProvider(now));
        await store.InitializeAsync();
        var invalid = Fixture("claude_oauth_token") with { GitHubKeyId = 12345 };

        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertCredentialRegistryAsync(
            new(invalid, "instance-a", null, now.UtcDateTime), "test", default));
        Assert.Empty(await store.ListCredentialRegistryAsync(default));
    }

    [Fact]
    public async Task Every_catalogued_kind_round_trips_unknown_dates_and_bindings_without_values()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var now = new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            new ManualTimeProvider(now));
        await store.InitializeAsync();

        foreach (var kind in CredentialRegistryProtocol.Kinds)
            await store.UpsertCredentialRegistryAsync(new CredentialRegistryObservationRequest(
                Fixture(kind), "host-instance-a", null, now.UtcDateTime), "test", default);

        var records = await store.ListCredentialRegistryAsync(default);
        Assert.Equal(10, records.Count);
        Assert.All(records, record =>
        {
            Assert.Null(record.CreatedAt);
            Assert.Null(record.ExpiresAt);
            Assert.Equal("owner", record.Owner);
            Assert.Single(record.Bindings);
            Assert.DoesNotContain("fixture-secret", JsonSerializer.Serialize(record));
        });
    }

    [Fact]
    public async Task Old_generation_and_old_instance_cannot_replace_new_observation()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var now = new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            new ManualTimeProvider(now));
        await store.InitializeAsync();
        await RegisterSourceAsync(store, "instance-a");
        var first = Fixture("claude_oauth_token");
        await store.UpsertCredentialRegistryAsync(new(first, "instance-a", null, now.UtcDateTime), "test", default);
        await RegisterSourceAsync(store, "instance-b");
        var second = first with { Generation = "generation-b", Supersedes = first.Generation };
        await store.UpsertCredentialRegistryAsync(new(second, "instance-b", first.Generation,
            now.AddMinutes(1).UtcDateTime), "test", default);
        await Assert.ThrowsAsync<TaskServerConflictException>(() => store.UpsertCredentialRegistryAsync(
            new(first, "instance-a", null, now.AddMinutes(2).UtcDateTime), "test", default));
        await Assert.ThrowsAsync<TaskServerConflictException>(() => store.UpsertCredentialRegistryAsync(
            new(second, "instance-a", second.Generation, now.AddMinutes(2).UtcDateTime), "test", default));
        await store.RegisterRunnerAsync("other-service", new RegisterRunnerRequest(
            "other-service", "host", "instance-a", "1.0", TaskServerProtocol.Current,
            [ReviewCapabilities.ReviewExecutor]), "test", default);
        var third = second with { Generation = "generation-c", Supersedes = second.Generation };
        var staleInstance = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.UpsertCredentialRegistryAsync(
            new(third, "instance-a", second.Generation, now.AddMinutes(2).UtcDateTime), "test", default));
        Assert.Equal("stale-credential-instance", staleInstance.Code);
        await RegisterSourceAsync(store, "instance-a");
        var reopened = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            new ManualTimeProvider(now));
        await reopened.InitializeAsync();
        var reRegisteredStaleInstance = await Assert.ThrowsAsync<TaskServerConflictException>(() => reopened.UpsertCredentialRegistryAsync(
            new(third, "instance-a", second.Generation, now.AddMinutes(2).UtcDateTime), "test", default));
        Assert.Equal("stale-credential-instance", reRegisteredStaleInstance.Code);
        Assert.Equal("generation-b", Assert.Single(await reopened.ListCredentialRegistryAsync(default)).Generation);
    }

    [Fact]
    public async Task New_generation_with_older_observation_cannot_replace_current_metadata()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var now = new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            new ManualTimeProvider(now));
        await store.InitializeAsync();
        var first = Fixture("claude_oauth_token");
        await store.UpsertCredentialRegistryAsync(new(first, "instance-a", null, now.UtcDateTime), "test", default);
        var second = first with { Generation = "generation-b", Supersedes = first.Generation };
        var conflict = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.UpsertCredentialRegistryAsync(
            new(second, "instance-a", first.Generation, now.AddMinutes(-1).UtcDateTime), "test", default));
        Assert.Equal("stale-credential-observation", conflict.Code);
        Assert.Equal(first.Generation, Assert.Single(await store.ListCredentialRegistryAsync(default)).Generation);
    }

    [Fact]
    public async Task Restarted_instance_refreshes_an_unchanged_generation_after_handoff()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var now = new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            new ManualTimeProvider(now));
        await store.InitializeAsync();
        await RegisterSourceAsync(store, "instance-a");
        var record = Fixture("claude_native_login");
        await store.UpsertCredentialRegistryAsync(new(record, "instance-a", null, now.UtcDateTime), "test", default);

        // A daemon restart keeps the native store, so the generation is unchanged.
        await RegisterSourceAsync(store, "instance-b");
        await store.UpsertCredentialRegistryAsync(new(record, "instance-b", record.Generation,
            now.AddSeconds(30).UtcDateTime), "test", default);
        await store.UpsertCredentialRegistryAsync(new(record, "instance-b", record.Generation,
            now.AddSeconds(60).UtcDateTime), "test", default);

        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.UpsertCredentialRegistryAsync(
            new(record, "instance-a", record.Generation, now.AddSeconds(90).UtcDateTime), "test", default));
        Assert.Equal("stale-credential-instance", stale.Code);
        Assert.Equal(record.Generation, Assert.Single(await store.ListCredentialRegistryAsync(default)).Generation);
    }

    [Fact]
    public async Task Unregistered_instance_cannot_take_over_a_credential_generation()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var now = new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            new ManualTimeProvider(now));
        await store.InitializeAsync();
        var first = Fixture("claude_oauth_token");
        await store.UpsertCredentialRegistryAsync(new(first, "instance-a", null, now.UtcDateTime), "test", default);
        var second = first with { Generation = "generation-b", Supersedes = first.Generation };
        var conflict = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.UpsertCredentialRegistryAsync(
            new(second, "instance-b", first.Generation, now.AddMinutes(1).UtcDateTime), "test", default));
        Assert.Equal("stale-credential-instance", conflict.Code);
        Assert.Equal(first.Generation, Assert.Single(await store.ListCredentialRegistryAsync(default)).Generation);
    }

    [Fact]
    public async Task Credential_bearing_locator_is_rejected_before_storage()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var now = new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            new ManualTimeProvider(now));
        await store.InitializeAsync();
        var record = Fixture("github_https_token") with
        {
            Locator = new CredentialLocatorDto("credential-helper", "https://[redacted]@example.invalid/repo", "active"),
        };
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertCredentialRegistryAsync(
            new(record, "instance-a", null, now.UtcDateTime), "test", default));
        Assert.Empty(await store.ListCredentialRegistryAsync(default));
    }

    [Fact]
    public void Unknown_secret_field_is_rejected_by_the_registry_wire_contract()
    {
        var json = JsonSerializer.Serialize(Fixture("provider_api_key"));
        json = json.Insert(json.Length - 1, ",\"secretValue\":\"[redacted]\"");
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CredentialRegistryRecordDto>(json));
    }

    [Fact]
    public async Task Account_binding_uses_only_role_local_registry_evidence_for_the_same_generation()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var options = Options.Create(new TaskServerOptions { DataDirectory = temp.Path });
        var clock = new ManualTimeProvider(now);
        var store = new TaskServerStore(options, clock);
        await store.InitializeAsync();
        await RegisterSourceAsync(store, "instance-a");
        var digest = ProviderAccountDigest.Create("claude", "fixture-observed");
        var registryDigest = ProviderAccountDigest.Create("claude", "fixture-registry");
        var registry = Fixture("claude_native_login") with
        {
            Provider = "claude",
            Generation = "native-cli-store:100",
            AccountRef = registryDigest,
            Locator = new("native-cli-store", "private-locator", "active")
        };
        await store.UpsertCredentialRegistryAsync(new(registry, "instance-a", null, now.UtcDateTime), "test", default);
        var claim = new HostQuotaClaimRequest("instance-a", "claude", digest, new(digest, registry.Generation));
        Assert.Equal(ProviderAccountDigest.Create("claude", null),
            await store.ObserveProviderAccountAsync("credential-source", claim, default));

        var reopened = new TaskServerStore(options, clock);
        await reopened.InitializeAsync();
        var binding = Assert.Single(await reopened.ListProviderAccountBindingsAsync(default));
        Assert.True(binding.RegistryMatched);
        Assert.Equal("unknown", binding.Confidence);
        Assert.Equal(digest, binding.ObservedAccountDigest);
        Assert.DoesNotContain(registryDigest, JsonSerializer.Serialize(binding));
        Assert.DoesNotContain("private-locator", JsonSerializer.Serialize(binding));
        Assert.Equal(binding.SubscriptionKey, await reopened.ObserveProviderAccountAsync("credential-source",
            claim with { Account = new(digest, "native-cli-store:200") }, default));
        Assert.False(Assert.Single(await reopened.ListProviderAccountBindingsAsync(default)).RegistryMatched);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Contradictory_registry_evidence_revokes_a_confirmed_alias_before_the_next_quota_claim(
        bool refreshed, bool afterMatchingRefresh, bool guidedRenewal)
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var options = Options.Create(new TaskServerOptions { DataDirectory = temp.Path });
        var store = new TaskServerStore(options, clock);
        await store.InitializeAsync();
        await RegisterSourceAsync(store, "instance-a");
        var alias = ProviderAccountDigest.Create("claude", "fixture-alias");
        var original = ProviderAccountDigest.Create("claude", "fixture-original");
        var replacement = ProviderAccountDigest.Create("claude", "fixture-replacement");
        var fallback = ProviderAccountDigest.Create("claude", null);
        var registry = Fixture("claude_native_login") with
        {
            Provider = "claude",
            Generation = "native-cli-store:100",
            AccountRef = original
        };
        await store.UpsertCredentialRegistryAsync(new(registry, "instance-a", null, clock.GetUtcNow().UtcDateTime),
            "test", default);
        var claim = new HostQuotaClaimRequest("instance-a", "claude", fallback, new(alias, registry.Generation, true));
        Assert.Equal(fallback, await store.ObserveProviderAccountAsync("credential-source", claim, default));
        var pending = Assert.Single(await store.ListProviderAccountBindingsAsync(default));
        var (session, factor) = await StepUpOwnerAsync(store, clock);
        var confirmed = await store.ConfirmProviderAccountAsync("credential-source", "claude",
            new(pending.Revision, original), session, default);
        Assert.Equal(original, await store.ObserveProviderAccountAsync("credential-source", claim, default));

        IReadOnlyList<CredentialAccountNoticeDto>? uncheckedNotices = null;
        if (afterMatchingRefresh)
        {
            var matching = registry with { Generation = "native-cli-store:150", Supersedes = registry.Generation };
            await store.UpsertCredentialRegistryAsync(new(matching, "instance-a",
                registry.Generation, clock.GetUtcNow().UtcDateTime), "test", default);
            Assert.Equal(original, await store.ReadBoundProviderQuotaKeyAsync("credential-source", "instance-a",
                "claude", default));
            Assert.Empty((await store.GetCredentialViewAsync("owner", default)).AccountNotices!);
            Assert.Equal(original, await store.ObserveProviderAccountAsync("credential-source",
                claim with { Account = new(null, matching.Generation) }, default));
            Assert.Empty((await store.GetCredentialViewAsync("owner", default)).AccountNotices!);
            var uncheckedRefresh = matching with
            {
                AccountRef = null, Generation = "native-cli-store:175", Supersedes = matching.Generation,
            };
            clock.Advance(TimeSpan.FromSeconds(1));
            if (guidedRenewal)
            {
                await CompleteNativeRenewalAsync(store, matching, uncheckedRefresh.Generation, clock);
                uncheckedRefresh = Assert.Single(await store.ListCredentialRegistryAsync(default));
                Assert.Null(uncheckedRefresh.AccountRef);
            }
            else
                await store.UpsertCredentialRegistryAsync(new(uncheckedRefresh, "instance-a",
                    matching.Generation, clock.GetUtcNow().UtcDateTime), "test", default);
            Assert.Equal(original, await store.ReadBoundProviderQuotaKeyAsync("credential-source", "instance-a",
                "claude", default));
            uncheckedNotices = (await store.GetCredentialViewAsync("owner", default)).AccountNotices;
            registry = uncheckedRefresh;
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        var changed = registry with
        {
            AccountRef = replacement,
            Generation = refreshed ? "native-cli-store:200" : registry.Generation,
            Supersedes = refreshed ? registry.Generation : null
        };
        await store.UpsertCredentialRegistryAsync(new(changed, "instance-a",
            registry.Generation, clock.GetUtcNow().UtcDateTime), "test", default);
        var reopened = new TaskServerStore(options, clock);
        await reopened.InitializeAsync();
        var invalidated = Assert.Single(await reopened.ListProviderAccountBindingsAsync(default));
        Assert.Equal(fallback, await reopened.ReadBoundProviderQuotaKeyAsync("credential-source", "instance-a",
            "claude", default));
        if (afterMatchingRefresh)
            Assert.Equal("recheck-unavailable", Assert.Single(uncheckedNotices!).Status);
        Assert.Equal(fallback, await reopened.ObserveProviderAccountAsync("credential-source", claim, default));
        Assert.Equal("unknown", invalidated.Confidence);
        Assert.True(invalidated.RequiresReconfirmation);
        Assert.Equal(changed.Generation, invalidated.Generation);
        Assert.Equal(fallback, invalidated.SubscriptionKey);
        Assert.NotEqual(confirmed.Revision, invalidated.Revision);
        Assert.Equal(new CredentialAccountNoticeDto("host", "credential-source", "claude", "confirmation-required"),
            Assert.Single((await reopened.GetCredentialViewAsync("owner", default)).AccountNotices!));
        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() => reopened.ConfirmProviderAccountAsync(
            "credential-source", "claude", new(confirmed.Revision, original), session, default));
        Assert.Equal("stale-account-binding", stale.Code);

        clock.Advance(TimeSpan.FromSeconds(30));
        await reopened.VerifyStudioStepUpAsync(session,
            SecondFactorCodes.CurrentTotp(factor, clock.GetUtcNow().UtcDateTime), default);
        var current = Assert.Single(await reopened.ListProviderAccountBindingsAsync(default));
        var contradicted = await Assert.ThrowsAsync<TaskServerConflictException>(() => reopened.ConfirmProviderAccountAsync(
            "credential-source", "claude", new(current.Revision, original), session, default));
        Assert.Equal("account-confirmation-conflict", contradicted.Code);
        var reconfirmed = await reopened.ConfirmProviderAccountAsync(
            "credential-source", "claude", new(current.Revision, replacement), session, default);
        Assert.False(reconfirmed.RequiresReconfirmation);
        if (refreshed)
            Assert.Equal(fallback, await reopened.ObserveProviderAccountAsync("credential-source", claim, default));
        Assert.Equal(replacement, await reopened.ObserveProviderAccountAsync("credential-source",
            claim with { Account = new(alias, changed.Generation, true) }, default));
        Assert.Empty((await reopened.GetCredentialViewAsync("owner", default)).AccountNotices!);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Replacement_instance_needs_account_evidence_to_reuse_confirmed_quota_key(
        bool confirmedAlias, bool registryIdentifiesAccount)
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var options = Options.Create(new TaskServerOptions { DataDirectory = temp.Path });
        var store = new TaskServerStore(options, clock);
        await store.InitializeAsync();
        await RegisterSourceAsync(store, "instance-a");
        var alias = confirmedAlias ? ProviderAccountDigest.Create("claude", "fixture-alias") : null;
        var canonical = ProviderAccountDigest.Create("claude", "fixture-original");
        var fallback = ProviderAccountDigest.Create("claude", null);
        var claim = new HostQuotaClaimRequest("instance-a", "claude", fallback,
            new(alias, "native-cli-store:100", confirmedAlias));
        await store.ObserveProviderAccountAsync("credential-source", claim, default);
        var pending = Assert.Single(await store.ListProviderAccountBindingsAsync(default));
        var (session, _) = await StepUpOwnerAsync(store, clock);
        await store.ConfirmProviderAccountAsync("credential-source", "claude",
            new(pending.Revision, canonical), session, default);

        await RegisterSourceAsync(store, "instance-b");
        var replacement = claim with { InstanceId = "instance-b", Account = new(null, "native-cli-store:200") };
        if (registryIdentifiesAccount)
        {
            var record = Fixture("claude_native_login") with
            {
                Provider = "claude", Generation = replacement.Account.Generation!, AccountRef = canonical,
            };
            await store.UpsertCredentialRegistryAsync(new(record, "instance-b", null, clock.GetUtcNow().UtcDateTime),
                "test", default);
        }
        var expectedKey = registryIdentifiesAccount ? canonical : fallback;
        Assert.Equal(expectedKey, await store.ObserveProviderAccountAsync("credential-source", replacement, default));
        var reopened = new TaskServerStore(options, clock);
        await reopened.InitializeAsync();
        Assert.Equal(expectedKey, await reopened.ReadBoundProviderQuotaKeyAsync("credential-source", "instance-b",
            "claude", default));
        Assert.Equal(registryIdentifiesAccount ? "owner-confirmed" : "unknown",
            Assert.Single(await reopened.ListProviderAccountBindingsAsync(default)).Confidence);
        Assert.Equal(expectedKey, await reopened.ObserveProviderAccountAsync("credential-source", replacement, default));
        if (registryIdentifiesAccount && alias is not null)
        {
            var record = Assert.Single(await reopened.ListCredentialRegistryAsync(default));
            clock.Advance(TimeSpan.FromSeconds(1));
            await reopened.UpsertCredentialRegistryAsync(new(record with { AccountRef = alias }, "instance-b",
                record.Generation, clock.GetUtcNow().UtcDateTime), "test", default);
            Assert.Equal(fallback, await reopened.ReadBoundProviderQuotaKeyAsync("credential-source", "instance-b",
                "claude", default));
            Assert.True(Assert.Single(await reopened.ListProviderAccountBindingsAsync(default)).RequiresReconfirmation);
        }
        else
            Assert.Equal(canonical, await reopened.ObserveProviderAccountAsync("credential-source",
                replacement with { Account = new(canonical, replacement.Account.Generation) }, default));
    }

    [Fact]
    public async Task Generationless_claim_at_handoff_cannot_let_an_older_claim_bypass_the_current_registry()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);
        await store.InitializeAsync();
        await RegisterSourceAsync(store, "instance-a");
        var original = ProviderAccountDigest.Create("claude", "fixture-original");
        var currentDigest = ProviderAccountDigest.Create("claude", "fixture-current");
        var fallback = ProviderAccountDigest.Create("claude", null);
        var record = Fixture("claude_native_login") with
        {
            Provider = "claude", Generation = "native-cli-store:100", AccountRef = original,
        };
        await store.UpsertCredentialRegistryAsync(new(record, "instance-a", null, clock.GetUtcNow().UtcDateTime),
            "test", default);
        var claim = new HostQuotaClaimRequest("instance-a", "claude", fallback, new(null, record.Generation));
        Assert.Equal(fallback, await store.ObserveProviderAccountAsync("credential-source", claim, default));
        Assert.True(Assert.Single(await store.ListProviderAccountBindingsAsync(default)).RegistryMatched);

        await RegisterSourceAsync(store, "instance-b");
        clock.Advance(TimeSpan.FromSeconds(1));
        var successor = record with
        {
            AccountRef = currentDigest, Generation = "native-cli-store:200", Supersedes = record.Generation,
        };
        await store.UpsertCredentialRegistryAsync(new(successor, "instance-b", record.Generation,
            clock.GetUtcNow().UtcDateTime), "test", default);
        var replacement = claim with { InstanceId = "instance-b" };
        Assert.Equal(fallback, await store.ObserveProviderAccountAsync("credential-source",
            replacement with { Account = new(null, null) }, default));
        Assert.Equal(fallback, await store.ObserveProviderAccountAsync("credential-source", replacement, default));
        var (session, _) = await StepUpOwnerAsync(store, clock);
        var pending = Assert.Single(await store.ListProviderAccountBindingsAsync(default));
        var rejected = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.ConfirmProviderAccountAsync(
            "credential-source", "claude", new(pending.Revision, original), session, default));
        Assert.Equal("account-confirmation-unavailable", rejected.Code);

        Assert.Equal(fallback, await store.ObserveProviderAccountAsync("credential-source",
            replacement with { Account = new(null, successor.Generation) }, default));
        pending = Assert.Single(await store.ListProviderAccountBindingsAsync(default));
        Assert.True(pending.RegistryMatched);
        Assert.Equal(successor.Generation, pending.Generation);
        var confirmed = await store.ConfirmProviderAccountAsync("credential-source", "claude",
            new(pending.Revision, currentDigest), session, default);
        Assert.Equal(currentDigest, confirmed.SubscriptionKey);
    }

    [Theory]
    [InlineData("native-cli-store:200", true)]
    [InlineData("native-cli-store:50", false)]
    public async Task First_registry_record_reconciles_a_registry_less_confirmed_login_in_generation_order(
        string registryGeneration, bool newer)
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var options = Options.Create(new TaskServerOptions { DataDirectory = temp.Path });
        var store = new TaskServerStore(options, clock);
        await store.InitializeAsync();
        await RegisterSourceAsync(store, "instance-a");
        var fallback = ProviderAccountDigest.Create("claude", null);
        var original = ProviderAccountDigest.Create("claude", "fixture-original");
        var alias = ProviderAccountDigest.Create("claude", "fixture-alias");
        var claim = new HostQuotaClaimRequest("instance-a", "claude", fallback, new(alias, "native-cli-store:100", true));
        await store.ObserveProviderAccountAsync("credential-source", claim, default);
        var pending = Assert.Single(await store.ListProviderAccountBindingsAsync(default));
        var (session, _) = await StepUpOwnerAsync(store, clock);
        var confirmed = await store.ConfirmProviderAccountAsync("credential-source", "claude",
            new(pending.Revision, original), session, default);
        var record = Fixture("claude_native_login") with
        {
            Provider = "claude", Generation = registryGeneration,
            AccountRef = ProviderAccountDigest.Create("claude", "fixture-replacement"),
        };
        await store.UpsertCredentialRegistryAsync(new(record, "instance-a", null, clock.GetUtcNow().UtcDateTime),
            "test", default);

        var reopened = new TaskServerStore(options, clock);
        await reopened.InitializeAsync();
        Assert.Equal(newer ? fallback : original,
            await reopened.ReadBoundProviderQuotaKeyAsync("credential-source", "instance-a", "claude", default));
        var binding = Assert.Single(await reopened.ListProviderAccountBindingsAsync(default));
        Assert.Equal(newer, binding.RequiresReconfirmation);
        Assert.Equal(newer ? registryGeneration : confirmed.Generation, binding.Generation);
        var notices = (await reopened.GetCredentialViewAsync("owner", default)).AccountNotices!;
        if (newer)
            Assert.Equal("confirmation-required", Assert.Single(notices).Status);
        else
            Assert.Empty(notices);
    }

    [Fact]
    public async Task Delayed_quota_claim_cannot_rewind_registry_generation_pending_confirmation()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var options = Options.Create(new TaskServerOptions { DataDirectory = temp.Path });
        var store = new TaskServerStore(options, clock);
        await store.InitializeAsync();
        await RegisterSourceAsync(store, "instance-a");
        var alias = ProviderAccountDigest.Create("claude", "fixture-alias");
        var original = ProviderAccountDigest.Create("claude", "fixture-original");
        var replacement = ProviderAccountDigest.Create("claude", "fixture-replacement");
        var fallback = ProviderAccountDigest.Create("claude", null);
        var first = Fixture("claude_native_login") with
        {
            Provider = "claude", Generation = "native-cli-store:100", AccountRef = original,
        };
        await store.UpsertCredentialRegistryAsync(new(first, "instance-a", null, clock.GetUtcNow().UtcDateTime),
            "test", default);
        var claim = new HostQuotaClaimRequest("instance-a", "claude", fallback, new(alias, first.Generation, true));
        await store.ObserveProviderAccountAsync("credential-source", claim, default);
        var pending = Assert.Single(await store.ListProviderAccountBindingsAsync(default));
        var (session, factor) = await StepUpOwnerAsync(store, clock);
        await store.ConfirmProviderAccountAsync("credential-source", "claude", new(pending.Revision, original),
            session, default);

        var second = first with
        {
            AccountRef = replacement, Generation = "native-cli-store:200", Supersedes = first.Generation,
        };
        await store.UpsertCredentialRegistryAsync(new(second, "instance-a", first.Generation, clock.GetUtcNow().UtcDateTime),
            "test", default);
        clock.Advance(TimeSpan.FromSeconds(30));
        var third = second with { Generation = "native-cli-store:300", Supersedes = second.Generation };
        await store.UpsertCredentialRegistryAsync(new(third, "instance-a", second.Generation, clock.GetUtcNow().UtcDateTime),
            "test", default);
        var current = Assert.Single(await store.ListProviderAccountBindingsAsync(default));
        Assert.True(current.RequiresReconfirmation);
        Assert.Equal(third.Generation, current.Generation);

        var reopened = new TaskServerStore(options, clock);
        await reopened.InitializeAsync();
        Assert.Equal(fallback, await reopened.ObserveProviderAccountAsync("credential-source", claim, default));
        Assert.Equal(current, Assert.Single(await reopened.ListProviderAccountBindingsAsync(default)));
        await reopened.VerifyStudioStepUpAsync(session,
            SecondFactorCodes.CurrentTotp(factor, clock.GetUtcNow().UtcDateTime), default);
        var rejected = await Assert.ThrowsAsync<TaskServerConflictException>(() => reopened.ConfirmProviderAccountAsync(
            "credential-source", "claude", new(current.Revision, original), session, default));
        Assert.Equal("account-confirmation-conflict", rejected.Code);
        await reopened.ConfirmProviderAccountAsync("credential-source", "claude", new(current.Revision, replacement),
            session, default);
        Assert.Equal(replacement, await reopened.ObserveProviderAccountAsync("credential-source",
            claim with { Account = new(alias, third.Generation, true) }, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task First_confirmation_must_agree_with_registry_without_consuming_step_up_on_conflict(bool refreshed)
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);
        await store.InitializeAsync();
        await RegisterSourceAsync(store, "instance-a");
        var registryDigest = ProviderAccountDigest.Create("claude", "fixture-registry");
        var differentDigest = ProviderAccountDigest.Create("claude", "fixture-different");
        var fallback = ProviderAccountDigest.Create("claude", null);
        var record = Fixture("claude_native_login") with
        {
            Provider = "claude", Generation = "native-cli-store:100", AccountRef = registryDigest,
        };
        var claim = new HostQuotaClaimRequest("instance-a", "claude", fallback, new(null, record.Generation));
        Assert.Equal(fallback, await store.ObserveProviderAccountAsync("credential-source", claim, default));
        var initial = Assert.Single(await store.ListProviderAccountBindingsAsync(default));
        await store.UpsertCredentialRegistryAsync(new(record, "instance-a", null, clock.GetUtcNow().UtcDateTime),
            "test", default);
        if (refreshed)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            var successor = record with { Generation = "native-cli-store:200", Supersedes = record.Generation };
            await store.UpsertCredentialRegistryAsync(new(successor, "instance-a", record.Generation,
                clock.GetUtcNow().UtcDateTime), "test", default);
            Assert.Equal(fallback, await store.ObserveProviderAccountAsync("credential-source", claim, default));
            Assert.Equal(successor.Generation,
                Assert.Single(await store.ListProviderAccountBindingsAsync(default)).Generation);
            claim = claim with { Account = new(null, successor.Generation) };
        }
        else
        {
            var matched = Assert.Single(await store.ListProviderAccountBindingsAsync(default));
            Assert.Equal(fallback, await store.ObserveProviderAccountAsync("credential-source",
                claim with { Account = new(null, null) }, default));
            Assert.Equal(fallback, await store.ObserveProviderAccountAsync("credential-source",
                claim with { Account = new(null, "native-cli-store:50") }, default));
            Assert.Equal(matched, Assert.Single(await store.ListProviderAccountBindingsAsync(default)));
        }
        var (session, _) = await StepUpOwnerAsync(store, clock);
        var pending = Assert.Single(await store.ListProviderAccountBindingsAsync(default));
        if (refreshed)
        {
            var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.ConfirmProviderAccountAsync(
                "credential-source", "claude", new(initial.Revision, differentDigest), session, default));
            Assert.Equal("stale-account-binding", stale.Code);
        }
        var rejected = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.ConfirmProviderAccountAsync(
            "credential-source", "claude", new(pending.Revision, differentDigest), session, default));
        Assert.Equal("account-confirmation-conflict", rejected.Code);
        Assert.True(pending.RegistryMatched);
        Assert.Equal(fallback, await store.ReadBoundProviderQuotaKeyAsync("credential-source", "instance-a",
            "claude", default));
        var confirmed = await store.ConfirmProviderAccountAsync("credential-source", "claude",
            new(pending.Revision, registryDigest), session, default);
        Assert.Equal(confirmed, await store.ConfirmProviderAccountAsync("credential-source", "claude",
            new(confirmed.Revision, registryDigest), session, default));
        Assert.Equal(registryDigest, await store.ObserveProviderAccountAsync("credential-source", claim, default));
    }

    private static async Task CompleteNativeRenewalAsync(TaskServerStore store, CredentialRegistryRecordDto current,
        string generation, ManualTimeProvider clock)
    {
        var receipt = await store.BeginProviderRenewalAsync(new(current.InstallationId, current.HostId,
            current.CredentialId, current.Generation, current.RenewalMethod, "fixture-renewal",
            clock.GetUtcNow().AddMinutes(10).UtcDateTime), "test", default);
        foreach (var step in new[] { "preflight", "awaiting-human", "staged", "installed" })
            await store.AdvanceProviderRenewalAsync(receipt.OperationId, new(step, null, null, [], false, []),
                "test", default);
        await store.AdvanceProviderRenewalAsync(receipt.OperationId, new("verified", generation, "native-cli-store",
            ["agent-runner.service", "agent-runner-review.service"], true, []), "test", default);
        await store.AdvanceProviderRenewalAsync(receipt.OperationId, new("retired", null, null, [], false, []),
            "test", default);
        await store.AdvanceProviderRenewalAsync(receipt.OperationId, new("complete", null, null, [], false, []),
            "test", default);
    }

    private static async Task<(string Session, string Factor)> StepUpOwnerAsync(TaskServerStore store, ManualTimeProvider clock)
    {
        var owner = await store.BootstrapStudioAuthAsync(
            new StudioBootstrapRequest("owner", "fixture pass phrase " + Guid.NewGuid().ToString("N")), false, default);
        var factor = await store.BeginStudioTotpAsync(owner.SessionToken, default);
        await store.ConfirmStudioTotpAsync(owner.SessionToken,
            SecondFactorCodes.CurrentTotp(factor, clock.GetUtcNow().UtcDateTime), default);
        clock.Advance(TimeSpan.FromSeconds(30));
        await store.VerifyStudioStepUpAsync(owner.SessionToken,
            SecondFactorCodes.CurrentTotp(factor, clock.GetUtcNow().UtcDateTime), default);
        return (owner.SessionToken, factor);
    }

    private static CredentialRegistryRecordDto Fixture(string kind) => new(
        "installation", "host", kind, "provider", "owner", "recovery-owner",
        "generation-a", CredentialRegistryProtocol.RenewalMethods[kind], 1, kind, null, ["scope:host"],
        [new("coding", "execution", "source:provider-auth")],
        new(kind switch
        {
            "claude_native_login" or "codex_chatgpt_login" => "native-cli-store",
            "github_https_token" or "github_provisioning_oauth" => "credential-helper",
            "github_deploy_key" or "administration_ssh_key" => "ssh-private-key",
            "task_server_principal" => "service-secret",
            "wireguard_peer" => "network-key",
            _ => "environment-file",
        }, "host-local-reference", "active"), "unknown",
        new Dictionary<string, string> {
            ["createdAt"] = "not-observed", ["discoveredAt"] = "not-surveyed",
            ["lastVerifiedAt"] = "not-verified", ["lastRenewedAt"] = "not-observed",
            ["expiresAt"] = "issuer-unknown", ["rotationDueAt"] = "not-set",
            ["accessTokenExpiresAt"] = "not-observed", ["lastRealSuccessAt"] = "not-verified",
            ["nextProbeAt"] = "not-scheduled",
        },
        null, null, null, null, null, "not_verified", [],
        null, null, null, null, null, null, null, null, null);

    private static Task RegisterSourceAsync(TaskServerStore store, string instanceId) =>
        store.RegisterRunnerAsync("credential-source", new RegisterRunnerRequest(
            "credential-source", "host", instanceId, "1.0", TaskServerProtocol.Current,
            [ReviewCapabilities.CodingExecutor]), "test", default);
}
