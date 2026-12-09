using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.AttemptCredentials;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Contracts.GitHubApp;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

/// <summary>The App connection in a Task Server's encrypted root store.</summary>
public sealed class GitHubAppRouteTests
{
    [Fact]
    public async Task The_connection_and_its_secrets_round_trip_through_the_root_store()
    {
        var roots = new MemoryRoots();
        var vault = new AttemptRootGitHubAppVault(roots);
        var secrets = new GitHubAppSecrets("pem-" + Guid.NewGuid().ToString("N"), "client-" + Guid.NewGuid().ToString("N"));
        var connection = new GitHubAppConnection(1, "slug", "name", "client-id", "owner", "https://github.com/apps/slug",
            DateTime.UnixEpoch, "owner", ["contents"],
            [new GitHubAppInstallation(11, "owner", "User", DateTime.UnixEpoch, "owner")]);

        Assert.Null(await vault.LoadConnectionAsync(default));
        Assert.Null(await vault.ReadSecretsAsync(default));

        await vault.WriteSecretsAsync(secrets, "owner", default);
        await vault.SaveConnectionAsync(connection, default);

        Assert.Equal(secrets, await vault.ReadSecretsAsync(default));
        var loaded = await vault.LoadConnectionAsync(default);
        Assert.Equal(11, Assert.Single(loaded!.Installations).Id);
        Assert.DoesNotContain(secrets.PrivateKeyPem, roots.Values["github-app-connection"], StringComparison.Ordinal);

        await vault.DeleteSecretsAsync("owner", default);
        await vault.DeleteConnectionAsync(default);
        Assert.Empty(roots.Values);
    }

    [Fact]
    public async Task An_attempt_without_an_imported_root_and_without_an_app_is_refused()
    {
        using var http = new HttpClient();
        var issuer = new GitHubAppTokenIssuer(http, new MemoryRoots());

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            issuer.IssueReadAsync("repository-one", "https://github.com/example/one.git", default));

        Assert.Contains("not provisioned", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Attempt_source_uses_the_deposited_repository_root_and_revokes_its_read_token()
    {
        const string repositoryKey = "repository-one";
        const string repositoryUrl = "https://github.com/example/one.git";
        var rootName = "github-app-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(repositoryKey)));
        var roots = new MemoryRoots();
        using var signingKey = RSA.Create(2048);
        await roots.WriteAsync(rootName, JsonSerializer.Serialize(
            new GitHubAppRoot(17, 42, 123, repositoryUrl, signingKey.ExportPkcs8PrivateKeyPem())), default);
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero));
        var token = "fixture-" + Guid.NewGuid().ToString("N");
        var github = new AttemptGitHub(token, clock.GetUtcNow().AddHours(1));
        using var http = new HttpClient(github);
        var issuer = new GitHubAppTokenIssuer(http, roots, clock: clock);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            issuer.IssueReadAsync(repositoryKey, "https://github.com/example/other.git", default));
        var issued = await issuer.IssueReadAsync(repositoryKey, repositoryUrl, default);
        Assert.Equal(123, issued.RepositoryId);
        Assert.True(await issuer.RevokeAsync(issued.Value, default));
        Assert.Equal(2, github.Requests);
    }

    private sealed class AttemptGitHub(string token, DateTimeOffset expiry) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            if (request.Method == HttpMethod.Delete)
            {
                Assert.Equal("/installation/token", request.RequestUri!.AbsolutePath);
                Assert.Equal(token, request.Headers.Authorization?.Parameter);
                return new(HttpStatusCode.NoContent);
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/app/installations/42/access_tokens", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal(123, Assert.Single(body.RootElement.GetProperty("repository_ids").EnumerateArray()).GetInt64());
            Assert.Equal("read", body.RootElement.GetProperty("permissions").GetProperty("contents").GetString());
            return new(HttpStatusCode.Created)
            {
                Content = JsonContent.Create(new { token, expires_at = expiry, permissions = new { contents = "read" } }),
            };
        }
    }

    [Fact]
    public void Pushing_through_a_repository_token_is_never_assumed()
    {
        foreach (var kind in new[] { TaskServerPrincipalKinds.Runner, TaskServerPrincipalKinds.Studio, TaskServerPrincipalKinds.Engine })
            Assert.DoesNotContain(TaskServerScopes.RepositoriesWrite, TaskServerStore.DefaultScopes(kind));
        var coding = TaskServerStore.DefaultScopes(TaskServerPrincipalKinds.Runner, repositoryWrite: true);
        Assert.Contains(TaskServerScopes.RepositoriesWrite, coding);
        Assert.Contains(TaskServerScopes.ReviewsClaim, coding);
    }

    [Fact]
    public async Task Enrolment_decides_write_access_and_enrolling_again_can_change_it()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero));
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);
        await store.InitializeAsync();
        var owner = await StudioFactorTestHelper.RegisterOwnerAsync(store, clock.GetUtcNow().UtcDateTime);

        async Task<bool> EnrolAsync(bool repositoryWrite)
        {
            var issued = await store.CreateEnrolmentAsync(
                new CreateEnrolmentRequest("runner:host-a", TaskServerPrincipalKinds.Runner, "host-a", RepositoryWrite: repositoryWrite),
                "owner", default, await owner.VerifyAsync(store, clock));
            await store.ExchangeEnrolmentAsync(new ExchangeEnrolmentRequest(issued.EnrolmentCode, issued.InstallationId), default);
            return (await store.ListPrincipalsAsync(default)).Single(item => item.PrincipalId == "runner:host-a")
                .Scopes.Contains(TaskServerScopes.RepositoriesWrite);
        }

        Assert.False(await EnrolAsync(false));
        Assert.True(await EnrolAsync(true));
        Assert.False(await EnrolAsync(false));
    }

    private sealed class MemoryRoots : IAttemptRootSecretStore
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
        public Task<string?> ReadAsync(string name, CancellationToken ct)
            => Task.FromResult(Values.TryGetValue(name, out var value) ? value : null);
        public Task WriteAsync(string name, string value, CancellationToken ct) { Values[name] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string name, CancellationToken ct) { Values.Remove(name); return Task.CompletedTask; }
        public Task EnsureWritableAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
