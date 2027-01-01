using System.Text.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

public sealed class CredentialInventoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 16, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Private_review_requires_a_fresh_read_capability_on_each_review_host()
    {
        var capability = ReviewRepositoryAccessPolicy.ReadCapabilityPrefix + "github.com/team/private";
        var reviews = new[] { new CredentialInventoryPolicy.PrivateReview("github.com/team/private", "AGT-1") };
        var hosts = new[]
        {
            new CredentialInventoryPolicy.Host("review-a", new HashSet<string> { ReviewCapabilities.ReviewExecutor },
                new HashSet<string>()),
            new CredentialInventoryPolicy.Host("review-b", new HashSet<string> { ReviewCapabilities.ReviewExecutor },
                new HashSet<string> { capability }),
            new CredentialInventoryPolicy.Host("gate-a", new HashSet<string> { GateCapabilities.Executor },
                new HashSet<string>()),
        };
        var items = CredentialInventoryPolicy.Derive([], hosts, reviews, [], Now.UtcDateTime);
        var missing = Assert.Single(items, item => item.State == "missing");
        Assert.Equal("review-a", missing.HostId);
        Assert.Equal(["AGT-1"], missing.AffectedCards);
        Assert.Equal("read", missing.Permission);
        Assert.DoesNotContain(items, item => item.HostId == "gate-a");
        Assert.Contains(items, item => item.HostId == "review-b" && item.State == "ok");
    }

    [Fact]
    public void Integrator_write_is_required_per_registered_repository_and_review_write_is_flagged()
    {
        var observed = new CredentialInventoryItemDto("key", "repository", "review-a", "github_deploy_key",
            "review key", [], "github.com/team/private", "write", null, null, "ok", false, "verified", []);
        var items = CredentialInventoryPolicy.Derive([observed],
            [new("review-a", new HashSet<string> { ReviewCapabilities.ReviewExecutor }, new HashSet<string>())],
            [], [new("github.com/team/private", "develop", "main")], Now.UtcDateTime);
        Assert.Contains(items, item => item.Id == "key" && item.State == "unexpected");
        var required = Assert.Single(items, item => item.Kind == "integrator_write");
        Assert.Equal(["develop", "main"], required.Scopes);
        Assert.Equal("control", required.HostId);
    }

    [Fact]
    public void Mixed_host_flags_only_a_write_grant_bound_to_review_or_gate()
    {
        var host = new CredentialInventoryPolicy.Host("shared",
            new HashSet<string> { ReviewCapabilities.CodingExecutor, ReviewCapabilities.ReviewExecutor },
            new HashSet<string>());
        var coding = new CredentialInventoryItemDto("coding", "repository", "shared", "github_deploy_key",
            "Coding key", ["coding:execution"], "github.com/team/product", "write", null, null,
            "ok", false, "Verified", []);
        var review = coding with { Id = "review", Scopes = ["review:materialization"] };
        var items = CredentialInventoryPolicy.Derive([coding, review], [host], [], [], Now.UtcDateTime);
        Assert.Contains(items, item => item.Id == "coding" && item.State == "ok");
        Assert.Contains(items, item => item.Id == "review" && item.State == "unexpected");
    }

    [Fact]
    public void Expired_integrator_write_credential_leaves_a_required_gap()
    {
        var repository = new CredentialInventoryPolicy.Repository("github.com/team/product", "develop", "main");
        var credential = new CredentialInventoryItemDto("token", "repository", "control", "github_https_token",
            "Integrator PAT", [], repository.Canonical, "write", Now.UtcDateTime.AddMinutes(-1),
            Now.UtcDateTime.AddDays(-1), "expiring", false, "Expired", []);
        var items = CredentialInventoryPolicy.Derive([credential], [], [], [repository], Now.UtcDateTime);
        Assert.Contains(items, item => item.Kind == "integrator_write" && item.State == "missing");

        var renewed = credential with { ExpiresAt = Now.UtcDateTime.AddDays(1) };
        Assert.DoesNotContain(CredentialInventoryPolicy.Derive([renewed], [], [], [repository], Now.UtcDateTime),
            item => item.Kind == "integrator_write");
    }

    [Fact]
    public async Task Expired_write_credential_stays_expired_when_rotation_is_the_earliest_reminder()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Now);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(new CreateWorkspaceRequest("Inventory"), "owner", default);
        await store.RegisterProjectRepositoryAsync(new RegisterProjectRepositoryRequest(
            "prj-expired", workspace.WorkspaceId, "Expired", "EXP", "https://github.com/team/product.git",
            "develop", "main"), "owner", default);
        var expires = Now.UtcDateTime.AddMinutes(-1);
        var rotation = Now.UtcDateTime.AddDays(-30);
        var record = new CredentialRegistryRecordDto(
            "installation", "control", "integrator-token", "github", "owner", "recovery-owner",
            "generation-a", CredentialRegistryProtocol.RenewalMethods["github_https_token"], 1,
            "github_https_token", null, ["https://github.com/team/product.git"], [],
            new("credential-helper", "host-local-reference", "active"), "issuer",
            new Dictionary<string, string>
            {
                ["createdAt"] = "not-observed", ["discoveredAt"] = "not-surveyed",
                ["lastVerifiedAt"] = "not-verified", ["lastRenewedAt"] = "not-observed",
                ["accessTokenExpiresAt"] = "not-observed", ["lastRealSuccessAt"] = "not-verified",
                ["nextProbeAt"] = "not-scheduled",
            }, null, null, null, null, null, "not_verified", [],
            null, null, null, null, expires, rotation, null, null, null,
            RepositoryWriteGrant: true);
        await store.UpsertCredentialRegistryAsync(new(record, "instance-a", null, Now.UtcDateTime),
            "test", default);

        var view = await store.GetCredentialViewAsync(StudioUserRoles.Owner, default);
        Assert.Equal("rotation", Assert.Single(view.Rows).Due.Subject);
        var inventory = await store.GetCredentialInventoryAsync(StudioUserRoles.Owner, default);
        var projected = Assert.Single(inventory.Items, item => item.Id == "registry:control:integrator-token");
        Assert.Equal(expires, projected.ExpiresAt);
        Assert.Contains(inventory.Items, item => item.Kind == "integrator_write" && item.State == "missing");
    }

    /// <summary>
    /// GetCredentialInventoryAsync reads the credential view and the raw registry as two independent,
    /// non-transactional queries. A registration landing between them must never crash the read.
    /// </summary>
    [Fact]
    public async Task GetCredentialInventoryAsync_survives_a_registry_insert_racing_the_read()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Now);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);
        await store.InitializeAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var writer = Task.Run(async () =>
        {
            for (var i = 0; i < 500 && !cts.IsCancellationRequested; i++)
            {
                try
                {
                    await store.UpsertCredentialRegistryAsync(
                        new(NewRegistryRecord($"cred-{i}"), "instance-a", null, Now.UtcDateTime), "test", cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        });

        Exception? observed = null;
        for (var i = 0; i < 500 && !cts.IsCancellationRequested && observed is null; i++)
        {
            try
            {
                await store.GetCredentialInventoryAsync(StudioUserRoles.Owner, cts.Token);
            }
            catch (KeyNotFoundException ex)
            {
                observed = ex;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        cts.Cancel();
        await writer;

        Assert.Null(observed);
    }

    private static CredentialRegistryRecordDto NewRegistryRecord(string credentialId) => new(
        "installation", "control", credentialId, "github", "owner", "recovery-owner",
        "generation-a", CredentialRegistryProtocol.RenewalMethods["github_https_token"], 1,
        "github_https_token", null, ["https://github.com/team/product.git"], [],
        new("credential-helper", "host-local-reference", "active"), "unknown",
        new Dictionary<string, string>
        {
            ["createdAt"] = "not-observed", ["discoveredAt"] = "not-surveyed",
            ["lastVerifiedAt"] = "not-verified", ["lastRenewedAt"] = "not-observed",
            ["expiresAt"] = "not-observed", ["rotationDueAt"] = "not-scheduled",
            ["accessTokenExpiresAt"] = "not-observed", ["lastRealSuccessAt"] = "not-verified",
            ["nextProbeAt"] = "not-scheduled",
        }, null, null, null, null, null, "not_verified", [],
        null, null, null, null, null, null, null, null, null);

    [Fact]
    public async Task Registered_private_repository_requires_review_read_before_an_attempt_exists()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Now);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(new CreateWorkspaceRequest("Inventory"), "owner", default);
        await store.RegisterProjectRepositoryAsync(new RegisterProjectRepositoryRequest(
            "prj-inventory", workspace.WorkspaceId, "Inventory", "INV", "https://github.com/team/private.git",
            "develop", "main"), "owner", default);
        await store.RegisterRunnerAsync("review-a", new RegisterRunnerRequest("review-a", "host-review-a",
            "review-a:1", "1.0", TaskServerProtocol.Current,
            [ReviewCapabilities.ReviewExecutor, ReviewCapabilities.GitMaterialization,
                ReviewCapabilities.SemanticReview]), "review-a", default);

        Assert.DoesNotContain((await store.GetCredentialInventoryAsync(StudioUserRoles.Owner, default)).Items,
            item => item.Kind == "review_read_file" && item.State == "missing");
        Assert.True(await store.SetProjectRepositoryVisibilityAsync(
            new("https://github.com/team/private.git", "private"), "owner", default));
        Assert.Equal("private", (await store.GetProjectRepositoryAsync("prj-inventory", default))!.RepositoryVisibility);
        var inventory = await store.GetCredentialInventoryAsync(StudioUserRoles.Owner, default);
        var gap = Assert.Single(inventory.Items, item => item.Id ==
            "required:review:host-review-a:github.com/team/private");
        Assert.Equal("missing", gap.State);
        Assert.Empty(gap.AffectedCards);
    }

    [Fact]
    public async Task Provider_logins_are_listed_per_host_even_without_registry_observations()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Now);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);
        await store.InitializeAsync();
        await store.RegisterRunnerAsync("provider-runner", new RegisterRunnerRequest("provider-runner", "host-provider",
            "instance-provider", "1.0", TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]), "test", default);
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest("provider-runner", "instance-provider",
            CapabilityProtocol.CurrentSchemaVersion, clock.GetUtcNow().UtcDateTime, 300, 1,
            [new AdvertisedCapabilityDto(CapabilityProtocol.CodingExecutor, "executor"),
             new AdvertisedCapabilityDto("provider-auth:codex", "provider-auth")]), "test", default);
        var inventory = await store.GetCredentialInventoryAsync(StudioUserRoles.Owner, default);
        Assert.Contains(inventory.Items, item => item.HostId == "host-provider" && item.Kind == "codex_chatgpt_login");
    }

    [Fact]
    public async Task Provider_login_is_one_entry_per_host_and_uses_the_registry_kind()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Now);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);
        await store.InitializeAsync();
        foreach (var runner in new[] { "provider-runner-a", "provider-runner-b" })
        {
            await store.RegisterRunnerAsync(runner, new RegisterRunnerRequest(runner, "host-shared",
                "instance-" + runner, "1.0", TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]), "test", default);
            await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(runner, "instance-" + runner,
                CapabilityProtocol.CurrentSchemaVersion, clock.GetUtcNow().UtcDateTime, 300, 1,
                [new AdvertisedCapabilityDto(CapabilityProtocol.CodingExecutor, "executor"),
                 new AdvertisedCapabilityDto("provider-auth:claude", "provider-auth")]), "test", default);
        }
        var inventory = await store.GetCredentialInventoryAsync(StudioUserRoles.Owner, default);
        var login = Assert.Single(inventory.Items, item => item.HostId == "host-shared" && item.Category == "provider");
        Assert.Equal("claude_native_login", login.Kind);
        Assert.Equal("host-shared", login.Holder);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Provider_login_reconciliation_neither_duplicates_nor_hides_an_active_login(bool registryActive, bool capabilityAdded)
    {
        CredentialInventoryItemDto Login(string id, bool active) => new(id, "provider", "host-shared", "claude_native_login",
            "claude login", [], null, null, null, null, "ok", false, "Metadata only", [],
            Holder: "host-shared", Target: "claude", Refreshable: true, Active: active);
        var merged = CredentialLifecyclePolicy.MergeProviderLogins(
            [Login("registry:claude", registryActive)], [Login("provider-login:host-shared:claude", true)]);
        Assert.Equal(capabilityAdded, merged.Any(item => item.Id == "provider-login:host-shared:claude"));
        Assert.Single(merged, item => item.Active && item.Kind == "claude_native_login");
    }

    [Fact]
    public async Task Inventory_response_omits_the_principal_secret_and_verifier_columns()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Now);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);
        await store.InitializeAsync();
        var issued = await store.EnsureBootstrapPrincipalAsync("engine-inventory", TaskServerPrincipalKinds.Engine,
            null, null, default);
        Assert.NotNull(issued?.Credential);
        var response = await store.GetCredentialInventoryAsync(StudioUserRoles.Owner, default);
        var json = JsonSerializer.Serialize(response);
        Assert.Contains("engine-inventory", json);
        using var document = JsonDocument.Parse(json);
        var principal = document.RootElement.GetProperty("Items").EnumerateArray().Single();
        Assert.True(principal.TryGetProperty("LifetimeClass", out var lifetime), "Bootstrap principal has no lifetime class.");
        Assert.Equal("long-lived", lifetime.GetString());
        Assert.Equal("none", principal.GetProperty("Expiry").GetString());
        Assert.NotEqual(JsonValueKind.Null, principal.GetProperty("CreatedAt").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, principal.GetProperty("RotationDueAt").ValueKind);
        Assert.DoesNotContain(issued.Credential![..8], json, StringComparison.Ordinal);

        Assert.DoesNotContain(issued.Credential!, json, StringComparison.Ordinal);
        Assert.DoesNotContain("secret_hash", json, StringComparison.Ordinal);
        Assert.DoesNotContain("token_hash", json, StringComparison.Ordinal);
        Assert.DoesNotContain("code_hash", json, StringComparison.Ordinal);
    }
}
