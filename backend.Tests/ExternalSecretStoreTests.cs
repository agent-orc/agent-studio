using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.GitHubApp;
using AgentStudio.Secrets;
using AgentStudio.TaskServer.Contracts.GitHubApp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ExternalSecretStoreTests
{
    private static readonly SecretActor Owner = SecretActor.Human("owner");
    private static readonly SecretScope Scope = SecretScope.Workspace;
    private static string Value() => "value-" + Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData(SecretAccessPolicy.GitHubAppPrivateKeyName)]
    [InlineData(SecretAccessPolicy.GitHubAppClientSecretName)]
    public async Task Control_plane_routes_app_material_to_vault_and_never_falls_back_to_disk(string name)
    {
        using var remote = new FakeRemote("vault");
        var root = Path.Combine(Path.GetTempPath(), "control-plane-vault-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var tokenFile = Path.Combine(root, "vault-token");
            await File.WriteAllTextAsync(tokenFile, remote.Token);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = Path.Combine(root, "workspace"),
                ["Security:ControlPlaneOnly"] = "true",
                ["Secrets:ControlPlane:VaultUrl"] = "https://vault.example.test",
                ["Secrets:ControlPlane:VaultMount"] = "secret",
                ["Secrets:ControlPlane:VaultTokenFile"] = tokenFile,
            }).Build();
            var oldConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = config["TaskRepository"],
                ["Secrets:KeyFile"] = Path.Combine(root, "secrets.kek"),
            }).Build();
            var builtin = new BuiltInSecretStore(oldConfig, new ConfiguredKeyEncryptionKeySource(oldConfig, _ => null, _ => { }));
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
            using var services = new ServiceCollection()
                .AddSingleton<IConfiguration>(config)
                .AddSingleton(builtin)
                .AddSingleton(new SecretBackendSettings(Path.Combine(root, "backends.json")))
                .AddSingleton<IHttpClientFactory>(new SingleClientFactory(remote.Client))
                .AddSingleton<TimeProvider>(clock)
                .AddSingleton(new SecretAuditLog(Path.Combine(root, "audit")))
                .AddSingleton<ScopedSecretStore>()
                .BuildServiceProvider();
            var routed = services.GetRequiredService<ScopedSecretStore>();
            var provider = Provider(routed, clock);
            var value = Value();

            await Provider(builtin, clock).PutAsync(Scope, name, Value(), Owner);
            await Assert.ThrowsAsync<InvalidOperationException>(() => routed.VerifyControlPlanePlacementAsync(default));
            await builtin.DeleteAsync(Scope, name, default);
            await provider.PutAsync(Scope, name, value, Owner);

            Assert.Null(await builtin.FindAsync(Scope, name, default));
            await routed.VerifyControlPlanePlacementAsync(default);
            Assert.Equal(value, (await provider.GetForPlatformAsync(new SecretReference(Scope, name), "github-app-token-issue")).Value);
            File.Delete(tokenFile);
            await Assert.ThrowsAsync<SecretBackendException>(() => provider.PutAsync(Scope, name, Value(), Owner));
            Assert.Null(await builtin.FindAsync(Scope, name, default));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Control_plane_starts_with_vault_key_and_issues_a_token_with_the_external_app_key()
    {
        using var remote = new FakeRemote("vault")
        {
            Key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(KeyEncryptionKey.Size)),
        };
        var root = Path.Combine(Path.GetTempPath(), "control-plane-start-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var tokenFile = Path.Combine(root, "vault-token");
            await File.WriteAllTextAsync(tokenFile, remote.Token);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var workspace = Path.Combine(root, "workspace");
            using var rsa = RSA.Create(2048);
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
            using var github = new AppTokenIssuer(rsa, clock);
            await using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseTestSettings(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = workspace,
                    ["Security:Profile"] = "networked",
                    ["Security:ControlPlaneOnly"] = "true",
                    ["Secrets:ControlPlane:VaultUrl"] = "https://vault.example.test",
                    ["Secrets:ControlPlane:VaultMount"] = "secret",
                    ["Secrets:ControlPlane:VaultTokenFile"] = tokenFile,
                });
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<TimeProvider>(clock);
                    services.AddHttpClient("secret-external").ConfigurePrimaryHttpMessageHandler(remote.CreateHandler);
                    services.AddHttpClient("github-app").ConfigurePrimaryHttpMessageHandler(() => github);
                });
            });
            using var client = host.CreateClient();
            var services = host.Services;
            var keys = services.GetRequiredService<IKeyEncryptionKeySource>();
            Assert.Equal("vault", keys.Load(createIfMissing: false).Source);
            var vault = services.GetRequiredService<IGitHubAppVault>();
            var value = new GitHubAppSecrets(rsa.ExportRSAPrivateKeyPem(), Value());
            await vault.WriteSecretsAsync(value, "owner", default);
            await vault.SaveConnectionAsync(new GitHubAppConnection(1, "fixture", "Fixture", "client", "example",
                "https://github.com/apps/fixture", DateTime.UnixEpoch, "owner", ["contents"],
                [new GitHubAppInstallation(11, "example", "User", DateTime.UnixEpoch, "owner")]), default);

            var result = await services.GetRequiredService<GitHubAppBroker>().IssueDedicatedAsync(
                "https://github.com/example/example.git", RepositoryAccess.Read, default, contentsOnly: true);

            Assert.Equal(github.Token, result?.Value);
            using var replacementKey = RSA.Create(2048);
            github.ExpectedKey = replacementKey;
            await vault.WriteSecretsAsync(new GitHubAppSecrets(replacementKey.ExportRSAPrivateKeyPem(), Value()), "owner", default);
            clock.Advance(TimeSpan.FromMinutes(16));
            Assert.NotNull(await services.GetRequiredService<GitHubAppBroker>().IssueDedicatedAsync(
                "https://github.com/example/example.git", RepositoryAccess.Read, default, contentsOnly: true));
            await Assert.ThrowsAsync<SecretRevokedException>(() => services.GetRequiredService<ISecretProvider>().GetForPlatformAsync(
                new SecretReference(Scope, SecretAccessPolicy.GitHubAppClientSecretName, 1), "github-app-token-issue"));
            Assert.Equal(1, remote.Requests.Count(request => request == "GET /v1/secret/data/studio-control-plane-kek"));
            var builtin = services.GetRequiredService<BuiltInSecretStore>();
            Assert.False(builtin.ContainsWorkspaceItemFiles(ControlPlaneSecretBackend.AppNames));
            Assert.DoesNotContain(Directory.EnumerateFiles(workspace, "*", SearchOption.AllDirectories),
                path => path.EndsWith(".kek", StringComparison.Ordinal));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class AppTokenIssuer(RSA signingKey, TimeProvider clock) : HttpMessageHandler
    {
        public string Token { get; } = Value();
        public RSA ExpectedKey { get; set; } = signingKey;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var jwt = request.Headers.Authorization?.Parameter?.Split('.');
            Assert.NotNull(jwt);
            Assert.Equal(3, jwt.Length);
            Assert.True(ExpectedKey.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]),
                Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(jwt[2]), HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1));
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/installation", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = 11 }) });
            Assert.Equal("/app/installations/11/access_tokens", path);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = JsonContent.Create(new
                {
                    token = Token,
                    expires_at = clock.GetUtcNow().AddMinutes(40),
                    permissions = new { contents = "read", metadata = "read" },
                }),
            });
        }
    }

    [Fact]
    public async Task Vault_uses_token_native_versions_rotation_revocation_and_bounded_cache()
    {
        using var remote = new FakeRemote("vault");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero));
        var binding = Bind("vault", remote.Url, ttl: 5);
        var store = new VaultKvSecretStore(binding, remote.Client, (_, _) => Task.FromResult(remote.Token), clock);
        var first = Value();
        var second = Value();
        var provider = Provider(store, clock);

        await store.HealthAsync(default);
        var created = await provider.PutAsync(Scope, "API_KEY", first, Owner);
        Assert.Equal(1, Assert.Single(created.Versions).Version);
        var rotated = await provider.RotateAsync(Scope, "API_KEY", second, Owner);
        Assert.Equal(new[] { 1, 2 }, rotated.Versions.Select(item => item.Version));
        Assert.Equal(first, (await Resolve(provider, "secret://workspace/API_KEY@1")).Value);
        Assert.Equal(second, (await Resolve(provider, "secret://workspace/API_KEY")).Value);
        Assert.Equal(2, remote.ValueReads);
        Assert.Equal(second, (await Resolve(provider, "secret://workspace/API_KEY")).Value);
        Assert.Equal(2, remote.ValueReads);
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(second, (await Resolve(provider, "secret://workspace/API_KEY")).Value);
        Assert.Equal(3, remote.ValueReads);
        await provider.RevokeAsync(Scope, "API_KEY", 1, Owner);
        await Assert.ThrowsAsync<SecretRevokedException>(() => Resolve(provider, "secret://workspace/API_KEY@1"));
        Assert.Equal("vault", store.StoreId);
        Assert.Contains(remote.Requests, path => path.Contains("/delete/", StringComparison.Ordinal));
        await provider.DeleteAsync(Scope, "API_KEY", Owner);
        Assert.Null(await store.FindAsync(Scope, "API_KEY", default));
    }

    [Fact]
    public async Task Vault_rejects_an_unknown_mount_instead_of_reporting_an_empty_scope()
    {
        using var remote = new FakeRemote("vault");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero));
        var binding = Bind("vault", remote.Url) with { Mount = "missing" };
        var store = new VaultKvSecretStore(binding, remote.Client, (_, _) => Task.FromResult(remote.Token), clock);

        var health = await Assert.ThrowsAsync<SecretBackendException>(() => store.HealthAsync(default));
        Assert.Equal("backend-misconfigured", health.Code);
        var read = await Assert.ThrowsAsync<SecretBackendException>(() => store.FindAsync(Scope, "API_KEY", default));
        Assert.Equal("backend-misconfigured", read.Code);
        Assert.DoesNotContain(remote.Requests, path => path.Contains("/metadata/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Vault_failed_sidecar_save_leaves_the_written_version_manageable(bool existing)
    {
        using var remote = new FakeRemote("vault");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero));
        var store = new VaultKvSecretStore(Bind("vault", remote.Url), remote.Client,
            (_, _) => Task.FromResult(remote.Token), clock);
        var provider = Provider(store, clock);
        if (existing) await provider.PutAsync(Scope, "API_KEY", Value(), Owner);
        var written = Value();
        remote.FailMetadataWrites = true;

        var failure = await Assert.ThrowsAsync<SecretBackendException>(() =>
            provider.PutAsync(Scope, "API_KEY", written, Owner));
        Assert.Equal("backend-unavailable", failure.Code);
        Assert.Equal(existing ? 2 : 1, remote.ValueVersions);
        var recovered = await store.FindAsync(Scope, "API_KEY", default);
        Assert.Equal(remote.ValueVersions, recovered!.Versions.Max(version => version.Version));

        remote.FailMetadataWrites = false;
        Assert.Equal(written, (await Resolve(provider, "secret://workspace/API_KEY")).Value);
        await provider.DeleteAsync(Scope, "API_KEY", Owner);
        Assert.Null(await store.FindAsync(Scope, "API_KEY", default));
    }

    [Fact]
    public async Task OnePassword_connect_auth_current_read_replace_and_clear_unsupported_errors()
    {
        using var remote = new FakeRemote("onepassword");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero));
        var store = new OnePasswordConnectSecretStore(Bind("onepassword", remote.Url, ttl: 4), remote.Client,
            (_, _) => Task.FromResult(remote.Token), clock);
        var provider = Provider(store, clock);
        var first = Value();
        var replacement = Value();

        await store.HealthAsync(default);
        await provider.PutAsync(Scope, "API_KEY", first, Owner);
        Assert.Equal(first, (await Resolve(provider, "secret://workspace/API_KEY")).Value);
        var firstReads = remote.ValueReads;
        Assert.Equal(first, (await Resolve(provider, "secret://workspace/API_KEY")).Value);
        Assert.Equal(firstReads + 2, remote.ValueReads);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(first, (await Resolve(provider, "secret://workspace/API_KEY")).Value);
        Assert.Equal(firstReads + 5, remote.ValueReads);
        var replaced = await provider.PutAsync(Scope, "API_KEY", replacement, Owner);
        Assert.Equal(replacement, (await Resolve(provider, "secret://workspace/API_KEY")).Value);
        var rotate = await Assert.ThrowsAsync<SecretBackendException>(() => provider.RotateAsync(Scope, "API_KEY", Value(), Owner));
        Assert.Equal("backend-rotation-unsupported", rotate.Code);
        var revoke = await Assert.ThrowsAsync<SecretBackendException>(() => provider.RevokeAsync(Scope, "API_KEY",
            SecretVersionPolicy.CurrentVersion(replaced), Owner));
        Assert.Equal("backend-revoke-unsupported", revoke.Code);
        Assert.Equal("onepassword", store.StoreId);
        await provider.DeleteAsync(Scope, "API_KEY", Owner);
        Assert.Null(await store.FindAsync(Scope, "API_KEY", default));
    }

    [Fact]
    public async Task OnePassword_last_use_metadata_is_persisted_without_sending_the_value()
    {
        using var remote = new FakeRemote("onepassword");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero));
        var binding = Bind("onepassword", remote.Url);
        var store = new OnePasswordConnectSecretStore(binding, remote.Client, (_, _) => Task.FromResult(remote.Token), clock);
        var provider = Provider(store, clock);
        var first = Value();
        var replacement = Value();

        await provider.PutAsync(Scope, "API_KEY", first, Owner);
        await Resolve(provider, "secret://workspace/API_KEY");
        Assert.Equal(1, remote.PatchWrites);
        Assert.Equal(2, remote.ItemVersion);
        Assert.DoesNotContain(first, remote.LastPatchBody, StringComparison.Ordinal);
        Assert.DoesNotContain(remote.Token, remote.LastPatchBody, StringComparison.Ordinal);

        // A new adapter instance must see the metadata and still accept the current value version.
        var reopened = new OnePasswordConnectSecretStore(binding, remote.Client, (_, _) => Task.FromResult(remote.Token), clock);
        var persisted = (await reopened.FindAsync(Scope, "API_KEY", default))!;
        Assert.Equal(clock.GetUtcNow().UtcDateTime, persisted.LastUsedAt);
        Assert.Equal("workload:runner", persisted.LastUsedBy);
        Assert.Equal("task:test", persisted.LastUsedPurpose);
        Assert.Equal(1, Assert.Single(persisted.Versions).Version);
        Assert.Equal(2, persisted.StoreRevision);

        var replaced = await provider.PutAsync(Scope, "API_KEY", replacement, Owner);
        Assert.Equal(3, replaced.StoreRevision);
        Assert.Equal(3, SecretVersionPolicy.CurrentVersion(replaced));
        Assert.Equal(replacement, (await Resolve(provider, "secret://workspace/API_KEY@3")).Value);
        Assert.Equal(4, remote.ItemVersion);
        Assert.Equal(3, (await reopened.FindAsync(Scope, "API_KEY", default))!.Versions.Max(item => item.Version));
    }

    [Fact]
    public async Task OnePassword_failed_metadata_patch_fails_resolution_and_audits_failure()
    {
        using var remote = new FakeRemote("onepassword");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero));
        var store = new OnePasswordConnectSecretStore(Bind("onepassword", remote.Url), remote.Client,
            (_, _) => Task.FromResult(remote.Token), clock);
        var root = Path.Combine(Path.GetTempPath(), "external-secret-patch-" + Guid.NewGuid().ToString("N"));
        try
        {
            var audit = new SecretAuditLog(root);
            var provider = new SecretProvider(store, audit, new SecretValueScrubber(clock), clock,
                NullLogger<SecretProvider>.Instance);
            var value = Value();
            await provider.PutAsync(Scope, "API_KEY", value, Owner);
            remote.FailPatches = true;

            var error = await Assert.ThrowsAsync<SecretBackendException>(() => Resolve(provider, "secret://workspace/API_KEY"));
            Assert.Equal("backend-unavailable", error.Code);
            Assert.Equal(1, remote.ItemVersion);
            Assert.Null((await store.FindAsync(Scope, "API_KEY", default))!.LastUsedAt);
            Assert.Contains(audit.Read(null, 10), entry => entry.Action == SecretAuditActions.Resolve
                && entry.Outcome == "failed:backend-unavailable");
            Assert.DoesNotContain(value, File.ReadAllText(Directory.EnumerateFiles(root).Single()), StringComparison.Ordinal);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("vault")]
    [InlineData("onepassword")]
    public async Task Bad_auth_and_remote_failure_are_sanitized_and_do_not_log_values(string kind)
    {
        using var remote = new FakeRemote(kind);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero));
        ISecretStore store = kind == "vault"
            ? new VaultKvSecretStore(Bind(kind, remote.Url), remote.Client, (_, _) => Task.FromResult("wrong"), clock)
            : new OnePasswordConnectSecretStore(Bind(kind, remote.Url), remote.Client, (_, _) => Task.FromResult("wrong"), clock);
        var root = Path.Combine(Path.GetTempPath(), "external-secret-audit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var logger = new CapturingLogger();
            var provider = new SecretProvider(store, new SecretAuditLog(root), new SecretValueScrubber(clock), clock,
                logger);
            var value = Value();
            var error = await Assert.ThrowsAsync<SecretBackendException>(() => provider.PutAsync(Scope, "API_KEY", value, Owner));
            Assert.Equal("backend-auth-failed", error.Code);
            var audit = File.ReadAllText(Directory.EnumerateFiles(root).Single());
            Assert.DoesNotContain(value, audit, StringComparison.Ordinal);
            Assert.Contains("backend-auth-failed", audit, StringComparison.Ordinal);
            Assert.DoesNotContain(value, string.Join("\n", logger.Messages), StringComparison.Ordinal);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Scope_selection_is_exact_and_a_broken_adapter_does_not_fall_back()
    {
        using var remote = new FakeRemote("vault");
        var root = Path.Combine(Path.GetTempPath(), "external-secret-scope-" + Guid.NewGuid().ToString("N"));
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = Path.Combine(root, "workspace"),
                ["Secrets:KeyFile"] = Path.Combine(root, "keys", "secrets.kek")
            }).Build();
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero));
            var builtin = new BuiltInSecretStore(config, new ConfiguredKeyEncryptionKeySource(config, _ => null, _ => { }));
            var wrongBytes = Encoding.UTF8.GetBytes(Value());
            try
            {
                await builtin.AppendVersionAsync(Scope, "VAULT_TOKEN", wrongBytes,
                    current => SecretVersionPolicy.Put(current, current?.Id ?? "", Scope, "VAULT_TOKEN", Owner,
                        clock.GetUtcNow().UtcDateTime), default);
            }
            finally { Array.Clear(wrongBytes); }
            var settings = new SecretBackendSettings(Path.Combine(root, "workspace", ".security", "secrets", "backends.json"));
            await settings.SaveAsync(Bind("vault", remote.Url) with
            { Scope = "project-a", CredentialReference = "secret://workspace/VAULT_TOKEN", CredentialEnvironmentVariable = null }, default);
            var http = new SingleClientFactory(remote.Client);
            var scoped = new ScopedSecretStore(builtin, settings, http, clock, new SecretAuditLog(Path.Combine(root, "audit")));
            var provider = Provider(scoped, clock);
            await provider.PutAsync(Scope, "API_KEY", Value(), Owner);
            var project = SecretScope.ForProject("project-a");
            var failure = await Assert.ThrowsAsync<SecretBackendException>(() => provider.PutAsync(project, "API_KEY", Value(), Owner));
            Assert.Equal("backend-auth-failed", failure.Code);
            Assert.NotNull(await builtin.FindAsync(Scope, "API_KEY", default));
            Assert.Null(await builtin.FindAsync(project, "API_KEY", default));
            Assert.Equal("unavailable", Assert.Single(await scoped.HealthAsync(default)).State);
            var listing = await provider.ListAsync();
            Assert.Equal(2, listing.Records.Count);
            Assert.All(listing.Records, record => Assert.Equal(Scope.Key, record.Scope));
            Assert.Single(listing.Unreadable);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Scoped_adapter_uses_a_builtin_workspace_credential_without_exposing_it()
    {
        using var remote = new FakeRemote("vault");
        var root = Path.Combine(Path.GetTempPath(), "external-secret-credential-" + Guid.NewGuid().ToString("N"));
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = Path.Combine(root, "workspace"),
                ["Secrets:KeyFile"] = Path.Combine(root, "keys", "secrets.kek")
            }).Build();
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero));
            var builtin = new BuiltInSecretStore(config, new ConfiguredKeyEncryptionKeySource(config, _ => null, _ => { }));
            var tokenBytes = Encoding.UTF8.GetBytes(remote.Token);
            try
            {
                await builtin.AppendVersionAsync(Scope, "VAULT_TOKEN", tokenBytes,
                    current => SecretVersionPolicy.Put(current, current?.Id ?? "", Scope, "VAULT_TOKEN", Owner,
                        clock.GetUtcNow().UtcDateTime), default);
            }
            finally { Array.Clear(tokenBytes); }
            var settings = new SecretBackendSettings(Path.Combine(root, "workspace", ".security", "secrets", "backends.json"));
            var project = SecretScope.ForProject("project-a");
            await settings.SaveAsync(Bind("vault", remote.Url) with
            { Scope = project.Key, CredentialReference = "secret://workspace/VAULT_TOKEN", CredentialEnvironmentVariable = null }, default);
            var scoped = new ScopedSecretStore(builtin, settings, new SingleClientFactory(remote.Client), clock,
                new SecretAuditLog(Path.Combine(root, "audit")));
            var provider = Provider(scoped, clock);
            var value = Value();
            await provider.PutAsync(project, "API_KEY", value, Owner);
            Assert.Equal(value, (await Resolve(provider, "secret://project-a/API_KEY")).Value);
            Assert.DoesNotContain(remote.Token, JsonSerializer.Serialize(await scoped.ListAsync(default)), StringComparison.Ordinal);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private static SecretBackendBinding Bind(string kind, string url, int ttl = 30) =>
        new("workspace", kind, url, kind == "vault" ? "secret" : null, kind == "onepassword" ? "vault-id" : null,
            null, "BACKEND_TOKEN", ttl);

    private static SecretProvider Provider(ISecretStore store, TimeProvider clock) =>
        new(store, new SecretAuditLog(Path.Combine(Path.GetTempPath(), "external-secret-" + Guid.NewGuid().ToString("N"))),
            new SecretValueScrubber(clock), clock, NullLogger<SecretProvider>.Instance);

    private static Task<ResolvedSecret> Resolve(SecretProvider provider, string reference)
    {
        var parsed = SecretReference.Parse(reference);
        return provider.GetForWorkloadAsync(parsed,
            new SecretWorkload(SecretWorkload.TaskRun, "runner", "project-a", null, [parsed.Name]), "task:test");
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class CapturingLogger : ILogger<SecretProvider>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed class FakeRemote : IDisposable
    {
        private readonly TestServer _server;
        private readonly Dictionary<string, VaultItem> _vaultItems = [];
        private JsonElement? _item;
        private int _itemVersion;
        public string Token { get; } = "token-" + Guid.NewGuid().ToString("N");
        public HttpClient Client { get; }
        public string Url => Client.BaseAddress!.ToString();
        public int ValueReads { get; private set; }
        public int PatchWrites { get; private set; }
        public int ItemVersion => _itemVersion;
        public string LastPatchBody { get; private set; } = string.Empty;
        public bool FailPatches { get; set; }
        public bool FailMetadataWrites { get; set; }
        public int ValueVersions => _vaultItems.Values.Sum(item => item.Values.Count);
        public string? Key { get; init; }
        public List<string> Requests { get; } = [];

        public FakeRemote(string kind)
        {
            _server = new TestServer(new WebHostBuilder().Configure(app => app.Run(context => Handle(context, kind))));
            Client = _server.CreateClient();
        }

        public HttpMessageHandler CreateHandler() => _server.CreateHandler();

        private sealed class VaultItem
        {
            public Dictionary<int, string> Values { get; } = [];
            public Dictionary<int, string> EmbeddedRecords { get; } = [];
            public HashSet<int> Deleted { get; } = [];
            public string? Record { get; set; }
        }

        private async Task Handle(HttpContext context, string kind)
        {
            var path = context.Request.Path.Value ?? "";
            Requests.Add(context.Request.Method + " " + path);
            var authenticated = kind == "vault"
                ? context.Request.Headers["X-Vault-Token"] == Token
                : context.Request.Headers.Authorization == "Bearer " + Token;
            if (!authenticated) { context.Response.StatusCode = 403; return; }
            if (kind == "vault") await Vault(context, path);
            else await OnePassword(context, path);
        }

        private async Task Vault(HttpContext context, string path)
        {
            if (context.Request.Method == "GET" && path.EndsWith("/config", StringComparison.Ordinal))
            {
                if (path != "/v1/secret/config") { context.Response.StatusCode = 404; return; }
                await context.Response.WriteAsJsonAsync(new { data = new { max_versions = 0, cas_required = false } });
                return;
            }
            if (context.Request.Method == "LIST")
            {
                if (ValueVersions == 0) { context.Response.StatusCode = 404; return; }
                await context.Response.WriteAsJsonAsync(new { data = new { keys = _vaultItems.Where(pair => pair.Value.Values.Count > 0)
                    .Select(pair => pair.Key).Append("__studio_metadata__/").ToArray() } });
                return;
            }
            if (path == "/v1/secret/data/studio-control-plane-kek" && context.Request.Method == "GET" && Key is not null)
            {
                await context.Response.WriteAsJsonAsync(new { data = new { data = new { value = Key } } });
                return;
            }
            var name = path.Split('/')[^1];
            if (!_vaultItems.TryGetValue(name, out var item)) _vaultItems[name] = item = new VaultItem();
            if (path.Contains("/metadata/", StringComparison.Ordinal))
            {
                if (context.Request.Method == "GET")
                {
                    if (item.Values.Count == 0) { context.Response.StatusCode = 404; return; }
                    var versions = item.Values.Keys.ToDictionary(version => version.ToString(),
                        version => new { destroyed = false, deletion_time = item.Deleted.Contains(version) ? "2026-10-20T09:00:00Z" : "" });
                    await context.Response.WriteAsJsonAsync(new { data = new { current_version = item.Values.Count, versions } });
                    return;
                }
                if (context.Request.Method == "DELETE") { _vaultItems.Remove(name); context.Response.StatusCode = 204; return; }
            }
            if (path.Contains("/data/", StringComparison.Ordinal))
            {
                if (path.Contains("/__studio_metadata__/", StringComparison.Ordinal))
                {
                    if (context.Request.Method == "GET")
                    {
                        if (item.Record is null) { context.Response.StatusCode = 404; return; }
                        await context.Response.WriteAsJsonAsync(new { data = new { data = new { record = item.Record } } });
                        return;
                    }
                    if (context.Request.Method == "POST")
                    {
                        if (FailMetadataWrites) { context.Response.StatusCode = 500; return; }
                        using var document = await JsonDocument.ParseAsync(context.Request.Body);
                        item.Record = document.RootElement.GetProperty("data").GetProperty("record").GetString();
                        await context.Response.WriteAsJsonAsync(new { data = new { version = 1 } });
                        return;
                    }
                }
                if (context.Request.Method == "POST")
                {
                    using var document = await JsonDocument.ParseAsync(context.Request.Body);
                    var cas = document.RootElement.GetProperty("options").GetProperty("cas").GetInt32();
                    if (cas != item.Values.Count) { context.Response.StatusCode = 400; return; }
                    var version = item.Values.Count + 1;
                    item.Values[version] = document.RootElement.GetProperty("data").GetProperty("value").GetString()!;
                    item.EmbeddedRecords[version] = document.RootElement.GetProperty("data").GetProperty("record").GetString()!;
                    await context.Response.WriteAsJsonAsync(new { data = new { version } });
                    return;
                }
                if (context.Request.Method == "GET")
                {
                    var version = int.Parse(context.Request.Query["version"]!);
                    if (!item.Values.TryGetValue(version, out var value) || item.Deleted.Contains(version))
                    { context.Response.StatusCode = 404; return; }
                    ValueReads++;
                    await context.Response.WriteAsJsonAsync(new { data = new { data = new { value, record = item.EmbeddedRecords[version] } } });
                    return;
                }
            }
            if (path.Contains("/delete/", StringComparison.Ordinal))
            {
                using var document = await JsonDocument.ParseAsync(context.Request.Body);
                foreach (var version in document.RootElement.GetProperty("versions").EnumerateArray()) item.Deleted.Add(version.GetInt32());
                context.Response.StatusCode = 204;
                return;
            }
            context.Response.StatusCode = 404;
        }

        private async Task OnePassword(HttpContext context, string path)
        {
            if (context.Request.Method == "GET" && path.EndsWith("/items", StringComparison.Ordinal))
            {
                var list = _item is null ? Array.Empty<object>() : new object[] { new { id = "item-id", title =
                    _item.Value.GetProperty("title").GetString() } };
                await context.Response.WriteAsJsonAsync(list);
                return;
            }
            if (context.Request.Method == "GET")
            {
                if (_item is null) { context.Response.StatusCode = 404; return; }
                ValueReads++;
                await context.Response.WriteAsJsonAsync(_item.Value);
                return;
            }
            if (context.Request.Method == "PATCH")
            {
                if (_item is null) { context.Response.StatusCode = 404; return; }
                using var document = await JsonDocument.ParseAsync(context.Request.Body);
                LastPatchBody = document.RootElement.GetRawText();
                if (FailPatches) { context.Response.StatusCode = 500; return; }
                var patch = Assert.Single(document.RootElement.EnumerateArray());
                Assert.Equal("replace", patch.GetProperty("op").GetString());
                Assert.Equal("/notesPlain", patch.GetProperty("path").GetString());
                var node = JsonNode.Parse(_item.Value.GetRawText())!.AsObject();
                node["notesPlain"] = patch.GetProperty("value").GetString();
                node["version"] = ++_itemVersion;
                _item = JsonSerializer.SerializeToElement(node);
                PatchWrites++;
                await context.Response.WriteAsJsonAsync(_item.Value);
                return;
            }
            if (context.Request.Method is "POST" or "PUT")
            {
                using var document = await JsonDocument.ParseAsync(context.Request.Body);
                var node = JsonNode.Parse(document.RootElement.GetRawText())!.AsObject();
                node["version"] = ++_itemVersion;
                _item = JsonSerializer.SerializeToElement(node);
                await context.Response.WriteAsJsonAsync(_item.Value);
                return;
            }
            if (context.Request.Method == "DELETE") { _item = null; context.Response.StatusCode = 204; return; }
            context.Response.StatusCode = 404;
        }

        public void Dispose() { Client.Dispose(); _server.Dispose(); }
    }
}
