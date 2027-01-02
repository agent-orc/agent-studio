using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.GitHubApp;
using AgentStudio.Host;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts.GitHubApp;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5513: which cause a failed clone reports, and when the host asks for tokens again.</summary>
public sealed class ProjectRepositoryAccessPolicyTests
{
    [Theory]
    [InlineData("fatal: unable to access 'https://github.com/o/r/': Could not resolve host: github.com", GitCloneFailure.Unreachable)]
    [InlineData("fatal: unable to access 'https://github.com/o/r/': The requested URL returned error: 503", GitCloneFailure.Unreachable)]
    [InlineData("remote: Repository not found.\nfatal: repository 'https://github.com/o/r/' not found", GitCloneFailure.NotFound)]
    [InlineData("fatal: could not read Username for 'https://github.com': terminal prompts disabled", GitCloneFailure.Denied)]
    [InlineData("fatal: unable to access 'https://github.com/o/r/': The requested URL returned error: 403", GitCloneFailure.Denied)]
    [InlineData("fatal: write error: No space left on device", GitCloneFailure.Other)]
    public void Git_output_names_the_kind_of_failure(string error, object expected)
        => Assert.Equal((GitCloneFailure)expected,
            GitCloneFailures.Classify(new GitProcessResult(128, "", error, GitProcessFailureKind.None)));

    [Fact]
    public void A_clone_that_ran_out_of_time_counts_as_no_answer()
        => Assert.Equal(GitCloneFailure.Unreachable,
            GitCloneFailures.Classify(new GitProcessResult(-1, "", "", GitProcessFailureKind.TimedOut)));

    [Fact]
    public void The_cause_follows_git_first_and_then_the_app()
    {
        var disconnected = new GitHubAppRepositoryReach(false, false, null);
        var selected = new GitHubAppRepositoryReach(true, false, "https://github.com/settings/installations/11");
        var missing = selected with { RepositoryMissing = true };

        Assert.Null(GitCloneFailures.Cause(GitCloneFailure.Other, AppTokenOutcome.NotCovered, selected));
        Assert.Equal(RepositoryCloneCauses.GitHubUnreachable, GitCloneFailures.Cause(GitCloneFailure.Unreachable, AppTokenOutcome.Issued, null));
        Assert.Equal(RepositoryCloneCauses.GitHubUnreachable, GitCloneFailures.Cause(GitCloneFailure.Denied, AppTokenOutcome.Unreachable, null));
        Assert.Equal(RepositoryCloneCauses.AppTokenRefused, GitCloneFailures.Cause(GitCloneFailure.Denied, AppTokenOutcome.Refused, null));
        Assert.Equal(RepositoryCloneCauses.RepositoryNotFound, GitCloneFailures.Cause(GitCloneFailure.NotFound, AppTokenOutcome.Issued, selected));
        Assert.Equal(RepositoryCloneCauses.AppNoAccess, GitCloneFailures.Cause(GitCloneFailure.Denied, AppTokenOutcome.Issued, selected));
        Assert.Equal(RepositoryCloneCauses.AppNotConnected, GitCloneFailures.Cause(GitCloneFailure.Denied, AppTokenOutcome.NotCovered, disconnected));
        Assert.Equal(RepositoryCloneCauses.AppNoAccess, GitCloneFailures.Cause(GitCloneFailure.NotFound, AppTokenOutcome.NotCovered, selected));
        Assert.Equal(RepositoryCloneCauses.RepositoryNotFound, GitCloneFailures.Cause(GitCloneFailure.NotFound, AppTokenOutcome.NotCovered, missing));
    }

    [Theory]
    [InlineData(null, "new", false, false, true, true)]
    [InlineData("old", "new", false, false, true, true)]
    [InlineData("new", "new", false, false, true, false)]
    [InlineData("old", null, false, false, true, false)]
    [InlineData(null, "new", true, false, true, false)]
    [InlineData(null, "new", false, true, true, false)]
    [InlineData(null, "new", false, false, false, false)]
    public void A_saved_url_starts_a_checkout_only_where_one_is_missing_and_possible(
        string? previous, string? url, bool archived, bool hasCheckout, bool issuesTokens, bool starts)
        => Assert.Equal(starts, ServerCheckoutStartPolicy.StartsOnSave(previous, url, archived, hasCheckout, issuesTokens));

    [Theory]
    [InlineData(true, "old", "new", false, true)]
    [InlineData(false, "old", "new", false, false)]
    [InlineData(true, "new", "new", false, false)]
    [InlineData(true, "old", null, false, false)]
    [InlineData(true, "old", "new", true, false)]
    public void Only_a_failed_clone_of_a_replaced_url_runs_again(
        bool failed, string? attempted, string? current, bool hasCheckout, bool again)
        => Assert.Equal(again, ServerCheckoutStartPolicy.ClonesAgain(failed, attempted, current, hasCheckout));

    [Fact]
    public async Task The_installation_link_matches_the_account_and_a_missing_one_leads_to_installing()
    {
        var api = new CloneGitHubApi { AllRepositories = true };
        using var http = new HttpClient(api);
        var broker = new GitHubAppBroker(new GitHubAppClient(http, api.Clock),
            new CloneAppVault(), new CloneCatalog(), api.Clock);

        Assert.Equal(new GitHubAppRepositoryReach(true, true, "https://github.com/settings/installations/11"),
            await broker.DescribeReachAsync(new("owner", "gone"), default));
        Assert.Equal(new GitHubAppRepositoryReach(true, true, "https://github.com/organizations/acme/settings/installations/12"),
            await broker.DescribeReachAsync(new("acme", "gone"), default));
        Assert.Equal(new GitHubAppRepositoryReach(true, false, "https://github.com/apps/slug/installations/new"),
            await broker.DescribeReachAsync(new("stranger", "repo"), default));
    }

    [Fact]
    public async Task A_newly_registered_repository_gets_its_host_token_without_waiting_for_the_interval()
    {
        var root = Path.Combine(Path.GetTempPath(), "clone-access-refresh-" + Guid.NewGuid().ToString("N"));
        var store = Path.Combine(root, "git-credentials");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 27, 9, 0, 0, TimeSpan.Zero));
        var api = new CloneGitHubApi { Clock = clock };
        using var http = new HttpClient(api);
        var catalog = new CloneCatalog();
        catalog.Urls.Enqueue("https://github.com/owner/first.git");
        catalog.Urls.Enqueue("https://github.com/owner/later.git");
        api.Covered["owner/first"] = 11;
        var broker = new GitHubAppBroker(new GitHubAppClient(http, clock), new CloneAppVault(), catalog, clock);
        var readiness = new GitHubAppHostCredentialReadiness();
        var service = new GitHubAppHostCredentialService(broker, new ConfigurationBuilder().Build(), clock,
            NullLogger<GitHubAppHostCredentialService>.Instance, store, readiness);
        try
        {
            await service.StartAsync(default);
            Assert.True(await readiness.WaitAsync(TimeSpan.FromSeconds(30), default));
            Assert.DoesNotContain("owner/later", File.ReadAllText(store));

            // The Owner extended the installation: the cached "not covered" must not answer either.
            api.Covered["owner/later"] = 11;
            broker.NotifyRepositoriesChanged("https://github.com/owner/later.git");

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!File.ReadAllText(store).Contains("owner/later", StringComparison.Ordinal)) await Task.Delay(20, deadline.Token);
        }
        finally
        {
            await service.StopAsync(default);
            clock.Advance(TimeSpan.FromMinutes(61));
            service.DropIfExpired();
            TestTempRoot.TryDelete(root);
        }
    }
}

/// <summary>
/// AGT-5513 end to end: the product's own Git clones "https://github.com/..." through
/// a local TLS stand-in that serves a private repository only to the issued token.
/// </summary>
[Trait("Category", "MachineBound")]
public sealed class ProjectRepositoryAccessTests : IAsyncLifetime
{
    private const string Url = "https://github.com/owner/private.git";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "clone-access-" + Guid.NewGuid().ToString("N"));
    private readonly CloneGitHubApi _api = new();
    private readonly CloneAppVault _vault = new();
    private readonly CapturedLogs _logs = new();
    private GitHubStandIn _github = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private (string Session, string Csrf) _owner;
    private (string Session, string Csrf) _operator;

    private string Workspace => Path.Combine(_root, "workspace");
    private string Credentials => Path.Combine(_root, "credentials");
    private string Checkouts => Path.Combine(Workspace, "repository-checkouts");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Workspace);
        Directory.CreateDirectory(Credentials);
        _github = new GitHubStandIn(Path.Combine(_root, "github"), _api);
        await SeedAsync("owner/private");
        _factory = Host();
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        _client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        var store = _factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = store.Bootstrap(new BootstrapRequest("clone.owner", "correct horse battery staple!", null));
        _owner = (owner.SessionToken, owner.CsrfToken);
        var user = store.CreateUser(new CreateUserRequest("clone.operator", "Operator", StudioRoles.Operator, ["*"], "temporary pass phrase!"));
        var login = store.Login(user.User.Username, user.TemporaryPassword, "ops|127.0.0.1");
        store.ChangePassword(store.AuthenticateSession(login.SessionToken)!,
            new ChangePasswordRequest(user.TemporaryPassword, "new permanent pass phrase!"));
        _operator = (login.SessionToken, login.CsrfToken);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        await _github.DisposeAsync();
        TestTempRoot.TryDelete(_root);
    }

    [Fact]
    public async Task A_new_project_clones_its_private_repository_with_a_token_of_its_own()
    {
        _api.Covered["owner/private"] = 11;
        string? seen = null;
        _github.OnServed = () => seen ??= InspectRunningClone();

        using var response = await SendAsync(HttpMethod.Post, "/api/projects", Project(Url));

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body);
        var project = Assert.Single(Registry.List());
        Assert.Equal(Path.Combine(Checkouts, project.Id), project.RepositoryPath);
        Assert.Equal(project.RepositoryPath, project.RootPath);
        Assert.Equal("private\n", File.ReadAllText(Path.Combine(project.RepositoryPath!, "README.md")));
        Assert.Equal(["private: contents=read, metadata=read"], _api.TokenRequests);
        var token = Assert.Single(_api.Tokens);
        Assert.Contains(token, _github.Tokens);
        Assert.Equal([token], _api.Revoked);
        Assert.Equal("token file present, token not in any command line", seen);
        var config = File.ReadAllText(Path.Combine(project.RepositoryPath!, ".git", "config"));
        Assert.Contains(Url, config);
        AssertNoToken(config, body);
    }

    [Fact]
    public async Task A_url_saved_later_starts_the_checkout_and_the_refresh_without_another_request()
    {
        _api.Covered["owner/private"] = 11;
        var refreshes = 0;
        _factory.Services.GetRequiredService<GitHubAppBroker>().RepositoriesChanged += () => refreshes++;
        using var created = await SendAsync(HttpMethod.Post, "/api/projects", Project(null));
        created.EnsureSuccessStatusCode();
        var id = Assert.Single(Registry.List()).Id;
        Assert.Equal(0, refreshes);

        using var saved = await SendAsync(HttpMethod.Put, $"/api/projects/{id}", new { repositoryUrl = Url });

        saved.EnsureSuccessStatusCode();
        Assert.Equal(1, refreshes);
        var status = await SettledAsync(id);
        Assert.Equal(("ready", (string?)null), (status.State, status.Error));
        Assert.Equal(status.RepositoryPath, Registry.FindById(id)!.RepositoryPath);
        AssertNoToken(File.ReadAllText(Path.Combine(status.RepositoryPath!, ".git", "config")));

        // The same URL again changes nothing, and an existing checkout is never replaced.
        using var again = await SendAsync(HttpMethod.Put, $"/api/projects/{id}", new { repositoryUrl = Url });
        again.EnsureSuccessStatusCode();
        Assert.Equal(1, refreshes);
        Assert.Single(_api.Tokens);
    }

    [Fact]
    public async Task A_failed_automatic_checkout_names_its_cause_and_the_manual_action_retries_it()
    {
        using var created = await SendAsync(HttpMethod.Post, "/api/projects", Project(null));
        created.EnsureSuccessStatusCode();
        var id = Assert.Single(Registry.List()).Id;
        using var saved = await SendAsync(HttpMethod.Put, $"/api/projects/{id}", new { repositoryUrl = Url });
        saved.EnsureSuccessStatusCode();
        var failed = await SettledAsync(id);
        Assert.Equal("failed", failed.State);
        Assert.Contains("https://github.com/settings/installations/11", failed.Error);
        AssertNothingLeft();

        _api.Covered["owner/private"] = 11;
        using var retried = await SendAsync(HttpMethod.Post, $"/api/projects/{id}/server-checkout", new { });
        Assert.Equal(HttpStatusCode.Accepted, retried.StatusCode);
        Assert.Equal("ready", (await SettledAsync(id)).State);
    }

    [Fact]
    public async Task A_url_corrected_while_its_clone_runs_is_cloned_next()
    {
        await SeedAsync("owner/right");
        _api.Covered["owner/private"] = 11;
        _api.Covered["owner/right"] = 11;
        using var created = await SendAsync(HttpMethod.Post, "/api/projects", Project(null));
        created.EnsureSuccessStatusCode();
        var id = Assert.Single(Registry.List()).Id;
        using var cloning = new ManualResetEventSlim();
        using var corrected = new ManualResetEventSlim();
        _github.OnServed = () => { cloning.Set(); corrected.Wait(TimeSpan.FromSeconds(30)); };
        using var wrong = await SendAsync(HttpMethod.Put, $"/api/projects/{id}", new { repositoryUrl = Url });
        wrong.EnsureSuccessStatusCode();
        Assert.True(cloning.Wait(TimeSpan.FromSeconds(30)));
        using var right = await SendAsync(HttpMethod.Put, $"/api/projects/{id}", new { repositoryUrl = "https://github.com/owner/right.git" });
        right.EnsureSuccessStatusCode();
        corrected.Set();

        var status = await SettledAsync(id);

        Assert.Equal(("ready", (string?)null), (status.State, status.Error));
        Assert.Contains("owner/right.git", File.ReadAllText(Path.Combine(status.RepositoryPath!, ".git", "config")));
    }

    [Theory]
    [InlineData("not-connected", "app-not-connected", "No GitHub App is connected")]
    [InlineData("no-access", "app-no-access", "https://github.com/settings/installations/11")]
    [InlineData("account-wide-installation", "repository-not-found", "does not exist on GitHub")]
    [InlineData("deleted", "repository-not-found", "does not exist on GitHub")]
    [InlineData("github-down", "github-unreachable", "GitHub did not answer")]
    [InlineData("refused", "app-token-refused", "got no access token")]
    public async Task Each_failure_names_its_cause_and_leaves_nothing_behind(string scenario, string cause, string message)
    {
        var url = Url;
        switch (scenario)
        {
            case "not-connected": _vault.Connected = false; break;
            case "account-wide-installation": _api.AllRepositories = true; break;
            case "deleted": url = "https://github.com/owner/deleted.git"; _api.Covered["owner/deleted"] = 11; break;
            case "github-down": _api.Down = true; _github.Down = true; break;
            case "refused": _api.Covered["owner/private"] = 11; _api.RefuseTokens = true; break;
        }

        using var response = await SendAsync(HttpMethod.Post, "/api/projects", Project(url));

        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(text);
        Assert.Equal("server-checkout-required", body.RootElement.GetProperty("code").GetString());
        Assert.Equal(cause, body.RootElement.GetProperty("cause").GetString());
        Assert.Contains(message, body.RootElement.GetProperty("error").GetString());
        Assert.Empty(Registry.List());
        var projects = Path.Combine(Workspace, "projects");
        Assert.Empty(Directory.Exists(projects) ? Directory.GetDirectories(projects, "PROJ-*") : []);
        AssertNothingLeft();
        AssertNoToken(text);
    }

    [Fact]
    public async Task Only_the_owner_registers_a_repository_and_a_refusal_reaches_no_git()
    {
        _api.Covered["owner/private"] = 11;
        using var created = await SendAsync(HttpMethod.Post, "/api/projects", Project(null));
        created.EnsureSuccessStatusCode();
        var id = Assert.Single(Registry.List()).Id;

        using var create = await SendAsync(HttpMethod.Post, "/api/projects",
            new { workspaceId = DefaultWorkspace.Id, displayName = "Refused", repositoryUrl = Url }, asOwner: false);
        using var update = await SendAsync(HttpMethod.Put, $"/api/projects/{id}", new { repositoryUrl = Url }, asOwner: false);

        foreach (var refused in new[] { create, update })
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("owner-required", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }
        Assert.Empty(_api.Tokens);
        Assert.Equal(0, _github.Requests);
        Assert.Equal("unavailable", Checkout.Get(id)!.State);
    }

    [Fact]
    public async Task Only_the_owner_receives_the_repositories_the_app_reaches()
    {
        _api.Listed.Enqueue(new { name = "Private", owner = new { login = "Owner" }, @private = true, default_branch = "trunk" });
        const string route = "/api/v1/management/github-app/repositories";

        using var refused = await SendAsync(HttpMethod.Get, route, new { }, asOwner: false);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.DoesNotContain("Private", await refused.Content.ReadAsStringAsync());
        using var anonymous = await _client.GetAsync(route);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var listed = await SendAsync(HttpMethod.Get, route, new { });
        var body = await listed.Content.ReadFromJsonAsync<GitHubAppReachableRepositories>();
        Assert.True(body!.Connected);
        Assert.Null(body.Problem);
        Assert.Equal([new GitHubAppReachableRepository("Owner/Private", "https://github.com/Owner/Private.git", true, "trunk")], body.Repositories);

        _vault.Connected = false;
        using var disconnected = await SendAsync(HttpMethod.Get, route, new { });
        body = await disconnected.Content.ReadFromJsonAsync<GitHubAppReachableRepositories>();
        Assert.False(body!.Connected);
        Assert.Empty(body.Repositories);
    }

    [Fact]
    public async Task An_unanswered_listing_is_named_instead_of_shown_as_complete()
    {
        _api.Down = true;

        using var listed = await SendAsync(HttpMethod.Get, "/api/v1/management/github-app/repositories", new { });

        var body = await listed.Content.ReadFromJsonAsync<GitHubAppReachableRepositories>();
        Assert.True(body!.Connected);
        Assert.Contains("GitHub did not list every repository", body.Problem);
    }

    [Fact]
    public async Task A_new_project_starts_on_its_branch_and_subfolder_in_a_free_folder()
    {
        _api.Covered["owner/private"] = 11;
        using var first = await SendAsync(HttpMethod.Post, "/api/projects", new { workspaceId = DefaultWorkspace.Id, displayName = "First" });
        first.EnsureSuccessStatusCode();
        var next = "PROJ-" + (int.Parse(Assert.Single(Registry.List()).Id[5..]) + 1).ToString("D3");
        var taken = Path.Combine(Checkouts, next);
        Directory.CreateDirectory(taken);
        File.WriteAllText(Path.Combine(taken, "notes.txt"), "keep me");

        using var response = await SendAsync(HttpMethod.Post, "/api/projects", new
        {
            workspaceId = DefaultWorkspace.Id, displayName = "Second", repositoryUrl = Url, integrationBranch = "develop",
        });

        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var project = Registry.FindById(next)!;
        Assert.Equal(taken + "-2", project.RepositoryPath);
        Assert.Equal("ref: refs/heads/develop", File.ReadAllText(Path.Combine(project.RepositoryPath!, ".git", "HEAD")).Trim());
        Assert.Equal("develop", _factory.Services.GetRequiredService<ProjectSettingsService>().Get("Second").IntegrationBranch);
        Assert.Equal("keep me", File.ReadAllText(Assert.Single(Directory.GetFileSystemEntries(taken))));
    }

    [Theory]
    [InlineData("missing/folder", null, "repository-subfolder-missing")]
    [InlineData(null, "invalid..branch", "integration-branch-invalid")]
    public async Task A_wrong_option_names_its_field_and_leaves_nothing_behind(string? repositorySubfolder, string? integrationBranch, string code)
    {
        _api.Covered["owner/private"] = 11;

        using var response = await SendAsync(HttpMethod.Post, "/api/projects", new
        {
            workspaceId = DefaultWorkspace.Id, displayName = "Wrong option", repositoryUrl = Url, repositorySubfolder, integrationBranch,
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Empty(Registry.List());
        AssertNothingLeft();
    }

    [Fact]
    public async Task Without_an_app_the_hosts_own_git_access_clones_as_before()
    {
        _vault.Connected = false;
        _github.Public = true;

        using var response = await SendAsync(HttpMethod.Post, "/api/projects", Project(Url));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(File.Exists(Path.Combine(Assert.Single(Registry.List()).RepositoryPath!, "README.md")));
        Assert.Empty(_api.Tokens);
        Assert.Empty(_github.Tokens);
    }

    [Fact]
    public async Task Beside_a_separate_task_server_the_host_clones_without_asking_for_a_token()
    {
        _api.Covered["owner/private"] = 11;
        _github.Public = true;
        var services = _factory.Services;
        var access = new ProjectRepositoryAccess(services.GetRequiredService<IProjectRepositoryAppCoverage>(),
            services.GetRequiredService<GitHubAppBroker>(), new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["TaskServer:BaseUrl"] = "http://127.0.0.1:1" }).Build(),
            NullLogger<ProjectRepositoryAccess>.Instance, _github.Environment, Credentials);

        var checkout = await access.CloneAsync(Url, Path.Combine(_root, "standalone"), null, default);

        Assert.False(access.IssuesTokens);
        Assert.True(File.Exists(Path.Combine(checkout, "README.md")));
        Assert.Empty(_api.Tokens);
    }

    private ProjectRegistry Registry => _factory.Services.GetRequiredService<ProjectRegistry>();
    private ProjectServerCheckoutService Checkout => _factory.Services.GetRequiredService<ProjectServerCheckoutService>();

    private static object Project(string? repositoryUrl)
        => new { workspaceId = DefaultWorkspace.Id, displayName = "Private Project", repositoryUrl };

    private WebApplicationFactory<Program> Host() => new TestHostFactory().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Test");
        builder.UseTestSettings(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Workspace,
            ["Secrets:KeyFile"] = Path.Combine(_root, "secrets.kek"),
            ["Security:Profile"] = "networked",
            ["AllowedHosts"] = "studio.test",
        });
        builder.ConfigureTestServices(services =>
        {
            TestHostFactory.RemoveBackgroundHostedServices(services);
            services.AddSingleton<ILoggerFactory>(_ => LoggerFactory.Create(logging =>
                logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs)));
            services.RemoveAll<GitHubAppBroker>();
            services.AddSingleton(provider => new GitHubAppBroker(
                new GitHubAppClient(new HttpClient(_api), _api.Clock), _vault,
                provider.GetRequiredService<IRegisteredRepositoryCatalog>(), _api.Clock));
            services.RemoveAll<ProjectRepositoryAccess>();
            services.AddSingleton(provider => new ProjectRepositoryAccess(
                provider.GetRequiredService<IProjectRepositoryAppCoverage>(), provider.GetRequiredService<GitHubAppBroker>(),
                provider.GetRequiredService<IConfiguration>(), provider.GetRequiredService<ILogger<ProjectRepositoryAccess>>(),
                _github.Environment, Credentials));
        });
    });

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object body, bool asOwner = true)
    {
        var (session, csrf) = asOwner ? _owner : _operator;
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
        request.Headers.Add("X-CSRF-Token", csrf);
        return await _client.SendAsync(request);
    }

    private async Task<ProjectServerCheckoutStatus> SettledAsync(string id)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            var status = Checkout.Get(id)!;
            Assert.NotEqual("missing", status.State);
            if (status.State != "running") return status;
            await Task.Delay(20, deadline.Token);
        }
    }

    private void AssertNothingLeft()
    {
        Assert.Empty(Directory.Exists(Checkouts) ? Directory.GetFileSystemEntries(Checkouts) : []);
        Assert.Empty(Directory.GetFileSystemEntries(Credentials));
    }

    private void AssertNoToken(params string[] texts)
    {
        Assert.Empty(Directory.GetFileSystemEntries(Credentials));
        Assert.NotEmpty(_logs.Lines);
        foreach (var token in _api.Tokens)
        {
            Assert.All(texts, text => Assert.DoesNotContain(token, text));
            Assert.DoesNotContain(_logs.Lines, line => line.Contains(token, StringComparison.Ordinal));
        }
    }

    /// <summary>Runs while Git waits for the stand-in's answer, so the clone's files and processes are live.</summary>
    private string InspectRunningClone()
    {
        var token = Assert.Single(_api.Tokens);
        var store = Directory.GetFiles(Credentials, "git-credentials", SearchOption.AllDirectories);
        if (store.Length != 1 || !File.ReadAllText(store[0]).Contains(token, StringComparison.Ordinal)) return "no token file";
        if (OperatingSystem.IsWindows()) return "token file present, token not in any command line";
        if (File.GetUnixFileMode(store[0]) != (UnixFileMode.UserRead | UnixFileMode.UserWrite)) return "token file is readable by others";
        var clones = 0;
        foreach (var process in Directory.GetDirectories("/proc").Where(path => int.TryParse(Path.GetFileName(path), out _)))
        {
            string command;
            try { command = File.ReadAllText(Path.Combine(process, "cmdline")); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            if (command.Contains(token, StringComparison.Ordinal)) return "token in a command line";
            if (command.Contains(Checkouts, StringComparison.Ordinal)) clones++;
        }
        return clones > 0 ? "token file present, token not in any command line" : "clone process not seen";
    }

    private async Task SeedAsync(string repository)
    {
        var bare = Path.Combine(_root, "github", repository + ".git");
        var seed = Path.Combine(_root, "seed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(bare);
        Directory.CreateDirectory(seed);
        await GitAsync(bare, "init", "--bare", "-b", "main", ".");
        await GitAsync(seed, "init", "-b", "main");
        File.WriteAllText(Path.Combine(seed, "README.md"), "private\n");
        await GitAsync(seed, "add", "README.md");
        await GitAsync(seed, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-m", "initial");
        await GitAsync(seed, "push", bare, "main");
        await GitAsync(bare, "update-server-info");
    }

    private static async Task GitAsync(string directory, params string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git")
            { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var result = await GitProcessBoundary.RunAsync(start, null, TimeSpan.FromSeconds(60), default);
        Assert.True(result.Success, result.StandardError);
    }
}

/// <summary>GitHub's API as the App sees it: which repositories it covers, and the tokens it handed out.</summary>
internal sealed class CloneGitHubApi : HttpMessageHandler
{
    public ConcurrentDictionary<string, long> Covered { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentQueue<object> Listed { get; } = new();
    public ConcurrentQueue<string> TokenRequests { get; } = new();
    public ConcurrentQueue<string> Tokens { get; } = new();
    public ConcurrentQueue<string> Revoked { get; } = new();
    public TimeProvider Clock { get; init; } = new FakeTimeProvider(new DateTimeOffset(2026, 12, 27, 9, 0, 0, TimeSpan.Zero));
    public bool AllRepositories { get; set; }
    public bool RefuseTokens { get; set; }
    public bool Down { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Down) throw new HttpRequestException("No route to GitHub.");
        var parts = request.RequestUri!.AbsolutePath.Trim('/').Split('/');
        switch (parts)
        {
            case ["repos", var owner, var name, "installation"]:
                return Covered.TryGetValue($"{owner}/{name}", out var id)
                    ? Answer(HttpStatusCode.OK, new { id }) : Answer(HttpStatusCode.NotFound, new { message = "Not Found" });
            case ["app", "installations", _]:
                return Answer(HttpStatusCode.OK, new { repository_selection = AllRepositories ? "all" : "selected" });
            case ["app", "installations", _, "access_tokens"]:
                if (RefuseTokens) return Answer(HttpStatusCode.Forbidden, new { message = "This installation has been suspended" });
                using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                {
                    var token = "installation-" + Guid.NewGuid().ToString("N");
                    var permissions = body.RootElement.GetProperty("permissions").Deserialize<Dictionary<string, string>>()!;
                    // A listing token names no repository; only repository tokens are the clone's.
                    if (body.RootElement.TryGetProperty("repositories", out var names))
                    {
                        TokenRequests.Enqueue(string.Join(",", names.EnumerateArray().Select(item => item.GetString())) + ": "
                            + string.Join(", ", permissions.Select(item => item.Key + "=" + item.Value)));
                        Tokens.Enqueue(token);
                    }
                    return Answer(HttpStatusCode.Created, new { token, expires_at = Clock.GetUtcNow().UtcDateTime.AddHours(1), permissions });
                }
            case ["installation", "token"]:
                Revoked.Enqueue(request.Headers.Authorization!.Parameter!);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            case ["installation", "repositories"]:
                return Answer(HttpStatusCode.OK, new { repositories = Listed.ToArray() });
            default:
                throw new InvalidOperationException("Unscripted GitHub call: " + request.RequestUri);
        }
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, object body)
        => new(status) { Content = JsonContent.Create(body) };
}

internal sealed class CloneAppVault : IGitHubAppVault
{
    private static readonly string Key = CreateKey();

    public bool Connected { get; set; } = true;

    private static string CreateKey()
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportRSAPrivateKeyPem();
    }

    public Task<GitHubAppConnection?> LoadConnectionAsync(CancellationToken ct) => Task.FromResult(!Connected ? null
        : new GitHubAppConnection(1, "slug", "name", "client", "owner", "https://github.com/apps/slug", DateTime.UnixEpoch, "owner",
            ["contents"], [new GitHubAppInstallation(11, "owner", "User", DateTime.UnixEpoch, "owner"),
                new GitHubAppInstallation(12, "acme", "Organization", DateTime.UnixEpoch, "owner")]));
    public Task SaveConnectionAsync(GitHubAppConnection connection, CancellationToken ct) => Task.CompletedTask;
    public Task DeleteConnectionAsync(CancellationToken ct) => Task.CompletedTask;
    public Task<GitHubAppSecrets?> ReadSecretsAsync(CancellationToken ct)
        => Task.FromResult<GitHubAppSecrets?>(new GitHubAppSecrets(Key, "client-secret"));
    public Task WriteSecretsAsync(GitHubAppSecrets secrets, string actor, CancellationToken ct) => Task.CompletedTask;
    public Task DeleteSecretsAsync(string actor, CancellationToken ct) => Task.CompletedTask;
}

internal sealed class CloneCatalog : IRegisteredRepositoryCatalog
{
    public ConcurrentQueue<string> Urls { get; } = new();

    public Task<IReadOnlyList<RegisteredRepository>> ListAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RegisteredRepository>>([.. Urls.Select(url => new RegisteredRepository(url, url))]);
}

internal sealed class CapturedLogs : ILoggerProvider, ILogger
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception) + exception);
    public void Dispose() { }
}

/// <summary>
/// github.com for Git alone: an HTTP proxy that ends the TLS connection itself and
/// serves bare repositories as static files, to a caller with an issued token.
/// </summary>
internal sealed class GitHubStandIn : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 _certificate;
    private readonly CancellationTokenSource _stop = new();
    private readonly string _root;
    private readonly CloneGitHubApi _api;
    private readonly Task _accepting;
    private int _requests;

    public GitHubStandIn(string root, CloneGitHubApi api)
    {
        _root = root;
        _api = api;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=github.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UnixEpoch, new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero));
        _certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public bool Down { get; set; }
    public bool Public { get; set; }
    public Action? OnServed { get; set; }
    public int Requests => _requests;
    public ConcurrentQueue<string> Tokens { get; } = new();

    public IReadOnlyDictionary<string, string?> Environment => new Dictionary<string, string?>
    {
        ["https_proxy"] = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}",
        ["no_proxy"] = null,
        ["NO_PROXY"] = null,
        ["GIT_SSL_NO_VERIFY"] = "1",
        ["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
    };

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting;
        _certificate.Dispose();
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var connection = client;
        try
        {
            var plain = client.GetStream();
            await ReadHeadAsync(plain);
            await plain.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray());
            await using var secure = new SslStream(plain);
            await secure.AuthenticateAsServerAsync(_certificate);
            while (await ReadHeadAsync(secure) is { Length: > 0 } head)
            {
                Interlocked.Increment(ref _requests);
                var (status, content) = Answer(head);
                var header = $"HTTP/1.1 {status}\r\nContent-Length: {content.Length}\r\nContent-Type: text/plain\r\n"
                    + (status.StartsWith("401", StringComparison.Ordinal) ? "WWW-Authenticate: Basic realm=\"GitHub\"\r\n" : "") + "\r\n";
                await secure.WriteAsync(Encoding.ASCII.GetBytes(header));
                await secure.WriteAsync(content);
                await secure.FlushAsync();
            }
        }
        catch (Exception exception) when (exception is IOException or System.Security.Authentication.AuthenticationException) { }
    }

    private (string Status, byte[] Content) Answer(string head)
    {
        if (Down) return ("503 Service Unavailable", []);
        var lines = head.Split("\r\n");
        var authorization = lines.FirstOrDefault(line => line.StartsWith("Authorization: Basic ", StringComparison.OrdinalIgnoreCase));
        if (!Public)
        {
            var secret = authorization is null ? null : Encoding.UTF8.GetString(Convert.FromBase64String(authorization[21..].Trim()));
            if (secret is null || !_api.Tokens.Any(token => secret == GitHubAppBroker.CredentialUsername + ":" + token))
                return ("401 Unauthorized", []);
            Tokens.Enqueue(secret[(secret.IndexOf(':') + 1)..]);
        }
        var path = Path.GetFullPath(Path.Combine(_root, lines[0].Split(' ')[1].Split('?')[0].TrimStart('/')));
        if (!path.StartsWith(_root, StringComparison.Ordinal) || !File.Exists(path)) return ("404 Not Found", []);
        OnServed?.Invoke();
        return ("200 OK", File.ReadAllBytes(path));
    }

    private static async Task<string> ReadHeadAsync(Stream stream)
    {
        var head = new StringBuilder();
        var next = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(next) == 0) return "";
            head.Append((char)next[0]);
        }
        return head.ToString();
    }
}
