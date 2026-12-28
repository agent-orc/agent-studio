extern alias Runner;

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.Operator;
using AgentStudio.TaskServer.Contracts;
using static AgentStudio.TaskServer.Contracts.RunnerEnrollmentRequestProtocol;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.Clients;
using AgentStudio.Projects;
using AgentStudio.Registry;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

using RClient = Runner::AgentRunner.TaskServerClient;
using RClaim = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimRequest;
using RAcquire = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseAcquireRequest;
using RComplete = AgentStudio.TaskServer.Contracts.RunnerWire.RemoteRunCompletionRequest;

namespace AgentStudio.Tests;

/// <summary>
/// Sign-in, bootstrap, runner enrollment and address checks through the real
/// networked pipeline.
///
/// <para>The tests share two hosts (AGT-3861): one behind a private edge and
/// one behind the public Cloudflare edge, the only setting a test chose that
/// the host reads at start. The client address and the clock of the access
/// store are chosen per test through <see cref="Ready"/>, and
/// <see cref="NetworkedHost.Reset"/> gives each test an empty access store, a
/// healthy login address and an empty project, as a fresh host showed
/// them. Passwords are hashed with <see cref="LowCostPasswordHashes"/>.</para>
/// </summary>
[TestCaseOrderer(SharedHostTestOrder.TypeName, SharedHostTestOrder.AssemblyName)]
public sealed class NetworkedSecurityEndpointTests
    : IClassFixture<NetworkedSecurityEndpointTests.PrivateEdgeHost>, IClassFixture<NetworkedSecurityEndpointTests.PublicEdgeHost>
{
    private readonly PrivateEdgeHost _host;
    private readonly PublicEdgeHost _publicEdge;
    private readonly string _workspace;

    public NetworkedSecurityEndpointTests(PrivateEdgeHost host, PublicEdgeHost publicEdge)
    {
        _host = host;
        _publicEdge = publicEdge;
        _workspace = host.Workspace;
        host.Reset();
        publicEdge.Reset();
    }

    public sealed class PrivateEdgeHost() : NetworkedHost("studio-networked-endpoints-", publicCloudflareEdge: false);

    public sealed class PublicEdgeHost() : NetworkedHost("studio-networked-public-edge-", publicCloudflareEdge: true);

    /// <summary>The networked host with the project <c>networked-smoke</c>.</summary>
    public abstract class NetworkedHost(string prefix, bool publicCloudflareEdge) : SharedTestHost(prefix)
    {
        private readonly SwitchableClock _clock = new();
        private NetworkedLoginAddressHealth? _addressHealth;
        private IPAddress? _remoteIp;

        public string Workspace => Path.Combine(Root, "workspace");

        public string ProjectPath => Path.Combine(Workspace, "projects", "networked-smoke");

        protected override void ConfigureHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Test");
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new RemoteIpStartupFilter(() => _remoteIp));
                services.AddSingleton(provider =>
                {
                    _clock.Current = provider.GetRequiredService<TimeProvider>();
                    return LowCostPasswordHashes.Store(provider, _clock);
                });
                // Resolved per request, so each test reads one made after its Reset.
                services.AddTransient(provider => _addressHealth ??=
                    new NetworkedLoginAddressHealth(provider.GetRequiredService<TimeProvider>()));
            });
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = Workspace,
                ["Secrets:KeyFile"] = Path.Combine(Root, "secrets.kek"),
                ["Security:Profile"] = "networked",
                ["Security:BootstrapCode"] = "website-setup-code",
                ["Security:TrustedProxyAddresses"] = "172.30.83.3",
                ["Security:PublicCloudflareEdge"] = publicCloudflareEdge ? "true" : "false",
                ["AllowedHosts"] = "studio.test",
                ["WatchPaths:0:Name"] = "networked-smoke",
                ["WatchPaths:0:Path"] = ProjectPath,
                ["WatchPaths:0:RootPath"] = ProjectPath,
                ["WatchPaths:0:RepositoryPath"] = ProjectPath,
            }));
        }

        public override Task InitializeAsync()
        {
            Directory.CreateDirectory(ProjectPath);
            return base.InitializeAsync();
        }

        /// <summary>
        /// Empties the access store and the project, and puts back a healthy
        /// login address, no client address and the host's clock.
        /// </summary>
        public void Reset()
        {
            _remoteIp = null;
            _clock.Current = Services.GetRequiredService<TimeProvider>();
            _addressHealth = null;
            Services.GetRequiredService<AccessSecurityStore>().ResetForTests();
            foreach (var entry in new DirectoryInfo(ProjectPath).EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo directory) directory.Delete(recursive: true);
                else entry.Delete();
            }
            Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        }

        /// <summary>The host as a test sees it, after a rescan of what the test wrote so far.</summary>
        public WebApplicationFactory<Program> Ready(string? remoteIp, TimeProvider? clock)
        {
            _remoteIp = remoteIp is null ? null : IPAddress.Parse(remoteIp);
            if (clock is not null) _clock.Current = clock;
            Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
            return Factory;
        }
    }

    private WebApplicationFactory<Program> Ready(string? remoteIp = null, bool publicCloudflareEdge = false,
        TimeProvider? clock = null)
        => publicCloudflareEdge ? _publicEdge.Ready(remoteIp, clock) : _host.Ready(remoteIp, clock);

    [Fact]
    public async Task Repository_url_added_later_offers_owner_checkout_and_leaves_a_taken_folder_alone()
    {
        var factory = Ready();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = store.Bootstrap(new BootstrapRequest("checkout.owner", "correct horse battery staple!", null));
        var user = store.CreateUser(new CreateUserRequest("checkout.operator", "Operator", StudioRoles.Operator, ["*"], "temporary pass phrase!"));
        var op = store.Login(user.User.Username, user.TemporaryPassword, "ops|127.0.0.1");
        store.ChangePassword(store.AuthenticateSession(op.SessionToken)!,
            new ChangePasswordRequest(user.TemporaryPassword, "new permanent pass phrase!"));

        async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null, bool asOwner = true)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={(asOwner ? owner.SessionToken : op.SessionToken)}");
            request.Headers.Add("X-CSRF-Token", asOwner ? owner.CsrfToken : op.CsrfToken);
            if (body is not null) request.Content = JsonContent.Create(body);
            return await client.SendAsync(request);
        }

        using var created = await Send(HttpMethod.Post, "/api/projects",
            new { workspaceId = DefaultWorkspace.Id, displayName = "Later Checkout" });
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var route = $"/api/projects/{id}/server-checkout";
        using var unavailable = await Send(HttpMethod.Get, route);
        Assert.Equal(HttpStatusCode.OK, unavailable.StatusCode);
        Assert.Equal("unavailable", (await unavailable.Content.ReadFromJsonAsync<ProjectServerCheckoutStatus>())!.State);
        using var saved = await Send(HttpMethod.Put, $"/api/projects/{id}",
            new { repositoryUrl = "https://example.test/later.git" });
        saved.EnsureSuccessStatusCode();
        // The save starts the checkout by itself (AGT-5513); this host does not exist, so it ends failed.
        async Task<ProjectServerCheckoutStatus> Settled()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (true)
            {
                using var read = await Send(HttpMethod.Get, route);
                Assert.Equal(HttpStatusCode.OK, read.StatusCode);
                var current = (await read.Content.ReadFromJsonAsync<ProjectServerCheckoutStatus>())!;
                if (current.State != "running") return current;
                await Task.Delay(50, deadline.Token);
            }
        }
        Assert.Equal("failed", (await Settled()).State);
        using var forbidden = await Send(HttpMethod.Post, route, new { }, asOwner: false);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var badBranch = await Send(HttpMethod.Put, "/api/projects/Later%20Checkout/integration-branch",
            new { branch = "https://example.test/later.git" });
        Assert.Equal(HttpStatusCode.BadRequest, badBranch.StatusCode);
        Assert.Contains("valid Git branch name", await badBranch.Content.ReadAsStringAsync());

        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var project = registry.FindById(id)!;
        Assert.Null(project.RepositoryPath);
        var target = ProjectServerCheckoutService.ManagedPath(project);
        Directory.CreateDirectory(target);
        var marker = Path.Combine(target, "keep.txt");
        File.WriteAllText(marker, "keep");
        using var started = await Send(HttpMethod.Post, route, new { });
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var status = await Settled();
        Assert.Equal("failed", status.State);
        // A taken folder is not an error any more: only the unreachable host is.
        Assert.Contains("could not clone", status.Error);
        Assert.Equal("keep", File.ReadAllText(marker));
        Assert.Null(registry.FindById(id)!.RepositoryPath);
    }

    [Fact]
    public async Task Bootstrap_and_invitation_routes_record_the_browser_and_resolved_address()
    {
        var factory = Ready("203.0.113.15");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("StudioTestBrowser/1.0");
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();

        using var bootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap",
            new BootstrapRequest("first.owner", "correct horse battery staple!", "First Owner", "website-setup-code"));
        bootstrap.EnsureSuccessStatusCode();
        var ownerSession = store.AuthenticateSession(SessionToken(bootstrap))!.Session;
        Assert.Equal(("StudioTestBrowser/1.0", "203.0.113.15"), (ownerSession.Device, ownerSession.Address));

        var owner = store.ListUsers().Single();
        var invite = store.InviteUser(new InviteUserRequest("invited.user", "Invited User", StudioRoles.Viewer, ["*"]), owner.Id);
        using var accepted = await client.PostAsJsonAsync("/api/auth/invite/accept",
            new AcceptInvitationRequest(invite.Token, "new invited password phrase!"));
        accepted.EnsureSuccessStatusCode();
        var invitedSession = store.AuthenticateSession(SessionToken(accepted))!.Session;
        Assert.Equal(("StudioTestBrowser/1.0", "203.0.113.15"), (invitedSession.Device, invitedSession.Address));
    }

    [Theory]
    [InlineData(HostRoles.Coding, RunnerScopes.RepositoryWrite)]
    [InlineData(HostRoles.Review, RunnerScopes.RepositoryRead)]
    [InlineData(HostRoles.Deploy, RunnerScopes.Deploy)]
    public async Task Host_request_is_approved_once_by_a_stepped_up_owner(string purpose, string purposeScope)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 2, 12, 0, 0, TimeSpan.Zero));
        var factory = Ready("203.0.113.15", clock: clock);
        using var host = EnrollmentHttp(factory);
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = store.Bootstrap(new("enroll.owner", "a long password for enrollment", "Owner"));
        var principal = store.AuthenticateSession(owner.SessionToken)!;
        var totp = store.BeginTotpEnrollment(principal);
        store.ConfirmTotpEnrollment(principal, SecondFactorCodes.CurrentTotp(totp, clock.GetUtcNow().UtcDateTime));
        using var browser = EnrollmentHttp(factory);
        AuthorizeBrowser(browser, owner.SessionToken, owner.CsrfToken);
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace();
        var ids = new[] { "one", "two", "three" }.Select(name =>
            registry.EnsureProjectForStorage(Path.Combine(_workspace, name), name, DefaultWorkspace.Id).Id).ToArray();

        var (opened, proof) = await StartEnrollment(host, purpose, [ids[0], ids[1]]);
        Assert.Matches("^[0-9A-F]{4}-[0-9A-F]{4}$", opened.ComparisonCode);
        Assert.Equal(clock.GetUtcNow().UtcDateTime.AddMinutes(15), opened.ExpiresAt);
        Assert.Equal(Pending, await EnrollmentStatus(host, opened.Id));
        Assert.Empty(store.ListRunners());
        var details = Assert.Single((await browser.GetFromJsonAsync<RunnerEnrollmentRequestView[]>("/api/auth/runner-enrollment-requests"))!);
        Assert.Equal(("spare-host", purpose, 8, 16L << 30, "Linux", opened.ComparisonCode),
            (details.Name, details.Purpose, details.Cores, details.MemoryBytes, details.OperatingSystem, details.ComparisonCode));
        Assert.Equal(new[] { ids[0], ids[1] }, details.Projects);
        var attention = await browser.GetFromJsonAsync<OperatorAttentionResponse>("/api/operator/attention");
        Assert.Contains(attention!.Items, item => item.EnrollmentRequest?.Id == opened.Id && item.IsDecision && !item.CanDismiss);

        var approval = $"/api/auth/runner-enrollment-requests/{opened.Id}/approve";
        using var unverified = await browser.PostAsJsonAsync(approval, new { projects = new[] { ids[0] } });
        await AssertEnrollmentError(unverified, HttpStatusCode.Forbidden, "step-up-required");
        using var premature = await host.PostAsJsonAsync(RedeemPath, new RedeemRunnerEnrollmentRequest(opened.Id, proof));
        await AssertEnrollmentError(premature, HttpStatusCode.Conflict, "enrollment-request-pending");

        var invite = store.InviteUser(new InviteUserRequest("enroll.operator", "Operator", StudioRoles.Operator, ["*"]), owner.User.Id);
        using var operatorBrowser = EnrollmentHttp(factory);
        operatorBrowser.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        using var accepted = await operatorBrowser.PostAsJsonAsync("/api/auth/invite/accept",
            new AcceptInvitationRequest(invite.Token, "another long pass phrase!"));
        accepted.EnsureSuccessStatusCode();
        var operatorStatus = (await accepted.Content.ReadFromJsonAsync<AuthStatusResponse>())!;
        AuthorizeBrowser(operatorBrowser, SessionToken(accepted), operatorStatus.CsrfToken!);
        using var refusedOperator = await operatorBrowser.PostAsJsonAsync(approval, new { projects = new[] { ids[0] } });
        Assert.Equal(HttpStatusCode.Forbidden, refusedOperator.StatusCode);
        using var withoutOwner = await operatorBrowser.GetAsync("/api/operator/attention");
        if (withoutOwner.IsSuccessStatusCode)
            Assert.DoesNotContain((await withoutOwner.Content.ReadFromJsonAsync<OperatorAttentionResponse>())!.Items,
                item => item.EnrollmentRequest is not null);

        using var token = EnrollmentHttp(factory);
        token.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            store.CreateApiToken(new("enrollment-operator", StudioRoles.Operator, ["*"]), owner.User.Id).Secret);
        using var refusedToken = await token.PostAsJsonAsync(approval, new { projects = new[] { ids[0] } });
        await AssertEnrollmentError(refusedToken, HttpStatusCode.Forbidden, "token-route-denied");

        clock.Advance(TimeSpan.FromSeconds(30));
        using var stepUp = await browser.PostAsJsonAsync("/api/auth/step-up",
            new StepUpRequest(SecondFactorCodes.CurrentTotp(totp, clock.GetUtcNow().UtcDateTime), Purpose: new(
                StepUpActions.HostEnrollmentApprove, "POST", approval, null, JsonSerializer.Serialize(new { projects = new[] { ids[0] } }))));
        stepUp.EnsureSuccessStatusCode();
        using var widening = await browser.PostAsJsonAsync(approval, new { projects = new[] { ids[2] } });
        await AssertEnrollmentError(widening, HttpStatusCode.BadRequest, "enrollment-project-widening");
        using var approved = await browser.PostAsJsonAsync(approval, new { projects = new[] { ids[0] } });
        Assert.Equal(HttpStatusCode.NoContent, approved.StatusCode);
        Assert.Equal(Approved, await EnrollmentStatus(host, opened.Id));
        Assert.Empty(store.ListRunners());
        Assert.Empty((await browser.GetFromJsonAsync<RunnerEnrollmentRequestView[]>("/api/auth/runner-enrollment-requests"))!);
        Assert.DoesNotContain((await browser.GetFromJsonAsync<OperatorAttentionResponse>("/api/operator/attention"))!.Items,
            item => item.EnrollmentRequest?.Id == opened.Id);

        using var wrongProof = await host.PostAsJsonAsync(RedeemPath, new RedeemRunnerEnrollmentRequest(opened.Id, opened.ComparisonCode));
        await AssertEnrollmentError(wrongProof, HttpStatusCode.Unauthorized, "invalid-enrollment-proof");
        var redeem = new RedeemRunnerEnrollmentRequest(opened.Id, proof);
        var responses = await Task.WhenAll(host.PostAsJsonAsync(RedeemPath, redeem), host.PostAsJsonAsync(RedeemPath, redeem));
        using var success = Assert.Single(responses, item => item.IsSuccessStatusCode);
        using var secondUse = Assert.Single(responses, item => !item.IsSuccessStatusCode);
        await AssertEnrollmentError(secondUse, HttpStatusCode.Conflict, "enrollment-request-used");
        Assert.True(success.Headers.CacheControl?.NoStore);
        var credential = (await success.Content.ReadFromJsonAsync<OneTimeSecretResponse>())!;
        Assert.Equal(purpose == HostRoles.Deploy ? [purposeScope] : RunnerScopes.Minimum.Append(purposeScope), credential.Scopes);
        var enrolled = Assert.Single(store.ListRunners());
        Assert.Equal(new[] { ids[0] }, enrolled.Projects);
        Assert.Equal(enrolled.Id, store.AuthenticateRunner(credential.Secret)!.RunnerId);
        Assert.Equal(Used, await EnrollmentStatus(host, opened.Id));

        var persisted = await File.ReadAllTextAsync(Path.Combine(store.SecurityFolder, "access-state.json"));
        Assert.DoesNotContain(proof, persisted);
        Assert.DoesNotContain(credential.Secret, persisted);
    }

    [Fact]
    public async Task Rejected_and_expired_requests_explain_why_they_cannot_enroll()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 2, 12, 0, 0, TimeSpan.Zero));
        var factory = Ready("203.0.113.15", clock: clock);
        using var host = EnrollmentHttp(factory);
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = store.Bootstrap(new("enroll.owner", "a long password for enrollment", "Owner"));
        var principal = store.AuthenticateSession(owner.SessionToken)!;
        var totp = store.BeginTotpEnrollment(principal);
        store.ConfirmTotpEnrollment(principal, SecondFactorCodes.CurrentTotp(totp, clock.GetUtcNow().UtcDateTime));
        using var browser = EnrollmentHttp(factory);
        AuthorizeBrowser(browser, owner.SessionToken, owner.CsrfToken);

        var (rejected, rejectedProof) = await StartEnrollment(host, HostRoles.Coding, []);
        using var reject = await browser.PostAsJsonAsync($"/api/auth/runner-enrollment-requests/{rejected.Id}/reject", new { });
        Assert.Equal(HttpStatusCode.NoContent, reject.StatusCode);
        Assert.Equal(Rejected, await EnrollmentStatus(host, rejected.Id));
        using var rejectedRedeem = await host.PostAsJsonAsync(RedeemPath, new RedeemRunnerEnrollmentRequest(rejected.Id, rejectedProof));
        await AssertEnrollmentError(rejectedRedeem, HttpStatusCode.Conflict, "enrollment-request-rejected");

        var (expired, expiredProof) = await StartEnrollment(host, HostRoles.Review, []);
        clock.Advance(Lifetime);
        Assert.Equal(Expired, await EnrollmentStatus(host, expired.Id));
        using var expiredRedeem = await host.PostAsJsonAsync(RedeemPath, new RedeemRunnerEnrollmentRequest(expired.Id, expiredProof));
        await AssertEnrollmentError(expiredRedeem, HttpStatusCode.Conflict, "enrollment-request-expired");
        using var lateDecision = await browser.PostAsJsonAsync($"/api/auth/runner-enrollment-requests/{expired.Id}/approve", new { projects = Array.Empty<string>() });
        await AssertEnrollmentError(lateDecision, HttpStatusCode.Conflict, "enrollment-request-expired");
        Assert.Empty((await browser.GetFromJsonAsync<RunnerEnrollmentRequestView[]>("/api/auth/runner-enrollment-requests"))!);
        Assert.Empty(store.ListRunners());
    }

    private static HttpClient EnrollmentHttp(WebApplicationFactory<Program> factory)
        => factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });

    private static void AuthorizeBrowser(HttpClient client, string token, string csrf)
    {
        if (!client.DefaultRequestHeaders.Contains("Sec-Fetch-Site"))
            client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={token}");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
    }

    private static async Task<(StartedRunnerEnrollmentRequest Request, string Proof)> StartEnrollment(HttpClient host,
        string purpose, string[] projects)
    {
        var proof = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var verifier = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(proof)));
        using var response = await host.PostAsJsonAsync(StartPath, new StartRunnerEnrollmentRequest(
            "spare-host", purpose, 8, 16L << 30, "Linux", projects, verifier));
        response.EnsureSuccessStatusCode();
        return ((await response.Content.ReadFromJsonAsync<StartedRunnerEnrollmentRequest>())!, proof);
    }

    private static async Task<string> EnrollmentStatus(HttpClient host, string id)
    {
        using var response = await host.PostAsJsonAsync(StatusPath, new ReadRunnerEnrollmentRequest(id));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<RunnerEnrollmentRequestStatus>())!.Status;
    }

    private static async Task AssertEnrollmentError(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    private static string SessionToken(HttpResponseMessage response)
        => response.Headers.GetValues("Set-Cookie")
            .Select(value => value.Split(';')[0].Split('=', 2))
            .Single(parts => parts[0] == AccessSecurityStore.SessionCookieName)[1];

    [Fact]
    public async Task Signed_in_viewer_can_read_names_without_access_administration_fields()
    {
        var factory = Ready("203.0.113.15");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = store.Bootstrap(new BootstrapRequest("owner", "correct horse battery staple!", "Owner Name"));
        var invitation = store.InviteUser(new InviteUserRequest("viewer", "Viewer Name", StudioRoles.Viewer, ["*"]), owner.User.Id);
        var viewer = store.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, "another correct horse phrase!"));

        using var anonymous = await client.GetAsync("/api/auth/directory");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/directory");
        request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={viewer.SessionToken}");
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var directory = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, directory.GetArrayLength());
        Assert.Contains(directory.EnumerateArray(), user =>
            user.GetProperty("id").GetString() == owner.User.Id
            && user.GetProperty("displayName").GetString() == "Owner Name");
        Assert.All(directory.EnumerateArray(), user => Assert.Equal(2, user.EnumerateObject().Count()));
    }

    [Fact]
    public async Task Authenticator_code_cannot_sign_in_twice_in_one_step()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 2, 12, 0, 0, TimeSpan.Zero));
        var factory = Ready("203.0.113.15", clock: clock);
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var password = "long pass phrase " + Guid.NewGuid().ToString("N");
        var bootstrap = store.Bootstrap(new BootstrapRequest("owner", password, "Owner"));
        var owner = store.AuthenticateSession(bootstrap.SessionToken)!;
        var secret = store.BeginTotpEnrollment(owner);
        store.ConfirmTotpEnrollment(owner, SecondFactorCodes.CurrentTotp(secret, clock.GetUtcNow().UtcDateTime));
        clock.Advance(TimeSpan.FromSeconds(30));
        var code = SecondFactorCodes.CurrentTotp(secret, clock.GetUtcNow().UtcDateTime);

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        using var first = await client.PostAsJsonAsync("/api/auth/login",
            new { username = "owner", password, secondFactorCode = code });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var replay = await client.PostAsJsonAsync("/api/auth/login",
            new { username = "owner", password, secondFactorCode = code });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal("invalid-second-factor", (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Networked_host_execution_and_url_targets_require_owner()
    {
        var projectPath = Directory.CreateDirectory(Path.Combine(_workspace, "projects", "networked-smoke")).FullName;
        var factory = Ready();
        Assert.IsType<RemoteRequiredBuildCommandRunner>(
            factory.Services.GetRequiredService<IBuildCommandRunner>());
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = store.Bootstrap(new BootstrapRequest("first.owner", "correct horse battery staple!", null));
        var created = store.CreateUser(new CreateUserRequest(
            "ops.user", "Ops", StudioRoles.Operator, ["*"], "temporary pass phrase!"));
        var operatorSession = store.Login(created.User.Username, created.TemporaryPassword, "ops|127.0.0.1");
        store.ChangePassword(new HumanPrincipal(operatorSession.User,
                store.AuthenticateSession(operatorSession.SessionToken)!.Session),
            new ChangePasswordRequest(created.TemporaryPassword, "new permanent pass phrase!"));
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var project = registry.EnsureProjectForStorage(projectPath, "networked-smoke", "ws-1");
        var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
        settings.SetBuildProfile("networked-smoke", new BuildProfile { InstallCmd = "echo should-not-run" });

        async Task<HttpStatusCode> SendAsync(string path, HttpMethod method, string session, string csrf)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
            request.Headers.Add("X-CSRF-Token", csrf);
            request.Content = JsonContent.Create(new { label = "Probe", url = "http://127.0.0.1:2019/", installCmd = "echo test" });
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        foreach (var (path, method) in new[]
                 {
                     ("/api/projects/networked-smoke/checkout/sync", HttpMethod.Post),
                     ("/api/projects/networked-smoke/build-profile", HttpMethod.Put),
                     ("/api/projects/networked-smoke/build-profile", HttpMethod.Delete),
                     ("/api/projects/networked-smoke/build-profile/validate", HttpMethod.Post),
                     ("/api/projects/networked-smoke/security/files/notes.md", HttpMethod.Put),
                     ("/api/projects/networked-smoke/security/meta", HttpMethod.Put),
                     ($"/api/projects/{project.Id}/urls", HttpMethod.Post),
                     ($"/api/projects/{project.Id}/urls/url-1", HttpMethod.Put),
                     ($"/api/projects/{project.Id}/urls/test", HttpMethod.Post),
                     ("/api/v1/management/remote-hosts/provider-auth", HttpMethod.Post),
                     ("/api/v1/management/remote-hosts/runner-01/codex-sign-in", HttpMethod.Post),
                 })
            Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(path, method,
                operatorSession.SessionToken, operatorSession.CsrfToken));

        Assert.Equal(HttpStatusCode.Conflict, await SendAsync(
            "/api/projects/networked-smoke/build-profile/validate", HttpMethod.Post,
            owner.SessionToken, owner.CsrfToken));
        Assert.Equal(BuildProfileStatuses.Declared, settings.Get("networked-smoke").BuildProfile!.Status);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task CheckoutSyncAndRunnerHostSignInRequireOwnerInNetworkedProfile()
    {
        var projectPath = Directory.CreateDirectory(Path.Combine(_workspace, "projects", "networked-smoke")).FullName;
        var factory = Ready();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = store.Bootstrap(new BootstrapRequest("first.owner", "correct horse battery staple!", null));
        var created = store.CreateUser(new CreateUserRequest(
            "ops.user", "Ops", StudioRoles.Operator, ["*"], "temporary pass phrase!"));
        var operatorSession = store.Login(created.User.Username, created.TemporaryPassword, "ops|127.0.0.1");
        store.ChangePassword(new HumanPrincipal(operatorSession.User,
                store.AuthenticateSession(operatorSession.SessionToken)!.Session),
            new ChangePasswordRequest(created.TemporaryPassword, "new permanent pass phrase!"));

        async Task<HttpStatusCode> SendAsync(string path, HttpMethod method, string session, string csrf)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
            if (method != HttpMethod.Get)
            {
                request.Headers.Add("X-CSRF-Token", csrf);
                request.Content = JsonContent.Create(new { });
            }
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await SendAsync("/api/v1/management/status", HttpMethod.Get,
            operatorSession.SessionToken, operatorSession.CsrfToken));
        foreach (var path in new[]
                 {
                     "/api/projects/networked-smoke/checkout/sync",
                     "/api/v1/management/remote-hosts/provider-auth",
                     "/api/v1/management/remote-hosts/runner-01/codex-sign-in",
                     "/api/v1/management/remote-hosts/runner-01/codex-sign-in/handle-01/cancel",
                     "/api/v1/management/remote-hosts/runner-01/claude-sign-in",
                     "/api/v1/management/remote-hosts/runner-01/claude-sign-in/handle-01/cancel",
                 })
            Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(path, HttpMethod.Post,
                operatorSession.SessionToken, operatorSession.CsrfToken));

        Assert.Equal(HttpStatusCode.OK, await SendAsync("/api/projects/networked-smoke/checkout/sync",
            HttpMethod.Post, owner.SessionToken, owner.CsrfToken));
        Assert.Equal(HttpStatusCode.Gone, await SendAsync(
            "/api/v1/management/remote-hosts/runner-01/codex-sign-in",
            HttpMethod.Post, owner.SessionToken, owner.CsrfToken));

        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var project = registry.EnsureProjectForStorage(projectPath, "networked-smoke", "ws-1");
        var command = OperatingSystem.IsWindows()
            ? "echo env-home=%USERPROFILE% env-git=%GIT_CONFIG_COUNT%"
            : "printf 'env-home=%s env-git=%s\\n' \"${HOME-unset}\" \"${GIT_CONFIG_COUNT-unset}\"";
        var url = Assert.Single(registry.AddUrl(project.Id, "Preview", "http://127.0.0.1:42099/",
            new ProjectUrlStartRule { Command = command, Cwd = projectPath }, owner.User).Urls);
        Assert.Equal(HttpStatusCode.OK, await SendAsync($"/api/projects/{project.Id}/urls/{url.Id}/start",
            HttpMethod.Post, owner.SessionToken, owner.CsrfToken));
        var processes = factory.Services.GetRequiredService<ProjectUrlProcessService>();
        var expected = OperatingSystem.IsWindows()
            ? "env-home=%USERPROFILE% env-git=%GIT_CONFIG_COUNT%"
            : "env-home=unset env-git=unset";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!timeout.IsCancellationRequested)
        {
            if (processes.Get(project.Id, url.Id)?.Output.Any(line => line.Contains(expected, StringComparison.Ordinal)) == true)
                break;
            await Task.Delay(25);
        }
        Assert.Contains(processes.Get(project.Id, url.Id)!.Output,
            line => line.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Invalid_login_address_health_expires_and_renews_on_injected_clock()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 25, 8, 0, 0, TimeSpan.Zero));
        var health = new NetworkedLoginAddressHealth(clock);
        Assert.True(health.Healthy);
        health.ReportInvalid();
        Assert.False(health.Healthy);
        clock.Advance(TimeSpan.FromMinutes(4));
        health.ReportInvalid();
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(health.Healthy);
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.True(health.Healthy);
    }

    [Fact]
    public async Task Enrolled_runner_acquires_and_completes_a_fake_task_on_the_networked_stack()
    {
        const string project = "networked-smoke";
        const string taskKey = "AGT-NETWORKED-SMOKE";
        var projectPath = Path.Combine(_workspace, "projects", project);
        var taskPath = Path.Combine(projectPath, "3-progress", taskKey);
        Directory.CreateDirectory(taskPath);
        Directory.CreateDirectory(Path.Combine(projectPath, "2-ready"));
        File.WriteAllText(Path.Combine(taskPath, "task.json"), JsonSerializer.Serialize(new
        {
            id = taskKey, key = taskKey, title = "Networked runner smoke", state = "3-progress",
            order = 1, agent = "codex", kind = "task",
        }));
        File.WriteAllText(Path.Combine(taskPath, "prompt.md"), "Complete the fixture task.");
        File.WriteAllText(Path.Combine(taskPath, "status.md"), "Result: pending.");

        var factory = Ready();
        using var http = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        using var probe = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = store.Bootstrap(new BootstrapRequest("first.owner", "correct horse battery staple!", null));
        var enrolled = store.EnrollRunner(store.CreateEnrollment(
            new RunnerEnrollmentRequest("existing-board-name", null, null, null, [project])).Code);
        var logsOnly = store.EnrollRunner(store.CreateEnrollment(
            new RunnerEnrollmentRequest("logs-only", [RunnerScopes.Logs], null, null)).Code);
        factory.Services.GetRequiredService<ClientIdentityStore>()
            .EnsureEnrolledRunner(enrolled.Runner.Id, enrolled.Runner.Name);
        factory.Services.GetRequiredService<ProjectSettingsService>()
            .SetExecutionSettings(project, "auto", enrolled.Runner.Id, true);
        using var runner = new RClient(http, enrolled.Runner.Id, authToken: enrolled.Secret);

        foreach (var path in new[]
                 {
                     "/api/v1/projects",
                     $"/api/v1/projects/{project}/tasks/{taskKey}",
                 })
        {
            // A card read needs a live lease; the project listing remains available.
            Assert.Equal(path == "/api/v1/projects" ? HttpStatusCode.OK : HttpStatusCode.Forbidden,
                await ReadStatusAsync(path, bearer: enrolled.Secret));
            Assert.Equal(HttpStatusCode.OK, await ReadStatusAsync(path, session: owner.SessionToken));
            Assert.Equal(HttpStatusCode.Forbidden, await ReadStatusAsync(path, bearer: logsOnly.Secret));
            Assert.Equal(HttpStatusCode.Unauthorized, await ReadStatusAsync(path));
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await ReadStatusAsync("/api/projects", bearer: enrolled.Secret));
        Assert.Equal(HttpStatusCode.Unauthorized, await ReadStatusAsync($"/api/tasks/{taskKey}", bearer: enrolled.Secret));

        async Task<HttpStatusCode> ReadStatusAsync(string path, string? bearer = null, string? session = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (bearer is not null)
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
            if (session is not null)
                request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
            using var response = await probe.SendAsync(request);
            return response.StatusCode;
        }

        var lease = await runner.AcquireLeaseAsync(
            new RAcquire(taskKey, enrolled.Runner.Id, enrolled.Runner.Name, "smoke-host", 42, "codex"), CancellationToken.None);
        Assert.True(lease.Granted);
        Assert.Equal(HttpStatusCode.OK, await ReadStatusAsync(
            $"/api/v1/projects/{project}/tasks/{taskKey}", bearer: enrolled.Secret));
        var completion = await runner.CompleteRunAsync(new RComplete(
            taskKey, lease.Lease!.LeaseId, lease.Lease.FencingToken,
            enrolled.Runner.Id, "Blocked", Reason: "networked fixture completed",
            GateItems: ["fixture: controlled networked completion"],
            AttemptId: lease.Lease.AttemptId, AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "networked-smoke-completion"), CancellationToken.None);
        Assert.NotNull(completion);
    }

    [Fact]
    public async Task Real_endpoints_bootstrap_session_csrf_and_runner_enrollment_fail_closed()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 2, 12, 0, 0, TimeSpan.Zero));
        var factory = Ready(clock: clock);
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/tasks")).StatusCode);
        var anonymousManagement = await anonymous.GetAsync("/api/v1/management/status");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousManagement.StatusCode);
        var anonymousManagementBody = await anonymousManagement.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("authentication-required", anonymousManagementBody.GetProperty("error").GetString());
        Assert.Equal("/api/auth/login", anonymousManagementBody.GetProperty("loginUrl").GetString());
        Assert.Contains("Sign in", anonymousManagementBody.GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.PostAsJsonAsync("/api/clients/register", new { displayName = "open-runner", kind = "service" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/hubs/jobs/negotiate", null)).StatusCode);

        using var browser = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = true });
        browser.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        var bootstrap = await browser.PostAsJsonAsync("/api/auth/bootstrap", new
        {
            username = "first.owner",
            password = "correct horse battery staple!",
            displayName = "First Owner",
            bootstrapCode = "website-setup-code"
        });
        bootstrap.EnsureSuccessStatusCode();
        var auth = await bootstrap.Content.ReadFromJsonAsync<AuthStatusResponse>();
        Assert.NotNull(auth?.CsrfToken);
        Assert.Contains(bootstrap.Headers.GetValues("Set-Cookie"), value =>
            value.Contains("HttpOnly", StringComparison.OrdinalIgnoreCase)
            && value.Contains("Secure", StringComparison.OrdinalIgnoreCase)
            && value.Contains("SameSite=Strict", StringComparison.OrdinalIgnoreCase)
            && value.Contains("max-age=604800", StringComparison.OrdinalIgnoreCase));
        using (var start = new HttpRequestMessage(HttpMethod.Post, "/api/auth/totp/start")
        {
            Content = JsonContent.Create(new { })
        })
        {
            start.Headers.Add("X-CSRF-Token", auth!.CsrfToken);
            var startResponse = await browser.SendAsync(start);
            startResponse.EnsureSuccessStatusCode();
            var secret = (await startResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
                .GetProperty("secret").GetString()!;
            using var confirm = new HttpRequestMessage(HttpMethod.Post, "/api/auth/totp/confirm")
            {
                Content = JsonContent.Create(new { code = SecondFactorCodes.CurrentTotp(secret, clock.GetUtcNow().UtcDateTime) })
            };
            confirm.Headers.Add("X-CSRF-Token", auth.CsrfToken);
            (await browser.SendAsync(confirm)).EnsureSuccessStatusCode();
        }
        (await browser.GetAsync("/api/v1/management/status")).EnsureSuccessStatusCode();

        var missingCsrf = await browser.PostAsJsonAsync("/api/auth/runner-enrollments", new { name = "runner-01" });
        Assert.Equal(HttpStatusCode.Forbidden, missingCsrf.StatusCode);

        using var enrollmentRequest = new HttpRequestMessage(HttpMethod.Post, "/api/auth/runner-enrollments")
        {
            Content = JsonContent.Create(new { name = "runner-01" })
        };
        enrollmentRequest.Headers.Add("X-CSRF-Token", auth!.CsrfToken);
        var enrollmentResponse = await browser.SendAsync(enrollmentRequest);
        enrollmentResponse.EnsureSuccessStatusCode();
        var enrollment = await enrollmentResponse.Content.ReadFromJsonAsync<OneTimeEnrollmentResponse>();
        Assert.StartsWith("enr.", enrollment!.EnrollmentCode);
        Assert.Equal(RunnerScopes.Minimum, enrollment.Scopes);
        using var enrollmentJson = System.Text.Json.JsonDocument.Parse(await enrollmentResponse.Content.ReadAsStringAsync());
        Assert.Equal("none", enrollmentJson.RootElement.GetProperty("repositoryAccess").GetString());
        Assert.True(enrollmentResponse.Headers.CacheControl?.NoStore);

        var openCodes = await browser.GetFromJsonAsync<RunnerEnrollmentResponse[]>("/api/auth/runner-enrollments");
        Assert.Equal(RunnerScopes.Minimum, Assert.Single(openCodes!).Scopes);

        var enrolledResponse = await anonymous.PostAsJsonAsync("/api/auth/runner-enroll", new { code = enrollment.EnrollmentCode });
        enrolledResponse.EnsureSuccessStatusCode();
        var enrolled = await enrolledResponse.Content.ReadFromJsonAsync<OneTimeSecretResponse>();
        Assert.StartsWith("rnr.", enrolled!.Secret);

        using var selfRequest = new HttpRequestMessage(HttpMethod.Get, "/api/auth/runner");
        selfRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", enrolled.Secret);
        var selfResponse = await anonymous.SendAsync(selfRequest);
        selfResponse.EnsureSuccessStatusCode();
        var self = await selfResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal(enrolled.RunnerId, self.GetProperty("id").GetString());
        Assert.Equal(enrolled.RunnerName,
            factory.Services.GetRequiredService<ClientIdentityStore>().Find(enrolled.RunnerId)?.DisplayName);
        Assert.Equal(enrolled.RunnerName,
            new ClientIdentityStore(factory.Services.GetRequiredService<IConfiguration>(),
                NullLogger<ClientIdentityStore>.Instance).Find(enrolled.RunnerId)?.DisplayName);

        using var rotateRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/auth/runners/{enrolled.RunnerId}/credentials")
        {
            Content = JsonContent.Create(new { scopes = RunnerScopes.Minimum.Append(RunnerScopes.RepositoryWrite) })
        };
        rotateRequest.Headers.Add("X-CSRF-Token", auth.CsrfToken);
        using var rotateResponse = await browser.SendAsync(rotateRequest);
        rotateResponse.EnsureSuccessStatusCode();
        Assert.True(rotateResponse.Headers.CacheControl?.NoStore);
        var rotated = await rotateResponse.Content.ReadFromJsonAsync<OneTimeSecretResponse>();
        Assert.Contains(RunnerScopes.RepositoryWrite, rotated!.Scopes);
        Assert.NotEqual(enrolled.CredentialId, rotated.CredentialId);
        Assert.Equal(enrolled.RunnerId, rotated.RunnerId);

        var runnerList = await browser.GetStringAsync("/api/auth/runners");
        Assert.DoesNotContain(rotated.Secret, runnerList, StringComparison.Ordinal);
        Assert.Contains(rotated.CredentialId, runnerList, StringComparison.Ordinal);

        var replay = await anonymous.PostAsJsonAsync("/api/auth/runner-enroll", new { code = enrollment.EnrollmentCode });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);

        using var runner = new RClient(anonymous, enrolled.RunnerId, authToken: enrolled.Secret);
        Assert.Equal(enrolled.RunnerId, await runner.RegisterAsync(enrolled.RunnerName, "service", CancellationToken.None));
        var claim = await runner.ClaimAsync(new RClaim(
            enrolled.RunnerId, enrolled.RunnerName, "runner-host", 42, "remote-runner", AvailableSlots: 1),
            CancellationToken.None);
        Assert.NotEqual(AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus.Invalid, claim.Status);

        using var drainRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/management/commands")
        {
            Content = JsonContent.Create(new
            {
                kind = "runner-drain", dryRun = false, confirmation = "runner-drain",
                idempotencyKey = "networked-runner-drain", runnerId = enrolled.RunnerId,
            })
        };
        drainRequest.Headers.Add("X-CSRF-Token", auth.CsrfToken);
        drainRequest.Headers.Add("Idempotency-Key", "networked-runner-drain");
        var drained = await browser.SendAsync(drainRequest);
        drained.EnsureSuccessStatusCode();
        var managementStatus = await browser.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/v1/management/status");
        Assert.Equal("draining", managementStatus.GetProperty("runners")[0].GetProperty("state").GetString());
        Assert.True(File.Exists(Path.Combine(_workspace, ".audit", "management.jsonl")));

        using var logoutRequest = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        logoutRequest.Headers.Add("X-CSRF-Token", auth.CsrfToken);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.SendAsync(logoutRequest)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/tasks")).StatusCode);
    }

    [Fact]
    public async Task Untrusted_forwarded_https_is_ignored_but_named_proxy_is_trusted()
    {
        var untrusted = Ready("203.0.113.15");
        using var untrustedClient = untrusted.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://studio.test") });
        using var spoof = new HttpRequestMessage(HttpMethod.Get, "/api/auth/status");
        spoof.Headers.Add("X-Forwarded-Proto", "https");
        spoof.Headers.Add("X-Forwarded-For", "127.0.0.1");
        Assert.Equal(HttpStatusCode.UpgradeRequired, (await untrustedClient.SendAsync(spoof)).StatusCode);

        var trusted = Ready("172.30.83.3");
        using var trustedClient = trusted.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://studio.test") });
        using var forwarded = new HttpRequestMessage(HttpMethod.Get, "/api/auth/status");
        forwarded.Headers.Add("X-Forwarded-Proto", "https");
        Assert.Equal(HttpStatusCode.OK, (await trustedClient.SendAsync(forwarded)).StatusCode);
    }

    [Theory]
    [InlineData("172.30.83.3")]
    [InlineData("192.168.1.12")]
    [InlineData("100.64.2.3")]
    public async Task Login_from_private_address_is_refused_on_public_edge(string address)
    {
        var factory = Ready(address, publicCloudflareEdge: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        var response = await client.PostAsJsonAsync("/api/auth/login",
            new { username = "owner", password = "wrong" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.False(factory.Services.GetRequiredService<NetworkedLoginAddressHealth>().Healthy);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/healthz")).StatusCode);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.1.12")]
    [InlineData("100.64.2.3")]
    [InlineData("172.30.83.3")]
    public async Task Private_address_can_sign_in_without_public_cloudflare_edge(string address)
    {
        var factory = Ready(address);
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        store.Bootstrap(new BootstrapRequest("owner", "correct horse battery staple!", null));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        var response = await client.PostAsJsonAsync("/api/auth/login",
            new { username = "owner", password = "correct horse battery staple!" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(factory.Services.GetRequiredService<NetworkedLoginAddressHealth>().Healthy);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public async Task Private_address_login_is_allowed_without_public_cloudflare_edge()
    {
        var factory = Ready("192.168.1.25");
        factory.Services.GetRequiredService<AccessSecurityStore>()
            .Bootstrap(new BootstrapRequest("first.owner", "correct horse battery staple!", null));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        using var response = await client.PostAsJsonAsync("/api/auth/login",
            new { username = "first.owner", password = "correct horse battery staple!" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(factory.Services.GetRequiredService<NetworkedLoginAddressHealth>().Healthy);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public async Task Private_address_login_is_refused_with_public_cloudflare_edge()
    {
        var factory = Ready("192.168.1.25", publicCloudflareEdge: true);
        factory.Services.GetRequiredService<AccessSecurityStore>()
            .Bootstrap(new BootstrapRequest("first.owner", "correct horse battery staple!", null));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        using var response = await client.PostAsJsonAsync("/api/auth/login",
            new { username = "first.owner", password = "correct horse battery staple!" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.False(factory.Services.GetRequiredService<NetworkedLoginAddressHealth>().Healthy);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public async Task Networked_operator_cannot_create_or_start_rules_or_change_repository_identity()
    {
        var factory = Ready("203.0.113.15");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = store.Bootstrap(new BootstrapRequest("owner", "correct horse battery staple!", null));
        var created = store.CreateUser(new CreateUserRequest("operator", "Operator", StudioRoles.Operator,
            ["*"], "temporary pass phrase!"));
        var operatorLogin = store.Login("operator", created.TemporaryPassword, "203.0.113.15");
        store.ChangePassword(store.AuthenticateSession(operatorLogin.SessionToken)!,
            new ChangePasswordRequest(created.TemporaryPassword, "permanent pass phrase!"));
        var projects = factory.Services.GetRequiredService<ProjectRegistry>();
        var workspaces = factory.Services.GetRequiredService<WorkspaceRegistry>();
        workspaces.EnsureDefaultWorkspace();
        var project = projects.EnsureProjectForStorage(Path.Combine(_workspace, "project"),
            "Existing", DefaultWorkspace.Id);
        const string repo = "https://example.test/repo.git";
        projects.Update(project.Id, new UpdateProjectRequest { RepositoryUrl = repo },
            workspaces, owner.User);
        var url = projects.AddUrl(project.Id, "Preview", "http://localhost:4200",
            new ProjectUrlStartRule { Command = "echo ready", Port = 4200 }, owner.User).Urls.Last();

        async Task<HttpStatusCode> Send(HttpMethod method, string path, object body)
        {
            using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
            request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={operatorLogin.SessionToken}");
            request.Headers.Add("X-CSRF-Token", operatorLogin.CsrfToken);
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Post, "/api/projects",
            new { workspaceId = DefaultWorkspace.Id, displayName = "Injected", repositoryUrl = repo }));
        Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Put, $"/api/projects/{project.Id}",
            new { repositoryUrl = repo }));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Put, $"/api/projects/{project.Id}",
            new { repositoryUrl = "https://example.test/changed.git" }));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Put, $"/api/projects/{project.Id}",
            new { repositoryPath = "/data/projects/unrelated" }));
        var labelled = projects.EnsureProjectForStorage(Path.Combine(_workspace, "labelled-project"),
            "Labelled Project", DefaultWorkspace.Id);
        projects.AddUrl(labelled.Id, "Repository", repo, null, owner.User);
        Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Put, $"/api/projects/{labelled.Id}",
            new { displayName = "Labelled Project Updated", repositoryUrl = repo }));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Post, $"/api/projects/{project.Id}/urls",
            new { label = "Other", url = "http://localhost:4201", startRule = new { command = "echo attack", port = 4201 } }));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Post,
            $"/api/projects/{project.Id}/urls/{url.Id}/start", new { }));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Post,
            $"/api/projects/{project.Id}/urls/test",
            new { label = "Probe", url = "http://localhost:4202", startRule = new { command = "echo attack", port = 4202 } }));
    }

    [Fact]
    public async Task First_remote_owner_requires_the_installer_code()
    {
        var factory = Ready("203.0.113.15");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test") });
        client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        var status = await client.GetFromJsonAsync<AuthStatusResponse>("/api/auth/status");
        Assert.True(status!.BootstrapCodeRequired);
        var owner = new { username = "first.owner", password = "correct horse battery staple!", displayName = "First Owner" };
        await AssertCodeError(await client.PostAsJsonAsync("/api/auth/bootstrap", owner));
        await AssertCodeError(await client.PostAsJsonAsync("/api/auth/bootstrap", new
        {
            owner.username, owner.password, owner.displayName, bootstrapCode = "wrong"
        }));
        Assert.True(factory.Services.GetRequiredService<AccessSecurityStore>().BootstrapRequired);
        (await client.PostAsJsonAsync("/api/auth/bootstrap", new
        {
            owner.username, owner.password, owner.displayName, bootstrapCode = "website-setup-code"
        })).EnsureSuccessStatusCode();

        static async Task AssertCodeError(HttpResponseMessage response)
        {
            using (response)
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                var body = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("bootstrap-validation", body.GetProperty("error").GetString());
                Assert.Equal("A valid installer owner code is required.",
                    body.GetProperty("errors").GetProperty("bootstrapCode")[0].GetString());
            }
        }
    }

    [Fact]
    public async Task Loopback_bootstrap_and_named_host_health_remain_available()
    {
        var factory = Ready("127.0.0.1");
        using var namedHost = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://studio.test") });
        Assert.Equal(HttpStatusCode.OK, (await namedHost.GetAsync("/healthz")).StatusCode);
        using var wrongHost = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://127.0.0.1") });
        Assert.Equal(HttpStatusCode.BadRequest, (await wrongHost.GetAsync("/healthz")).StatusCode);
        using var loopback = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test") });
        loopback.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        (await loopback.PostAsJsonAsync("/api/auth/bootstrap", new
        {
            username = "loopback.owner", password = "correct horse battery staple!", displayName = "Loopback Owner"
        })).EnsureSuccessStatusCode();
    }

    /// <summary>Sets the client address a test chose; with none chosen the test server's own stays.</summary>
    private sealed class RemoteIpStartupFilter(Func<IPAddress?> address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
            => app =>
            {
                app.Use((context, proceed) =>
                {
                    if (address() is { } chosen)
                        context.Connection.RemoteIpAddress = chosen;
                    return proceed();
                });
                next(app);
            };
    }

    /// <summary>The access store's clock: the host's clock unless a test chose its own.</summary>
    private sealed class SwitchableClock : TimeProvider
    {
        public TimeProvider Current { get; set; } = null!;

        public override DateTimeOffset GetUtcNow() => Current.GetUtcNow();

        public override TimeZoneInfo LocalTimeZone => Current.LocalTimeZone;

        public override long TimestampFrequency => Current.TimestampFrequency;

        public override long GetTimestamp() => Current.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => Current.CreateTimer(callback, state, dueTime, period);
    }
}
