using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgentStudio.Management;
using AgentStudio.Git;
using AgentStudio.GitHubApp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using AgentStudio.Projects.HostedGit;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts.GitHubApp;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

public sealed class HostedGitRepositoryTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Hosted_repository_supports_coding_review_integration_and_restore()
    {
        if (OperatingSystem.IsWindows()) return;
        using var backup = new BackupFixture();
        HttpClient? api = null;
        await using var proxy = new LoopbackHttpServer(async context =>
        {
            using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method),
                context.Request.Path + context.Request.QueryString);
            if (HttpMethods.IsPost(context.Request.Method)) request.Content = new StreamContent(context.Request.Body);
            foreach (var header in context.Request.Headers)
            {
                if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                    request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
            using var response = await api!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers.Concat(response.Content.Headers))
                if (!header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                    context.Response.Headers[header.Key] = header.Value.ToArray();
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        });
        var host = new Host(backup.Workspace, proxy.BaseUrl);
        await host.InitializeAsync();
        try
        {
            using var client = host.Factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
            api = client;
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var security = host.Services.GetRequiredService<AccessSecurityStore>();
            var owner = security.Bootstrap(new BootstrapRequest("hosted.owner", "a long password for hosted test", "Owner"));
            using var createProject = new HttpRequestMessage(HttpMethod.Post, "/api/projects")
            {
                Content = JsonContent.Create(new
                {
                    workspaceId = DefaultWorkspace.Id, displayName = "Hosted benchmark", shortCode = "HB",
                }),
            };
            createProject.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={owner.SessionToken}");
            createProject.Headers.Add("X-CSRF-Token", owner.CsrfToken);
            createProject.Headers.Add("Sec-Fetch-Site", "same-origin");
            using var projectResponse = await client.SendAsync(createProject);
            projectResponse.EnsureSuccessStatusCode();
            var projects = host.Services.GetRequiredService<ProjectRegistry>();
            var project = Assert.Single(projects.List(), project => project.DisplayName == "Hosted benchmark");
            var route = $"/api/projects/{project.Id}/hosted-repository";
            var operatorToken = security.CreateApiToken(new CreateApiTokenRequest("hosted setup", StudioRoles.Operator,
                [project.Id], null), owner.User.Id);
            using var createHosted = new HttpRequestMessage(HttpMethod.Post, route);
            createHosted.Headers.Authorization = new AuthenticationHeaderValue("Bearer", operatorToken.Secret);
            using var created = await client.SendAsync(createHosted);
            var creationBody = await created.Content.ReadAsStringAsync();
            Assert.True(created.IsSuccessStatusCode, creationBody);
            var repository = await created.Content.ReadFromJsonAsync<CreateHostedRepositoryResponse>() ?? throw new InvalidDataException();
            var url = repository.RepositoryUrl;
            using var retryRequest = new HttpRequestMessage(HttpMethod.Post, route);
            retryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", operatorToken.Secret);
            using var retried = await client.SendAsync(retryRequest);
            retried.EnsureSuccessStatusCode();

            var broker = host.Services.GetRequiredService<GitHubAppBroker>();
            async Task<RepositoryCredential> RunnerCredential(string name, string scope, string access)
            {
                var enrollment = security.CreateEnrollment(new RunnerEnrollmentRequest(name,
                    [.. RunnerScopes.Minimum, scope], null, null, [project.Id]));
                var runner = security.EnrollRunner(enrollment.Code);
                using var request = new HttpRequestMessage(HttpMethod.Post,
                    $"/api/v1/runners/{runner.Runner.Id}/repository-credentials")
                {
                    Content = JsonContent.Create(new RepositoryCredentialsRequest(access)),
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", runner.Secret);
                request.Headers.Add("X-Client-Id", runner.Runner.Id);
                using var result = await client.SendAsync(request);
                Assert.True(result.IsSuccessStatusCode, await result.Content.ReadAsStringAsync());
                return Assert.Single((await result.Content.ReadFromJsonAsync<RepositoryCredentialsResponse>())!.Credentials);
            }
            var coding = await RunnerCredential("fake coding host", RunnerScopes.RepositoryWrite, RepositoryAccess.Write);
            var review = await RunnerCredential("fake review host", RunnerScopes.RepositoryRead, RepositoryAccess.Read);
            var root = Path.Combine(backup.Root, "fake-coding-attempt");
            Directory.CreateDirectory(root);
            await Git(root, coding, true, "clone", "--branch", repository.IntegrationBranch, url, "checkout");
            var checkout = Path.Combine(root, "checkout");
            await Git(checkout, coding, true, "checkout", "-b", "task/HB-1");
            // Stand-in for a coding CLI writing its requested file.
            File.WriteAllText(Path.Combine(checkout, "attempt.txt"), "fake coding attempt\n");
            await Git(checkout, coding, true, "add", "attempt.txt");
            await Git(checkout, coding, true, "-c", "user.name=Fake CLI", "-c", "user.email=cli@example.invalid", "commit", "-m", "Fake coding attempt");
            await Git(checkout, coding, true, "push", "origin", "HEAD:refs/heads/task/HB-1");
            await Git(checkout, coding, false, "push", "origin", "HEAD:refs/heads/develop");
            await Git(checkout, repository.SetupCredential, false, "push", "origin", "HEAD:refs/heads/develop");
            var operatorCredential = repository.SetupCredential with { Token = operatorToken.Secret };
            await Git(checkout, operatorCredential, true, "push", "origin", "HEAD:refs/heads/main");
            await Git(checkout, operatorCredential, false, "push", "origin", "HEAD:refs/heads/develop");

            await Git(root, review, true, "clone", url, "review");
            await Git(checkout, review, false, "push", "origin", "HEAD:refs/heads/refused");
            // Exercise the same gated publication path used by monolith integration.
            var hostStore = Path.Combine(backup.Root, "host-credentials", "credentials");
            var hostCredentials = new GitHubAppHostCredentialService(broker,
                host.Services.GetRequiredService<IConfiguration>(), host.Services.GetRequiredService<TimeProvider>(),
                NullLogger<GitHubAppHostCredentialService>.Instance, hostStore);
            await hostCredentials.RefreshAsync(default);
            await Git(checkout, coding, true, "update-ref", "refs/heads/develop", "HEAD");
            var publication = await host.Services.GetRequiredService<GitService>()
                .PushIntegrationBranchAsync(checkout, "develop");
            Assert.True(publication.Success, publication.Error);
            output.WriteLine($"Studio integration pushed develop at {publication.Sha} ({publication.Status}).");

            var key = Path.Combine(backup.Workspace, ".security", "hosted-git.key");
            var oldClock = new FakeTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var expired = new HostedRepositoryCredentials(proxy.BaseUrl, key, oldClock).Issue(url, HostedRepositoryCredentials.Coding);
            await Git(checkout, expired, false, "ls-remote", url);
            await Git(checkout, null, false, "ls-remote", url);
            Assert.True(host.Services.GetRequiredService<HostedRepositoryCredentials>().Revoke(coding.Token));
            await Git(checkout, coding, false, "ls-remote", url);

            var bare = host.Services.GetRequiredService<HostedGitRepository>().PathFor(project);
            var refs = await HostedGitRepository.GitAsync(bare, ["show-ref"], default);
            var service = backup.Service(new FakeTimeProvider(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero)), target: null);
            var record = await service.CreateAsync("hosted-git-test", default);
            var restore = Path.Combine(backup.Root, "restore");
            BackupRestore.Restore(backup.Catalog.ArchivePath(record.Id), BackupKey.Load(backup.KeyFile),
                new BackupRestorePlan(new Dictionary<string, string>(), false, restore));
            var restored = Path.Combine(restore, "workspace", Path.GetRelativePath(backup.Workspace, bare));
            Assert.Equal(refs, await HostedGitRepository.GitAsync(restored, ["show-ref"], default));
            output.WriteLine("Restored refs:\n" + refs);
        }
        finally
        {
            GitHubAppGitRouting.Disable();
            await host.DisposeAsync();
        }
    }

    private async Task Git(string directory, RepositoryCredential? credential, bool success, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        var store = Path.Combine(directory, "test-credentials");
        var config = store + ".config";
        if (credential is not null)
        {
            RepositoryGitCredentialFiles.WriteProtected(store, RepositoryGitCredentialFiles.RenderGitStore([credential]));
            RepositoryGitCredentialFiles.WriteProtected(config, RepositoryGitCredentialFiles.RenderGitConfig(store, [credential]));
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("include.path=" + config);
        }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            var result = await AgentStudio.Git.GitProcessBoundary.RunAsync(start, null, TimeSpan.FromSeconds(30), default);
            output.WriteLine($"git {string.Join(' ', arguments)}\n{result.StandardOutput}{result.StandardError}");
            Assert.Equal(success, result.Success);
        }
        finally
        {
            File.Delete(store);
            File.Delete(config);
        }
    }

    private sealed class Host(string workspace, string url) : SharedHostFixture
    {
        protected override IEnumerable<KeyValuePair<string, string?>> Settings() =>
        [
            new("TaskRepository", workspace),
            new("Security:Profile", "networked"),
            new("AllowedHosts", "*"),
            new("HostedGit:BaseUrl", url),
            new("HostedGit:KeyFile", Path.Combine(workspace, ".security", "hosted-git.key")),
        ];
    }
}
