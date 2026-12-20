using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Contracts.GitHubApp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

/// <summary>
/// I05 acceptance (docs/deployment-story/index.html, D5 option A): first login,
/// owner bootstrap closure, role denial, stolen/expired enrolment denial,
/// rotation, interrupted setup, loss-of-host recovery, installation identity
/// isolation, and canonical project registration with host probes.
/// </summary>
public abstract class IdentityBootstrapTestBase
{
    private protected const string StudioToken = "studio-edge-token-0000000000000000000000000001";

    private protected const string EngineToken = "engine-token-000000000000000000000000000000001";

    private protected const string OwnerCode = "owner-code-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private protected const string OtherOwnerCode = "owner-code-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private protected const string OwnerPassword = "owner password long enough";

    private protected static readonly DateTimeOffset DefaultNow = new(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);

    /// <summary>An authenticated read every principal may make; a runner reads no Studio data (SM-9).</summary>
    private protected const string RunnerProbePath = "/api/v1/artifact-limits";

    // ---- Pure policy matrices -------------------------------------------------

    private protected sealed class HandoffTransport : ICodingRoleHandoff
    {
        internal string? Token { get; private set; }

        public Task<bool> StageAsync(string target, string runnerId, string fingerprint, string joinToken, CancellationToken ct)
        {
            Assert.Equal("physical-a-coding", runnerId);
            Assert.Equal(new string('a', 64), fingerprint);
            if (target != "runner@physical-a") return Task.FromResult(false);
            Token = joinToken;
            return Task.FromResult(true);
        }
    }

    private protected static EnrolHostRequest CodingHostRequest(long generation)
        => new("linux", [new(HostRoles.Coding, "coder-b"), new(HostRoles.Review, "review-b")],
            new HostEnvelopeDto(2, 1, 1), generation);

    private protected static RegisterProjectRepositoryRequest Registration(
        string projectId, string url, string workspaceId = "wsp-missing", string integrationRef = "develop",
        string prefix = "ALPHA")
        => new(projectId, workspaceId, projectId, prefix, url, integrationRef, "main");

    private protected sealed class ManifestConversionHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.github.com/app-manifests/local-code/conversions", request.RequestUri!.AbsoluteUri);
            using var key = RSA.Create(2048);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = JsonContent.Create(new
                {
                    id = 1, slug = "local-app", name = "Local App", client_id = "local-client",
                    owner = new { login = "owner" }, html_url = "https://github.com/apps/local-app",
                    pem = key.ExportRSAPrivateKeyPem(), client_secret = Guid.NewGuid().ToString("N"),
                }),
            });
        }
    }

    private protected static async Task<StudioOwnerBootstrapSessionDto> BootstrapOwnerAsync(HttpClient edge, IdentityFactory factory)
    {
        var response = await edge.PostAsJsonAsync("/api/v1/studio/auth/bootstrap",
            new StudioBootstrapRequest("owner", OwnerPassword, BootstrapCode: OwnerCode));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var owner = (await response.Content.ReadFromJsonAsync<StudioOwnerBootstrapSessionDto>())!;
        factory.OwnerTotpSecret = (await StudioFactorTestHelper.RegisterTotpAsync(edge, factory.Clock.GetUtcNow().UtcDateTime)).Secret;
        return owner;
    }

    private protected const string ProductTasksPath = "/api/v1/projects/prj-assigned/tasks";

    private protected sealed record ProductSession(HttpClient Owner, HttpClient Product) : IDisposable
    {
        public void Dispose()
        {
            Owner.Dispose();
            Product.Dispose();
        }
    }

    /// <summary>An owner session and a Product session assigned to <c>prj-assigned</c>.</summary>
    private protected static async Task<ProductSession> SignInProductAsync(IdentityFactory factory)
    {
        using var edge = Client(factory, StudioToken);
        var owner = await BootstrapOwnerAsync(edge, factory);
        var ownerClient = Client(factory, StudioToken, owner.SessionToken);
        var workspace = (await (await ownerClient.PostAsJsonAsync("/api/v1/workspaces",
            new CreateWorkspaceRequest("Main"))).Content.ReadFromJsonAsync<WorkspaceDto>())!;
        Assert.Equal(HttpStatusCode.Created, (await ownerClient.PostAsJsonAsync("/api/v1/projects",
            new CreateProjectRequest(workspace.WorkspaceId, "Assigned", "ASS", "prj-assigned"))).StatusCode);
        var invited = (await (await ownerClient.PostAsJsonAsync("/api/v1/studio/auth/invitations",
            new StudioInviteUserRequest("product", StudioUserRoles.Contributor, ["prj-assigned"])))
            .Content.ReadFromJsonAsync<StudioInviteResult>())!;
        var token = new Uri("https://studio.example" + invited.SignInLink).Query.Split('=', 2)[1];
        var accepted = await edge.PostAsJsonAsync("/api/v1/studio/auth/invite/accept",
            new StudioAcceptInvitationRequest(token, "product password long enough"));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var session = (await accepted.Content.ReadFromJsonAsync<StudioAuthSessionDto>())!;
        return new ProductSession(ownerClient, Client(factory, StudioToken, session.SessionToken));
    }

    private protected static async Task<HttpResponseMessage> SendJsonAsync(HttpClient client, HttpMethod method, string path, string json)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        return await client.SendAsync(request);
    }

    private protected static async Task<TaskDto> CreateTaskAsync(HttpClient client, string json)
    {
        var response = await SendJsonAsync(client, HttpMethod.Post, ProductTasksPath, json);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TaskDto>())!;
    }

    private protected static async Task<TaskDto> ReadTaskAsync(HttpClient client, string taskId)
        => (await client.GetFromJsonAsync<TaskDto>($"{ProductTasksPath}/{taskId}"))!;

    private protected static async Task<IssuedEnrolment> EnrolAsync(
        IdentityFactory factory, HttpClient owner, string principalId, string? runnerId,
        string kind = TaskServerPrincipalKinds.Runner, int? ttl = null, string? hostId = null, string? role = null)
    {
        if (kind == TaskServerPrincipalKinds.Runner) await StepUpAsync(factory, owner);
        var response = await owner.PostAsJsonAsync("/api/v1/management/enrolments",
            new CreateEnrolmentRequest(principalId, kind, runnerId, ttl, Role: role, HostId: hostId));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<IssuedEnrolment>())!;
    }

    private protected static async Task StepUpAsync(IdentityFactory factory, HttpClient owner)
    {
        factory.Clock.Advance(TimeSpan.FromSeconds(30));
        var code = AgentStudio.Security.SecondFactorCodes.CurrentTotp(factory.OwnerTotpSecret, factory.Clock.GetUtcNow().UtcDateTime);
        using var response = await owner.PostAsJsonAsync("/api/v1/studio/auth/step-up", new StudioStepUpRequest(code));
        response.EnsureSuccessStatusCode();
    }

    private protected static async Task<string> ErrorCodeAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ApiError>())!.Code;
    }

    private protected static HttpClient Client(WebApplicationFactory<Program> factory, string? credential, string? session = null)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(TaskServerProtocol.HeaderName, TaskServerProtocol.Current.ToString());
        if (credential is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        if (session is not null)
            client.DefaultRequestHeaders.Add("X-Studio-Session-Token", session);
        return client;
    }

    private protected sealed class IdentityFactory(
        string dataDirectory, string? ownerCode, ManualTimeProvider? clock = null, bool authenticated = true, ICodingRoleHandoff? handoff = null)
        : InitializedTaskServerFactory(dataDirectory)
    {
        public ManualTimeProvider Clock { get; } = clock ?? new ManualTimeProvider(DefaultNow);
        public string OwnerTotpSecret { get; set; } = string.Empty;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                var values = new Dictionary<string, string?>
                {
                    ["TaskServer:DataDirectory"] = DataDirectory,
                    ["TaskServer:ListenUrl"] = string.Empty,
                    ["TaskServer:RetentionSchedulerEnabled"] = "false",
                };
                if (authenticated)
                {
                    values["AUTH"] = "bearer";
                    values["STUDIO_AUTH_TOKEN"] = StudioToken;
                    values["ENGINE_AUTH_TOKEN"] = EngineToken;
                }
                if (ownerCode is not null) values["OWNER_BOOTSTRAP_CODE"] = ownerCode;
                configuration.AddInMemoryCollection(values);
            });
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                if (handoff is not null) services.AddSingleton<ICodingRoleHandoff>(handoff);
            });
        }
    }
}

public sealed class IdentityBootstrapPolicyTests : IdentityBootstrapTestBase
{
    [Theory]
    [InlineData(StudioTaskLanes.Backlog, StudioTaskLanes.Ready, true, true)]
    [InlineData(StudioTaskLanes.Ready, StudioTaskLanes.Backlog, true, true)]
    [InlineData(StudioTaskLanes.Ready, StudioTaskLanes.Ready, true, true)]
    [InlineData(StudioTaskLanes.HumanReview, StudioTaskLanes.Completed, false, true)]
    [InlineData(StudioTaskLanes.HumanReview, StudioTaskLanes.HumanReview, false, false)]
    [InlineData(StudioTaskLanes.HumanReview, StudioTaskLanes.Backlog, false, false)]
    [InlineData(StudioTaskLanes.Ready, StudioTaskLanes.Progress, false, false)]
    [InlineData(StudioTaskLanes.Backlog, StudioTaskLanes.HumanReview, false, false)]
    [InlineData(StudioTaskLanes.Progress, StudioTaskLanes.Completed, false, false)]
    [InlineData(StudioTaskLanes.Backlog, null, false, false)]
    public void Product_lane_policy_keeps_edits_in_backlog_or_ready_and_accepts_only_human_review(
        string current, string? target, bool edit, bool move)
        => Assert.Equal((edit, move),
            (StudioProductSession.AllowsEdit(current, target), StudioProductSession.AllowsMove(current, target)));

    [Theory]
    [InlineData(StudioTaskLanes.Backlog, true)]
    [InlineData(StudioTaskLanes.Ready, true)]
    [InlineData(StudioTaskLanes.HumanReview, false)]
    [InlineData(StudioTaskLanes.Progress, false)]
    [InlineData(null, false)]
    public void Product_create_policy_admits_only_backlog_or_ready(string? state, bool allowed)
        => Assert.Equal(allowed, StudioProductSession.AllowsCreate(state));

    [Theory]
    [InlineData("report.html", true)]
    [InlineData("screens/final.PNG", true)]
    [InlineData("notes.md", true)]
    [InlineData("run.log", false)]
    [InlineData("tests.trx", false)]
    [InlineData("events.jsonl", false)]
    [InlineData("bundle.png/raw.log", false)]
    [InlineData("screens", false)]
    public void Product_result_policy_admits_images_reports_and_markdown(string path, bool allowed)
        => Assert.Equal(allowed, StudioProductSession.AllowsResult(path));

    [Theory]
    [InlineData(true, null, "h1", OwnerBootstrapPolicy.ArmDecision.Closed)]
    [InlineData(true, "h1", "h2", OwnerBootstrapPolicy.ArmDecision.Closed)]
    [InlineData(false, null, null, OwnerBootstrapPolicy.ArmDecision.NoCode)]
    [InlineData(false, null, "h1", OwnerBootstrapPolicy.ArmDecision.Arm)]
    [InlineData(false, "h1", "h1", OwnerBootstrapPolicy.ArmDecision.AlreadyArmed)]
    [InlineData(false, "h1", "h2", OwnerBootstrapPolicy.ArmDecision.KeepArmedIgnoreDifferentFile)]
    public void Arm_policy_never_reopens_or_rotates(
        bool ownerExists, string? armed, string? file, OwnerBootstrapPolicy.ArmDecision expected)
        => Assert.Equal(expected, OwnerBootstrapPolicy.DecideArm(ownerExists, armed, file));

    [Theory]
    [InlineData(true, true, "h", true, true, OwnerBootstrapPolicy.AdmitDecision.AlreadyBootstrapped)]
    [InlineData(false, false, null, false, false, OwnerBootstrapPolicy.AdmitDecision.Admit)]
    [InlineData(false, false, "h", false, false, OwnerBootstrapPolicy.AdmitDecision.CodeRequired)]
    [InlineData(false, true, "h", false, false, OwnerBootstrapPolicy.AdmitDecision.CodeRequired)]
    [InlineData(false, true, null, false, true, OwnerBootstrapPolicy.AdmitDecision.CodeNotArmed)]
    [InlineData(false, true, "h", false, true, OwnerBootstrapPolicy.AdmitDecision.CodeInvalid)]
    [InlineData(false, true, "h", true, true, OwnerBootstrapPolicy.AdmitDecision.Admit)]
    public void Admit_policy_requires_the_armed_code_on_authenticated_installations(
        bool ownerExists, bool requiresCode, string? armed, bool matches, bool presented,
        OwnerBootstrapPolicy.AdmitDecision expected)
        => Assert.Equal(expected, OwnerBootstrapPolicy.DecideAdmit(ownerExists, requiresCode, armed, matches, presented));

    [Theory]
    [InlineData(false, false, false, 60, true, false, EnrolmentExchangePolicy.Decision.Unknown)]
    [InlineData(true, true, false, -60, true, false, EnrolmentExchangePolicy.Decision.AlreadyConsumed)]
    [InlineData(true, false, true, 60, true, false, EnrolmentExchangePolicy.Decision.Revoked)]
    [InlineData(true, false, false, -1, true, false, EnrolmentExchangePolicy.Decision.Expired)]
    [InlineData(true, false, false, 60, false, false, EnrolmentExchangePolicy.Decision.InstallationMismatch)]
    [InlineData(true, false, false, 60, true, true, EnrolmentExchangePolicy.Decision.PrincipalExists)]
    [InlineData(true, false, false, 60, true, false, EnrolmentExchangePolicy.Decision.Issue)]
    public void Enrolment_exchange_policy_matrix(
        bool found, bool consumed, bool revoked, int expiresInSeconds, bool installationMatches,
        bool principalExists, EnrolmentExchangePolicy.Decision expected)
    {
        var now = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(expected, EnrolmentExchangePolicy.Decide(
            found, consumed, revoked, now.AddSeconds(expiresInSeconds), now, installationMatches, principalExists));
    }

    [Theory]
    [InlineData("https://GitHub.com/Org/Repo.git/", "https://github.com/Org/Repo.git")]
    [InlineData("https://git.example.com:8443/org/repo", "https://git.example.com:8443/org/repo")]
    [InlineData("ssh://git@GitHub.com/org/repo.git", "ssh://git@github.com/org/repo.git")]
    [InlineData("git@github.com:org/repo.git", "ssh://git@github.com/org/repo.git")]
    [InlineData("git://127.0.0.1:9418/scenario.git", "git://127.0.0.1:9418/scenario.git")]
    public void Canonical_repository_urls(string input, string expected)
        => Assert.Equal(expected, ProjectRepositoryPolicy.Canonicalize(input));

    [Theory]
    [InlineData("https://user:token@github.com/org/repo.git")]
    [InlineData("https://token@github.com/org/repo.git")]
    [InlineData("ssh://deploy:pw@github.com/org/repo.git")]
    [InlineData("https://github.com/org/repo.git?token=x")]
    [InlineData("https://github.com/org/repo.git#main")]
    [InlineData("git@github.com:org/repo.git?token=x")]
    [InlineData("git@github.com:org/repo.git#main")]
    [InlineData("git@token@github.com:org/repo.git")]
    [InlineData("http://github.com/org/repo.git")]
    [InlineData("git://example.org/org/repo.git")]
    [InlineData("git://user@127.0.0.1:9418/scenario.git")]
    [InlineData("file:///srv/git/repo.git")]
    [InlineData("/srv/git/repo.git")]
    [InlineData("https://github.com/")]
    [InlineData("")]
    public void Credential_bearing_or_local_repository_urls_are_rejected(string input)
        => Assert.Throws<ArgumentException>(() => ProjectRepositoryPolicy.Canonicalize(input));

    [Theory]
    [InlineData("https://github.com/org/repo.git", true, true, false, ProjectRepositoryProbeVerdicts.Admitted)]
    [InlineData("https://github.com/org/repo.git", true, false, false, ProjectRepositoryProbeVerdicts.PushFailed)]
    [InlineData("https://github.com/org/repo.git", false, true, false, ProjectRepositoryProbeVerdicts.FetchFailed)]
    [InlineData("https://github.com/org/fallback.git", true, true, false, ProjectRepositoryProbeVerdicts.OriginMismatch)]
    [InlineData("https://github.com/org/repo.git", true, true, true, ProjectRepositoryProbeVerdicts.FallbackRemoteOnly)]
    [InlineData("https://github.com/org/fallback.git", true, true, true, ProjectRepositoryProbeVerdicts.FallbackRemoteOnly)]
    public void Probe_policy_never_lets_a_fallback_admit_the_project(
        string observed, bool fetch, bool push, bool fallback, string expected)
        => Assert.Equal(expected, ProjectRepositoryPolicy.DecideProbe(
            "https://github.com/org/repo.git",
            new ProjectRepositoryProbeRequest(observed, observed, fetch, push, fallback)));

    [Fact]
    public void Probe_requires_an_observed_push_origin_even_when_push_is_reported_successful()
        => Assert.Equal(ProjectRepositoryProbeVerdicts.OriginMismatch,
            ProjectRepositoryPolicy.DecideProbe("https://github.com/org/repo.git",
                new ProjectRepositoryProbeRequest("https://github.com/org/repo.git", null, true, true, false)));

    [Theory]
    [InlineData("https://github.com/org/repo.git", ProjectRepositoryProbeVerdicts.Admitted)]
    [InlineData("https://github.com/org/repo-other.git", ProjectRepositoryProbeVerdicts.OriginMismatch)]
    public void Probe_accepts_the_app_https_url_of_an_ssh_registration(string observed, string verdict)
        => Assert.Equal(verdict, ProjectRepositoryPolicy.DecideProbe("git@github.com:Org/Repo",
            new ProjectRepositoryProbeRequest(observed, observed, true, true, false)));

    [Theory]
    [InlineData(false, null, null)]
    [InlineData(true, null, ProjectRepositoryPolicy.ProbeRequired)]
    [InlineData(true, "", ProjectRepositoryPolicy.ProbeRequired)]
    [InlineData(true, ProjectRepositoryProbeVerdicts.FallbackRemoteOnly, ProjectRepositoryPolicy.ProbeDenied)]
    [InlineData(true, ProjectRepositoryProbeVerdicts.PushFailed, ProjectRepositoryPolicy.ProbeDenied)]
    [InlineData(true, ProjectRepositoryProbeVerdicts.Admitted, null)]
    public void Registered_project_claim_requires_this_runners_latest_admitted_probe(
        bool registered, string? verdict, string? expected)
        => Assert.Equal(expected, ProjectRepositoryPolicy.ClaimRefusal(registered, verdict));

    // ---- HTTP acceptance ------------------------------------------------------
}

public sealed class IdentityBootstrapTests : IdentityBootstrapTestBase
{
    [Fact]
    public async Task First_login_requires_the_installer_code_and_bootstrap_closes_for_good()
    {
        using var temp = new TempDirectory();
        string? loginFactorCode = null;
        await using (var factory = new IdentityFactory(temp.Path, OwnerCode))
        {
            using var edge = Client(factory, StudioToken);
            var installation = await edge.GetFromJsonAsync<InstallationIdentityDto>("/api/v1/installation");
            Assert.True(installation!.OwnerBootstrapArmed);
            Assert.False(installation.OwnerBootstrapped);
            var beforeBootstrap = await edge.GetFromJsonAsync<StudioAuthStatusDto>("/api/v1/studio/auth/status");
            Assert.True(beforeBootstrap!.BootstrapRequired);
            Assert.True(beforeBootstrap.BootstrapCodeRequired);

            Assert.Equal("owner-bootstrap-code-required", await ErrorCodeAsync(await edge.PostAsJsonAsync(
                "/api/v1/studio/auth/bootstrap", new StudioBootstrapRequest("owner", OwnerPassword)), HttpStatusCode.Unauthorized));
            Assert.Equal("owner-bootstrap-code-invalid", await ErrorCodeAsync(await edge.PostAsJsonAsync(
                "/api/v1/studio/auth/bootstrap",
                new StudioBootstrapRequest("owner", OwnerPassword, BootstrapCode: OtherOwnerCode)), HttpStatusCode.Unauthorized));

            var owner = await BootstrapOwnerAsync(edge, factory);
            loginFactorCode = await StudioFactorTestHelper.EnrollTotpAsync(edge, DefaultNow.UtcDateTime);
            Assert.StartsWith("rcv_", owner.RecoveryCode, StringComparison.Ordinal);
            Assert.DoesNotContain("ats_", owner.SessionToken, StringComparison.Ordinal);
            var afterBootstrap = await edge.GetFromJsonAsync<StudioAuthStatusDto>("/api/v1/studio/auth/status");
            Assert.False(afterBootstrap!.BootstrapRequired);
            Assert.False(afterBootstrap.BootstrapCodeRequired);

            Assert.Equal("studio-already-bootstrapped", await ErrorCodeAsync(await edge.PostAsJsonAsync(
                "/api/v1/studio/auth/bootstrap",
                new StudioBootstrapRequest("second", OwnerPassword, BootstrapCode: OwnerCode)), HttpStatusCode.Conflict));
        }

        // Re-running the installer with a fresh code file cannot create a new owner.
        await using (var rerun = new IdentityFactory(temp.Path, OtherOwnerCode))
        {
            using var edge = Client(rerun, StudioToken);
            var installation = await edge.GetFromJsonAsync<InstallationIdentityDto>("/api/v1/installation");
            Assert.True(installation!.OwnerBootstrapped);
            Assert.False(installation.OwnerBootstrapArmed);
            Assert.False((await edge.GetFromJsonAsync<StudioAuthStatusDto>(
                "/api/v1/studio/auth/status"))!.BootstrapCodeRequired);
            Assert.Equal("studio-already-bootstrapped", await ErrorCodeAsync(await edge.PostAsJsonAsync(
                "/api/v1/studio/auth/bootstrap",
                new StudioBootstrapRequest("intruder", OwnerPassword, BootstrapCode: OtherOwnerCode)), HttpStatusCode.Conflict));
            var login = await edge.PostAsJsonAsync("/api/v1/studio/auth/login",
                new StudioLoginRequest("owner", OwnerPassword, loginFactorCode));
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }
    }

    [Fact]
    public async Task Interrupted_setup_keeps_the_original_armed_code_without_implicit_rotation()
    {
        using var temp = new TempDirectory();
        await using (var first = new IdentityFactory(temp.Path, OwnerCode))
        {
            using var edge = Client(first, StudioToken);
            Assert.True((await edge.GetFromJsonAsync<InstallationIdentityDto>("/api/v1/installation"))!.OwnerBootstrapArmed);
        }

        // The setup was interrupted before first login and rerun with a different code file.
        await using var rerun = new IdentityFactory(temp.Path, OtherOwnerCode);
        using var client = Client(rerun, StudioToken);
        Assert.Equal("owner-bootstrap-code-invalid", await ErrorCodeAsync(await client.PostAsJsonAsync(
            "/api/v1/studio/auth/bootstrap",
            new StudioBootstrapRequest("owner", OwnerPassword, BootstrapCode: OtherOwnerCode)), HttpStatusCode.Unauthorized));
        await BootstrapOwnerAsync(client, rerun);
    }

    [Fact]
    public async Task Operator_and_viewer_sessions_are_denied_identity_and_project_administration()
    {
        using var temp = new TempDirectory();
        await using var factory = new IdentityFactory(temp.Path, OwnerCode);
        using var edge = Client(factory, StudioToken);
        var owner = await BootstrapOwnerAsync(edge, factory);
        using var ownerClient = Client(factory, StudioToken, owner.SessionToken);

        var created = await ownerClient.PostAsJsonAsync("/api/v1/studio/auth/users",
            new StudioCreateUserRequest("alex", "operator password 1", StudioUserRoles.Operator));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.True((await created.Content.ReadFromJsonAsync<StudioAuthUserDto>())!.MustChangePassword);
        Assert.Equal("invalid-request", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync("/api/v1/studio/auth/users",
            new StudioCreateUserRequest("second-owner", "operator password 1", StudioUserRoles.Owner)), HttpStatusCode.BadRequest));

        var login = await (await edge.PostAsJsonAsync("/api/v1/studio/auth/login",
            new StudioLoginRequest("alex", "operator password 1"))).Content.ReadFromJsonAsync<StudioAuthSessionDto>();
        using var operatorClient = Client(factory, StudioToken, login!.SessionToken);
        var operatorCode = await StudioFactorTestHelper.EnrollTotpAsync(operatorClient, DefaultNow.UtcDateTime);
        factory.Clock.Advance(TimeSpan.FromSeconds(30));
        (await operatorClient.PostAsJsonAsync("/api/v1/studio/auth/step-up", new StudioStepUpRequest(operatorCode)))
            .EnsureSuccessStatusCode();
        operatorClient.DefaultRequestHeaders.Add(CredentialViewProtocol.ActingRoleHeader, StudioUserRoles.Owner);

        // The operator keeps ordinary task access.
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync("/api/v1/studio/board")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync("/api/v1/management/remote-hosts/enrolments")).StatusCode);
        Assert.Equal("owner-role-required", await ErrorCodeAsync(await operatorClient.PostAsJsonAsync(
            "/api/v1/management/host-join-tokens", new CreateHostJoinTokenRequest("https://tasks.example.test", "host-b", "coding")),
            HttpStatusCode.Forbidden));
        Assert.Equal("owner-role-required", await ErrorCodeAsync(await operatorClient.PutAsJsonAsync(
            "/api/v1/management/remote-hosts/host-b/enrolment", CodingHostRequest(0)), HttpStatusCode.Forbidden));

        Assert.Equal("owner-role-required", await ErrorCodeAsync(await operatorClient.PostAsJsonAsync(
            "/api/v1/management/enrolments",
            new CreateEnrolmentRequest("runner:x", TaskServerPrincipalKinds.Runner, "x")), HttpStatusCode.Forbidden));
        Assert.Equal("owner-role-required", await ErrorCodeAsync(await operatorClient.PostAsJsonAsync(
            "/api/v1/studio/auth/users",
            new StudioCreateUserRequest("eve", "operator password 1", StudioUserRoles.Viewer)), HttpStatusCode.Forbidden));
        Assert.Equal("owner-role-required", await ErrorCodeAsync(await operatorClient.PostAsJsonAsync(
            "/api/v1/projects/registrations", Registration("prj-a", "https://github.com/org/a.git")), HttpStatusCode.Forbidden));

        // The edge bearer alone, without a human session, administers nothing.
        using var bareEdge = Client(factory, StudioToken);
        Assert.Equal("authentication-required", await ErrorCodeAsync(await bareEdge.PostAsJsonAsync(
            "/api/v1/management/enrolments",
            new CreateEnrolmentRequest("runner:x", TaskServerPrincipalKinds.Runner, "x")), HttpStatusCode.Unauthorized));

        // X-Client-Id is attribution only and never authentication.
        using var hinted = Client(factory, credential: null);
        hinted.DefaultRequestHeaders.Add("X-Client-Id", "owner");
        hinted.DefaultRequestHeaders.Add("X-Studio-Session-Token", owner.SessionToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await hinted.PostAsJsonAsync(
            "/api/v1/management/enrolments",
            new CreateEnrolmentRequest("runner:x", TaskServerPrincipalKinds.Runner, "x"))).StatusCode);
    }
}

public sealed class CodingAttachmentIdentityTests : IdentityBootstrapTestBase
{
    [Fact]
    public async Task One_owner_step_up_issues_one_host_bound_coding_join_and_one_exchange()
    {
        using var temp = new TempDirectory();
        await using var factory = new IdentityFactory(temp.Path, OwnerCode);
        using var edge = Client(factory, StudioToken);
        var owner = await BootstrapOwnerAsync(edge, factory);
        using var ownerClient = Client(factory, StudioToken, owner.SessionToken);
        const string join = "/api/v1/management/host-join-tokens";
        const string exchange = "/api/v1/enrolments/exchange";
        var request = new CreateHostJoinTokenRequest("https://tasks.example.test", "host-b", "coding");
        using var edgeOnly = Client(factory, StudioToken);
        edgeOnly.DefaultRequestHeaders.Add(CredentialViewProtocol.ActingRoleHeader, StudioUserRoles.Owner);
        Assert.Equal("authentication-required", await ErrorCodeAsync(await edgeOnly.PostAsJsonAsync(join, request), HttpStatusCode.Unauthorized));
        Assert.Equal("step-up-required", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync(join, request), HttpStatusCode.Forbidden));
        await StepUpAsync(factory, ownerClient);
        factory.Clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal("step-up-required", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync(join, request), HttpStatusCode.Forbidden));

        await StepUpAsync(factory, ownerClient);
        var issuedResponses = await Task.WhenAll(ownerClient.PostAsJsonAsync(join, request),
            ownerClient.PostAsJsonAsync(join, request with { RunnerName = "host-c" }));
        var created = Assert.Single(issuedResponses, response => response.StatusCode == HttpStatusCode.Created);
        Assert.True(created.Headers.CacheControl?.NoStore);
        Assert.Equal("step-up-required", await ErrorCodeAsync(Assert.Single(issuedResponses, response => response != created),
            HttpStatusCode.Forbidden));
        var issued = (await created.Content.ReadFromJsonAsync<IssuedHostJoinToken>())!;
        Assert.Equal(factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(15), issued.ExpiresAt);
        var body = issued.JoinToken.Split('.')[1].Replace('-', '+').Replace('_', '/');
        using var payload = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(
            body.PadRight(body.Length + (4 - body.Length % 4) % 4, '=')));
        var code = payload.RootElement.GetProperty("enrolmentCode").GetString()!;
        var installationId = payload.RootElement.GetProperty("installationId").GetString()!;
        using var anonymous = Client(factory, credential: null);
        Assert.Equal("enrolment-denied", await ErrorCodeAsync(await anonymous.PostAsJsonAsync(exchange,
            new ExchangeEnrolmentRequest(code, installationId + "-other")), HttpStatusCode.Unauthorized));
        var exchangeRequest = new ExchangeEnrolmentRequest(code, installationId);
        var redeemed = await Task.WhenAll(anonymous.PostAsJsonAsync(exchange, exchangeRequest),
            anonymous.PostAsJsonAsync(exchange, exchangeRequest));
        var accepted = Assert.Single(redeemed, response => response.StatusCode == HttpStatusCode.Created);
        Assert.Equal("enrolment-denied", await ErrorCodeAsync(Assert.Single(redeemed, response => response != accepted),
            HttpStatusCode.Unauthorized));
        var credential = (await accepted.Content.ReadFromJsonAsync<ExchangedEnrolment>())!.Issued;
        Assert.Equal(RunnerCredentialRoles.Coding, credential.Principal.Role);
        Assert.Equal(issued.RunnerId, credential.Principal.RunnerId);
        Assert.Equal(issued.RunnerId, credential.Principal.BoundHostId);
        using var runner = Client(factory, credential.Credential);
        var registration = new RegisterRunnerRequest(issued.RunnerId, "wrong-host", "instance-1", "1.0.0",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]);
        Assert.Equal("runner-host-mismatch", await ErrorCodeAsync(await runner.PutAsJsonAsync(
            $"/api/v1/runners/{issued.RunnerId}", registration), HttpStatusCode.Forbidden));
        (await runner.PutAsJsonAsync($"/api/v1/runners/{issued.RunnerId}", registration with { HostId = issued.RunnerId }))
            .EnsureSuccessStatusCode();
        var audit = await factory.Services.GetRequiredService<TaskServerStore>().ListAuditAsync(0, default);
        var receipt = Assert.Single(audit, item => item.Action == "enrolment.created");
        Assert.Equal(owner.Status.User!.UserId, receipt.ActorId);
        Assert.Contains(installationId, receipt.DetailJson);
        Assert.Contains(issued.RunnerId, receipt.DetailJson);
        Assert.Contains(RunnerCredentialRoles.Coding, receipt.DetailJson);
        Assert.DoesNotContain(audit, item => item.DetailJson.Contains(code, StringComparison.Ordinal)
            || item.DetailJson.Contains(credential.Credential!, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Coding_attachment_resumes_the_same_operation_and_shares_the_observed_allocation()
    {
        using var temp = new TempDirectory();
        await using var factory = new IdentityFactory(temp.Path, OwnerCode);
        using var edge = Client(factory, StudioToken);
        var owner = await BootstrapOwnerAsync(edge, factory);
        using var ownerClient = Client(factory, StudioToken, owner.SessionToken);
        var store = factory.Services.GetRequiredService<TaskServerStore>();
        var reviewEnrolment = await store.CreateEnrolmentAsync(new CreateEnrolmentRequest("runner:review-b",
            TaskServerPrincipalKinds.Runner, "review-b", Role: RunnerCredentialRoles.Review), "fixture", default);
        var review = (await store.ExchangeEnrolmentAsync(
            new(reviewEnrolment.EnrolmentCode, reviewEnrolment.InstallationId), default)).Issued;
        await store.RegisterRunnerAsync("review-b", new("review-b", "review-container", "review-instance", "1.0.0",
            TaskServerProtocol.Current, [ReviewCapabilities.ReviewExecutor]), "fixture", default);
        await store.RegisterRunnerAsync("gate-b", new("gate-b", "gate-container", "gate-instance", "1.0.0",
            TaskServerProtocol.Current, []), "fixture", default);
        var profile = new PhysicalReservationProfile(24, 4, ["review-container", "gate-container"],
            Resources: new PhysicalResourceProfile(128L << 20, 200, 1 << 20, 4, 8 << 20, 12));
        var approved = await store.UpdateRuntimeCapacitySettingsAsync("physical-b", new(1, 80, "balanced", 0, profile),
            "fixture", default);
        var existingRoles = new[] { new HostRolePrincipalDto(HostRoles.Review, "physical-b-review") };
        var existingHost = await store.EnrolHostAsync("physical-b", new("linux", existingRoles,
            new HostEnvelopeDto(2, 0, 1), 0), "fixture", default);

        const string join = "/api/v1/management/host-join-tokens";
        const string exchange = "/api/v1/enrolments/exchange";
        var target = new CodingRoleAttachmentTarget("review-b", new string('a', 64));
        var request = new CreateHostJoinTokenRequest("https://tasks.example.test", "physical-b", "coding", target);
        Assert.Equal("step-up-required", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync(join, request), HttpStatusCode.Forbidden));
        await StepUpAsync(factory, ownerClient);
        Assert.Equal("coding-attachment-host-mismatch", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync(join,
            request with { RunnerName = "physical-c" }), HttpStatusCode.Conflict));
        using var created = await ownerClient.PostAsJsonAsync(join, request);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var issued = (await created.Content.ReadFromJsonAsync<IssuedHostJoinToken>())!;
        var enrolmentId = Assert.IsType<string>(issued.EnrolmentId);
        var body = issued.JoinToken.Split('.')[1].Replace('-', '+').Replace('_', '/');
        using var payload = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(
            body.PadRight(body.Length + (4 - body.Length % 4) % 4, '=')));
        var code = payload.RootElement.GetProperty("enrolmentCode").GetString()!;
        var installationId = payload.RootElement.GetProperty("installationId").GetString()!;
        var proof = new CodingRoleAttachmentProof(enrolmentId, target.MachineFingerprint, new string('b', 64));
        var redeem = new ExchangeEnrolmentRequest(code, installationId, proof);
        using var anonymous = Client(factory, credential: null);
        foreach (var refused in new[] { redeem with { Attachment = null },
                     redeem with { Attachment = proof with { MachineFingerprint = new string('c', 64) } } })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(exchange, refused)).StatusCode);
        using var first = await anonymous.PostAsJsonAsync(exchange, redeem);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var original = (await first.Content.ReadFromJsonAsync<ExchangedEnrolment>())!.Issued;
        Assert.Equal("physical-b-coding", original.Principal.RunnerId);
        Assert.Equal("physical-b", original.Principal.BoundHostId);
        Assert.DoesNotContain(TaskServerScopes.RepositoriesWrite, original.Principal.Scopes);

        factory.Clock.Advance(TimeSpan.FromMinutes(16));
        using var replay = await anonymous.PostAsJsonAsync(exchange, redeem);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal(original.Credential, (await replay.Content.ReadFromJsonAsync<ExchangedEnrolment>())!.Issued.Credential);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(exchange,
            redeem with { Attachment = proof with { ResumeKey = new string('c', 64) } })).StatusCode);
        await StepUpAsync(factory, ownerClient);
        Assert.Equal("coding-attachment-exists", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync(join, request),
            HttpStatusCode.Conflict));

        using var coding = Client(factory, original.Credential);
        var register = new RegisterRunnerRequest("coding", "review-container", "coding-instance", "1.0.0",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]);
        const string registration = "/api/v1/runners/physical-b-coding";
        Assert.Equal("runner-host-mismatch", await ErrorCodeAsync(await coding.PutAsJsonAsync(registration, register),
            HttpStatusCode.Forbidden));
        (await coding.PutAsJsonAsync(registration, register with { HostId = "physical-b" })).EnsureSuccessStatusCode();
        foreach (var host in new[] { "physical-b", "review-container", "gate-container" })
        {
            var allocation = (await store.GetRuntimeCapacitySettingsAsync(host, default))!;
            Assert.Equal("physical-b", allocation.PhysicalHostId);
            Assert.Equal(approved.AllocationVersion, allocation.AllocationVersion);
            Assert.Equal(profile.Resources, allocation.PhysicalReservation!.Resources);
        }
        var attachedHost = Assert.Single(await store.ListHostEnrolmentsAsync(default));
        Assert.Equal(existingHost.Generation + 1, attachedHost.Generation);
        Assert.Equal(existingHost.Envelope with { CodingSlots = 1 }, attachedHost.Envelope);
        Assert.Contains(existingRoles[0], attachedHost.Roles);
        Assert.Contains(new HostRolePrincipalDto(HostRoles.Coding, "physical-b-coding"), attachedHost.Roles);
        Assert.NotNull(await store.AuthenticatePrincipalAsync(review.Credential!, default));
        var audit = await store.ListAuditAsync(0, default);
        Assert.Single(audit, row => row.Action == "enrolment.exchanged"
            && row.DetailJson.Contains(enrolmentId, StringComparison.Ordinal));
        Assert.DoesNotContain(audit, row => row.DetailJson.Contains(proof.ResumeKey, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("https://tasks.example.test")]
    [InlineData("https://tasks.lan:5443")]
    public async Task Coding_handoff_uses_owner_step_up_and_only_registration_creates_a_host(string origin)
    {
        using var temp = new TempDirectory();
        var transport = new HandoffTransport();
        await using var factory = new IdentityFactory(temp.Path, OwnerCode, handoff: transport);
        using var edge = Client(factory, StudioToken);
        var owner = await BootstrapOwnerAsync(edge, factory);
        using var browser = Client(factory, StudioToken, owner.SessionToken);
        var store = factory.Services.GetRequiredService<TaskServerStore>();
        await store.RegisterRunnerAsync("review-a", new("review-a", "review-container", "review-instance", "1.0.0",
            TaskServerProtocol.Current, [ReviewCapabilities.ReviewExecutor]), "fixture", default);
        var profile = new PhysicalReservationProfile(24, 4, ["review-container"],
            Resources: new PhysicalResourceProfile(128L << 20, 200, 1 << 20, 4, 8 << 20, 12));
        await store.UpdateRuntimeCapacitySettingsAsync("physical-a", new(1, 80, "balanced", 0, profile),
            "fixture", default);

        const string handoffs = "/api/v1/management/coding-role-handoffs";
        const string exchange = "/api/v1/enrolments/exchange";
        var fingerprint = new string('a', 64);
        var request = new CreateCodingRoleHandoffRequest(origin, "physical-a", new("review-a", fingerprint), "runner@wrong");
        Assert.Equal("step-up-required", await ErrorCodeAsync(await browser.PostAsJsonAsync(handoffs, request),
            HttpStatusCode.Forbidden));
        Assert.Null(transport.Token);
        await StepUpAsync(factory, browser);
        Assert.Equal("coding-handoff-delivery-unconfirmed", await ErrorCodeAsync(
            await browser.PostAsJsonAsync(handoffs, request), HttpStatusCode.BadGateway));
        Assert.Null(transport.Token);
        Assert.DoesNotContain(await store.ListRunnerCapabilitySnapshotsAsync(default), x => x.RunnerId == "physical-a-coding");

        factory.Clock.Advance(TimeSpan.FromMinutes(16));
        await StepUpAsync(factory, browser);
        request = request with { SshTarget = "runner@physical-a" };
        using var staged = await browser.PostAsJsonAsync(handoffs, request);
        Assert.Equal(HttpStatusCode.Created, staged.StatusCode);
        Assert.Equal("no-store", staged.Headers.CacheControl?.ToString());
        var result = (await staged.Content.ReadFromJsonAsync<StagedCodingRoleHandoff>())!;
        Assert.Equal("physical-a-coding", result.RunnerId);
        Assert.DoesNotContain("joinToken", await staged.Content.ReadAsStringAsync());
        Assert.DoesNotContain(await store.ListRunnerCapabilitySnapshotsAsync(default), x => x.RunnerId == result.RunnerId);

        ExchangeEnrolmentRequest Redemption()
        {
            var token = Assert.IsType<string>(transport.Token);
            var body = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
            using var payload = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(
                body.PadRight(body.Length + (4 - body.Length % 4) % 4, '=')));
            Assert.Equal(origin, payload.RootElement.GetProperty("serverUrl").GetString());
            return new(payload.RootElement.GetProperty("enrolmentCode").GetString()!,
                payload.RootElement.GetProperty("installationId").GetString()!,
                new(result.EnrolmentId, fingerprint, new string('b', 64)));
        }

        using var host = Client(factory, credential: null);
        var expired = Redemption();
        factory.Clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.PostAsJsonAsync(exchange, expired)).StatusCode);

        await StepUpAsync(factory, browser);
        using var replacement = await browser.PostAsJsonAsync(handoffs, request);
        replacement.EnsureSuccessStatusCode();
        result = (await replacement.Content.ReadFromJsonAsync<StagedCodingRoleHandoff>())!;
        var redeem = Redemption();
        using var redeemed = await host.PostAsJsonAsync(exchange, redeem);
        redeemed.EnsureSuccessStatusCode();
        var principal = (await redeemed.Content.ReadFromJsonAsync<ExchangedEnrolment>())!.Issued;
        Assert.DoesNotContain(TaskServerScopes.RepositoriesWrite, principal.Principal.Scopes);
        Assert.DoesNotContain(await store.ListRunnerCapabilitySnapshotsAsync(default), x => x.RunnerId == result.RunnerId);

        using var replayed = await host.PostAsJsonAsync(exchange, redeem);
        Assert.Equal(principal.Credential, (await replayed.Content.ReadFromJsonAsync<ExchangedEnrolment>())!.Issued.Credential);
        using var coding = Client(factory, principal.Credential);
        using var registered = await coding.PutAsJsonAsync("/api/v1/runners/" + result.RunnerId,
            new RegisterRunnerRequest("coding", "physical-a", "coding-instance", "1.0.0",
                TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
        registered.EnsureSuccessStatusCode();
        Assert.Contains(await store.ListRunnerCapabilitySnapshotsAsync(default),
            x => x.RunnerId == result.RunnerId && x.InstanceId == "coding-instance");
    }

    [Fact]
    public async Task Coding_role_addition_consumes_the_same_step_up_and_preserves_non_privileged_host_updates()
    {
        using var temp = new TempDirectory();
        await using var factory = new IdentityFactory(temp.Path, OwnerCode);
        using var edge = Client(factory, StudioToken);
        var owner = await BootstrapOwnerAsync(edge, factory);
        using var ownerClient = Client(factory, StudioToken, owner.SessionToken);
        const string host = "/api/v1/management/remote-hosts/host-b/enrolment";
        const string enrolments = "/api/v1/management/enrolments";
        const string principals = "/api/v1/management/principals";
        var direct = new CreatePrincipalRequest("runner:coder-b", TaskServerPrincipalKinds.Runner,
            [TaskServerScopes.RunsClaim], "coder-b", "host-b");
        var enrolment = new CreateEnrolmentRequest("runner:coder-b", TaskServerPrincipalKinds.Runner, "coder-b",
            RepositoryWrite: true, Role: RunnerCredentialRoles.Coding, HostId: "host-b");
        var reviewOnly = new EnrolHostRequest("linux", [new HostRolePrincipalDto(HostRoles.Review, "review-b")],
            new HostEnvelopeDto(2, 0, 1), 0);
        (await ownerClient.PutAsJsonAsync(host, reviewOnly)).EnsureSuccessStatusCode();
        Assert.Equal("step-up-required", await ErrorCodeAsync(await ownerClient.PutAsJsonAsync(host, CodingHostRequest(1)), HttpStatusCode.Forbidden));
        Assert.Equal("step-up-required", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync(principals, direct), HttpStatusCode.Forbidden));
        Assert.Equal("step-up-required", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync(enrolments, enrolment), HttpStatusCode.Forbidden));
        await StepUpAsync(factory, ownerClient);
        (await ownerClient.PostAsJsonAsync(principals, direct)).EnsureSuccessStatusCode();
        Assert.Equal("step-up-required", await ErrorCodeAsync(await ownerClient.PutAsJsonAsync(host, CodingHostRequest(1)), HttpStatusCode.Forbidden));
        await StepUpAsync(factory, ownerClient);
        Assert.Equal("runner-host-mismatch", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync(
            enrolments, enrolment with { HostId = "elsewhere" }), HttpStatusCode.Conflict));
        // The refused target rolled back the proof consumption with its transaction.
        (await ownerClient.PutAsJsonAsync(host, CodingHostRequest(1))).EnsureSuccessStatusCode();
        Assert.Equal("step-up-required", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync(enrolments, enrolment), HttpStatusCode.Forbidden));
        (await ownerClient.PutAsJsonAsync(host, CodingHostRequest(2) with { Envelope = new HostEnvelopeDto(3, 2, 1) }))
            .EnsureSuccessStatusCode();
        await StepUpAsync(factory, ownerClient);
        Assert.Equal(HttpStatusCode.Created, (await ownerClient.PostAsJsonAsync(enrolments, enrolment)).StatusCode);
    }
}

public sealed class RunnerEnrolmentIdentityTests : IdentityBootstrapTestBase
{
    [Fact]
    public async Task Enrolment_issues_one_separately_revocable_principal_and_denies_stolen_or_expired_codes()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 25, 12, 0, 0, TimeSpan.Zero));
        await using var factory = new IdentityFactory(temp.Path, OwnerCode, clock);
        using var edge = Client(factory, StudioToken);
        var owner = await BootstrapOwnerAsync(edge, factory);
        using var ownerClient = Client(factory, StudioToken, owner.SessionToken);
        var installationId = (await edge.GetFromJsonAsync<InstallationIdentityDto>("/api/v1/installation"))!.InstallationId;
        using var anonymous = Client(factory, credential: null);

        var runnerA = await EnrolAsync(factory, ownerClient, "runner:host-a", "host-a");
        Assert.Equal(installationId, runnerA.InstallationId);
        Assert.StartsWith("enr_", runnerA.EnrolmentCode, StringComparison.Ordinal);

        // The code is not a bearer.
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Client(factory, runnerA.EnrolmentCode).GetAsync(RunnerProbePath)).StatusCode);

        var exchanged = await anonymous.PostAsJsonAsync("/api/v1/enrolments/exchange",
            new ExchangeEnrolmentRequest(runnerA.EnrolmentCode, installationId));
        Assert.Equal(HttpStatusCode.Created, exchanged.StatusCode);
        var hostA = (await exchanged.Content.ReadFromJsonAsync<ExchangedEnrolment>())!.Issued;
        Assert.Equal("host-a", hostA.Principal.RunnerId);
        using var hostAClient = Client(factory, hostA.Credential);
        Assert.Equal(HttpStatusCode.OK, (await hostAClient.GetAsync(RunnerProbePath)).StatusCode);

        // A stolen, already-consumed code is denied and the denial is audited.
        Assert.Equal("enrolment-denied", await ErrorCodeAsync(await anonymous.PostAsJsonAsync(
            "/api/v1/enrolments/exchange", new ExchangeEnrolmentRequest(runnerA.EnrolmentCode, installationId)),
            HttpStatusCode.Unauthorized));

        // Expired code.
        var runnerB = await EnrolAsync(factory, ownerClient, "runner:host-b", "host-b", ttl: 60);
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal("enrolment-denied", await ErrorCodeAsync(await anonymous.PostAsJsonAsync(
            "/api/v1/enrolments/exchange", new ExchangeEnrolmentRequest(runnerB.EnrolmentCode, installationId)),
            HttpStatusCode.Unauthorized));

        // Interrupted host setup: a new code withdraws the earlier unused one.
        var first = await EnrolAsync(factory, ownerClient, "runner:host-c", "host-c");
        var second = await EnrolAsync(factory, ownerClient, "runner:host-c", "host-c");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/v1/enrolments/exchange",
            new ExchangeEnrolmentRequest(first.EnrolmentCode, installationId))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await anonymous.PostAsJsonAsync("/api/v1/enrolments/exchange",
            new ExchangeEnrolmentRequest(second.EnrolmentCode, installationId))).StatusCode);

        // Explicit revocation of a pending code.
        var engine = await EnrolAsync(factory, ownerClient, "engine-1", null, TaskServerPrincipalKinds.Engine);
        Assert.Equal(HttpStatusCode.OK, (await ownerClient.PostAsync(
            $"/api/v1/management/enrolments/{engine.EnrolmentId}/revoke", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/v1/enrolments/exchange",
            new ExchangeEnrolmentRequest(engine.EnrolmentCode, installationId))).StatusCode);

        // Rotation is explicit; the old secret stops working once the host has
        // received and acknowledged the new one.
        var rotation = await ownerClient.PostAsJsonAsync("/api/v1/management/principals/runner:host-a/rotate",
            new RotatePrincipalRequest(1, "host-a-rotation",
                [new PrincipalRotationConsumer("host-a", TaskServerScopes.TasksRead)]));
        Assert.True(rotation.IsSuccessStatusCode, await rotation.Content.ReadAsStringAsync());
        var rotated = await rotation.Content.ReadFromJsonAsync<IssuedPrincipalCredential>();
        using var rotatedClient = Client(factory, rotated!.Credential);
        (await rotatedClient.PostAsync("/api/v1/principal-rotations/host-a-rotation/delivered", null))
            .EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await rotatedClient.GetAsync(RunnerProbePath)).StatusCode);
        (await rotatedClient.PostAsJsonAsync("/api/v1/principal-rotations/host-a-rotation/ack",
            new PrincipalRotationAcknowledgement("host-a"))).EnsureSuccessStatusCode();
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.Unauthorized, (await hostAClient.GetAsync(RunnerProbePath)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await rotatedClient.GetAsync(RunnerProbePath)).StatusCode);

        // Loss of host A: revoke only its identity; host C keeps working.
        Assert.Equal(HttpStatusCode.OK, (await ownerClient.PostAsync(
            "/api/v1/management/principals/runner:host-a/revoke", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(factory, rotated.Credential).GetAsync(RunnerProbePath)).StatusCode);
        var audit = await ownerClient.GetFromJsonAsync<List<AuditRecordDto>>("/api/v1/management/audit");
        Assert.Contains(audit!, record => record.Action == "enrolment.denied");
        Assert.DoesNotContain(audit!, record => record.DetailJson.Contains("enr_", StringComparison.Ordinal)
                                                || record.DetailJson.Contains("ats_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Owner_can_reissue_a_join_code_after_a_failed_host_install()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 25, 12, 0, 0, TimeSpan.Zero));
        await using var factory = new IdentityFactory(temp.Path, OwnerCode, clock);
        using var edge = Client(factory, StudioToken);
        var owner = await BootstrapOwnerAsync(edge, factory);
        using var ownerClient = Client(factory, StudioToken, owner.SessionToken);
        var installationId = (await edge.GetFromJsonAsync<InstallationIdentityDto>("/api/v1/installation"))!.InstallationId;
        using var anonymous = Client(factory, credential: null);

        var first = await EnrolAsync(factory, ownerClient, "runner:host-a", "host-a");
        var firstExchange = await anonymous.PostAsJsonAsync("/api/v1/enrolments/exchange",
            new ExchangeEnrolmentRequest(first.EnrolmentCode, installationId));
        Assert.Equal(HttpStatusCode.Created, firstExchange.StatusCode);
        var oldCredential = (await firstExchange.Content.ReadFromJsonAsync<ExchangedEnrolment>())!.Issued.Credential;

        // Setup lost the credential before it could save it. The owner issues a fresh code.
        var replacement = await EnrolAsync(factory, ownerClient, "runner:host-a", "host-a");
        Assert.Equal(HttpStatusCode.OK,
            (await Client(factory, oldCredential).GetAsync(RunnerProbePath)).StatusCode);
        await StepUpAsync(factory, ownerClient);
        Assert.Equal("runner-identity-exists", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync(
            "/api/v1/management/enrolments",
            new CreateEnrolmentRequest("runner:other-id", TaskServerPrincipalKinds.Runner, "host-a")),
            HttpStatusCode.Conflict));
        var replacementExchange = await anonymous.PostAsJsonAsync("/api/v1/enrolments/exchange",
            new ExchangeEnrolmentRequest(replacement.EnrolmentCode, installationId));
        Assert.Equal(HttpStatusCode.Created, replacementExchange.StatusCode);
        var newCredential = (await replacementExchange.Content.ReadFromJsonAsync<ExchangedEnrolment>())!.Issued.Credential;
        Assert.NotEqual(oldCredential, newCredential);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Client(factory, oldCredential).GetAsync(RunnerProbePath)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await Client(factory, newCredential).GetAsync(RunnerProbePath)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(
            "/api/v1/enrolments/exchange", new ExchangeEnrolmentRequest(replacement.EnrolmentCode, installationId)))
            .StatusCode);
    }
}

public sealed class InstallationIdentityTests : IdentityBootstrapTestBase
{
    [Fact]
    public async Task Two_installations_cannot_silently_share_an_identity()
    {
        using var tempA = new TempDirectory();
        using var tempB = new TempDirectory();
        await using var a = new IdentityFactory(tempA.Path, OwnerCode);
        await using var b = new IdentityFactory(tempB.Path, OwnerCode);
        using var edgeA = Client(a, StudioToken);
        using var edgeB = Client(b, StudioToken);
        var idA = (await edgeA.GetFromJsonAsync<InstallationIdentityDto>("/api/v1/installation"))!.InstallationId;
        var idB = (await edgeB.GetFromJsonAsync<InstallationIdentityDto>("/api/v1/installation"))!.InstallationId;
        Assert.NotEqual(idA, idB);

        var ownerA = await BootstrapOwnerAsync(edgeA, a);
        var ownerB = await BootstrapOwnerAsync(edgeB, b);
        using var ownerClientA = Client(a, StudioToken, ownerA.SessionToken);
        using var ownerClientB = Client(b, StudioToken, ownerB.SessionToken);
        var enrolmentA = await EnrolAsync(a, ownerClientA, "runner:shared", "shared");
        var enrolmentB = await EnrolAsync(b, ownerClientB, "runner:shared", "shared");

        // A code from A presented to B is unknown there.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(b, null).PostAsJsonAsync("/api/v1/enrolments/exchange",
            new ExchangeEnrolmentRequest(enrolmentA.EnrolmentCode, idB))).StatusCode);
        // A host that expects installation A refuses to join B even with B's valid code.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(b, null).PostAsJsonAsync("/api/v1/enrolments/exchange",
            new ExchangeEnrolmentRequest(enrolmentB.EnrolmentCode, idA))).StatusCode);

        var issuedA = (await (await Client(a, null).PostAsJsonAsync("/api/v1/enrolments/exchange",
            new ExchangeEnrolmentRequest(enrolmentA.EnrolmentCode, idA))).Content.ReadFromJsonAsync<ExchangedEnrolment>())!;
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(b, issuedA.Issued.Credential).GetAsync(RunnerProbePath)).StatusCode);
        // Owner sessions do not cross installations either.
        using var crossed = Client(b, StudioToken, ownerA.SessionToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await crossed.GetAsync("/api/v1/studio/auth/users")).StatusCode);
    }

    [Fact]
    public async Task Owner_recovery_replaces_the_password_revokes_sessions_and_rotates_the_code_once()
    {
        using var temp = new TempDirectory();
        await using var factory = new IdentityFactory(temp.Path, OwnerCode);
        using var edge = Client(factory, StudioToken);
        var owner = await BootstrapOwnerAsync(edge, factory);
        var loginFactorCode = await StudioFactorTestHelper.EnrollTotpAsync(edge, DefaultNow.UtcDateTime);

        Assert.Equal("invalid-recovery", await ErrorCodeAsync(await edge.PostAsJsonAsync("/api/v1/studio/auth/recover",
            new StudioRecoverRequest("owner", "rcv_wrong", "new owner password 1")), HttpStatusCode.Unauthorized));
        var recovered = await edge.PostAsJsonAsync("/api/v1/studio/auth/recover",
            new StudioRecoverRequest("owner", owner.RecoveryCode, "new owner password 1"));
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        var result = (await recovered.Content.ReadFromJsonAsync<StudioRecoverResult>())!;
        Assert.NotEqual(owner.RecoveryCode, result.RecoveryCode);

        using var stale = Client(factory, StudioToken, owner.SessionToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stale.GetAsync("/api/v1/studio/auth/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await edge.PostAsJsonAsync("/api/v1/studio/auth/recover",
            new StudioRecoverRequest("owner", owner.RecoveryCode, "another password 1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await edge.PostAsJsonAsync("/api/v1/studio/auth/login",
            new StudioLoginRequest("owner", OwnerPassword))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await edge.PostAsJsonAsync("/api/v1/studio/auth/login",
            new StudioLoginRequest("owner", "new owner password 1", loginFactorCode))).StatusCode);
    }
}

public sealed class ContributorIdentityTests : IdentityBootstrapTestBase
{
    [Fact]
    public async Task Contributor_invite_is_single_use_scoped_and_expires()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
        await using var factory = new IdentityFactory(temp.Path, OwnerCode, clock);
        using var edge = Client(factory, StudioToken);
        var owner = await BootstrapOwnerAsync(edge, factory);
        using var ownerClient = Client(factory, StudioToken, owner.SessionToken);
        var workspace = (await (await ownerClient.PostAsJsonAsync("/api/v1/workspaces",
            new CreateWorkspaceRequest("Main"))).Content.ReadFromJsonAsync<WorkspaceDto>())!;
        await ownerClient.PostAsJsonAsync("/api/v1/projects",
            new CreateProjectRequest(workspace.WorkspaceId, "Assigned", "ASS", "prj-assigned"));
        await ownerClient.PostAsJsonAsync("/api/v1/projects",
            new CreateProjectRequest(workspace.WorkspaceId, "Foreign", "FOR", "prj-foreign"));

        var invitedResponse = await ownerClient.PostAsJsonAsync("/api/v1/studio/auth/invitations",
            new StudioInviteUserRequest("product", StudioUserRoles.Contributor, ["prj-assigned"]));
        Assert.Equal(HttpStatusCode.Created, invitedResponse.StatusCode);
        var invited = (await invitedResponse.Content.ReadFromJsonAsync<StudioInviteResult>())!;
        var token = new Uri("https://studio.example" + invited.SignInLink).Query.Split('=', 2)[1];
        var preview = (await (await edge.GetAsync("/api/v1/studio/auth/invite/preview?token=" + Uri.EscapeDataString(token)))
            .Content.ReadFromJsonAsync<StudioInvitationPreview>())!;
        Assert.Equal("product", preview.Username);
        Assert.Equal("owner", preview.Inviter);
        Assert.Equal("Product", preview.Role);
        Assert.Equal(["Assigned"], preview.Projects);
        Assert.False(preview.SecondFactorRequired);
        Assert.Equal(HttpStatusCode.Unauthorized, (await edge.GetAsync(
            "/api/v1/studio/auth/invite/preview?token=" + Uri.EscapeDataString(token + "x"))).StatusCode);
        var accept = await edge.PostAsJsonAsync("/api/v1/studio/auth/invite/accept",
            new StudioAcceptInvitationRequest(token, "product password long enough"));
        Assert.Equal(HttpStatusCode.OK, accept.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await edge.GetAsync(
            "/api/v1/studio/auth/invite/preview?token=" + Uri.EscapeDataString(token))).StatusCode);
        var session = (await accept.Content.ReadFromJsonAsync<StudioAuthSessionDto>())!;
        Assert.Equal(StudioUserRoles.Contributor, session.Status.User!.Role);
        Assert.Equal(HttpStatusCode.Unauthorized, (await edge.PostAsJsonAsync("/api/v1/studio/auth/invite/accept",
            new StudioAcceptInvitationRequest(token, "another password long enough"))).StatusCode);

        using var product = Client(factory, StudioToken, session.SessionToken);
        Assert.Single((await (await product.GetAsync("/api/v1/projects")).Content.ReadFromJsonAsync<ProjectDto[]>())!);
        Assert.Equal(HttpStatusCode.Forbidden, (await product.GetAsync("/api/v1/projects/prj-foreign/tasks")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await product.GetAsync("/api/v1/projects/prj-assigned/placement")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await product.GetAsync("/api/v1/projects/prj-assigned/board")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await product.GetAsync("/api/v1/projects/prj-assigned/board/changes")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await product.GetAsync("/api/v1/projects/prj-foreign/board")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await product.PutAsJsonAsync("/api/v1/projects/prj-assigned/board/workspace-import",
            new BoardWorkspaceImportRequest(1, [], []))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await product.PostAsJsonAsync(
            "/api/v1/studio/runner/project:prj-assigned/orchestrator-chat",
            new StudioOrchestratorChatMessageRequest("Please review the preview."))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await product.PostAsJsonAsync(
            "/api/v1/studio/runner/project:prj-foreign/orchestrator-chat",
            new StudioOrchestratorChatMessageRequest("This project is private."))).StatusCode);
        product.DefaultRequestHeaders.Add("X-Actor-Id", "forged-owner");
        var createdResponse = await product.PostAsJsonAsync("/api/v1/projects/prj-assigned/tasks",
            new CreateTaskRequest("A product wish"));
        Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
        var createdTask = (await createdResponse.Content.ReadFromJsonAsync<TaskDto>())!;
        Assert.Equal(HttpStatusCode.Forbidden, (await product.GetAsync(
            $"/api/v1/projects/prj-assigned/tasks/{createdTask.TaskId}/agent-work-detail")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await product.GetAsync(
            $"/api/v1/projects/prj-assigned/tasks/{createdTask.TaskId}/history")).StatusCode);
        foreach (var segment in new[]
                 {
                     "HiStOrY", "AgEnT-WoRk-DeTaIl", "OuTpUt", "LoGs", "RaW-LoGs",
                     "session-events", "Session-Events", "SESSION-EVENTS"
                 })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await product.GetAsync(
                $"/api/v1/projects/prj-assigned/tasks/{createdTask.TaskId}/{segment}")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await product.GetAsync(
            $"/api/v1/projects/prj-assigned/tasks/{createdTask.TaskId}/results/LoGs/raw.txt")).StatusCode);
        var history = (await (await ownerClient.GetAsync($"/api/v1/projects/prj-assigned/tasks/{createdTask.TaskId}/history"))
            .Content.ReadFromJsonAsync<TaskHistoryDto>())!;
        Assert.Contains(history.Audit, row => row.Action == "task.created" && row.ActorId == invited.User.UserId);
        Assert.Equal(HttpStatusCode.Forbidden, (await product.PutAsJsonAsync(
            $"/api/v1/projects/prj-assigned/tasks/{createdTask.TaskId}",
            new { title = "A product wish", state = StudioTaskLanes.Ready,
                expectedVersion = createdTask.Version, mechanicalDelta = new { reason = "run control" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await product.PostAsJsonAsync(
            $"/api/v1/projects/prj-assigned/tasks/{createdTask.TaskId}/preview-comments",
            new StudioPreviewCommentRequest("preview-1", "Please enlarge the heading."))).StatusCode);
        var commentedHistory = (await (await ownerClient.GetAsync($"/api/v1/projects/prj-assigned/tasks/{createdTask.TaskId}/history"))
            .Content.ReadFromJsonAsync<TaskHistoryDto>())!;
        Assert.Contains(commentedHistory.Audit, row => row.Action == "task.preview-commented"
            && row.ActorId == invited.User.UserId && row.DetailJson.Contains("preview-1", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Forbidden, (await product.PutAsJsonAsync(
            $"/api/v1/projects/prj-assigned/tasks/{createdTask.TaskId}/release",
            new SetTaskReleaseRequest("approved", 0))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ownerClient.PutAsJsonAsync(
            $"/api/v1/studio/auth/users/{invited.User.UserId}/projects/prj-assigned/production-approval",
            new StudioProductionApprovalRequest(true))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await product.PutAsJsonAsync(
            $"/api/v1/projects/prj-assigned/tasks/{createdTask.TaskId}/release",
            new SetTaskReleaseRequest("approved", 0))).StatusCode);
        var releasedHistory = (await (await ownerClient.GetAsync($"/api/v1/projects/prj-assigned/tasks/{createdTask.TaskId}/history"))
            .Content.ReadFromJsonAsync<TaskHistoryDto>())!;
        Assert.Contains(releasedHistory.Audit, row => row.Action == "task.release-set" && row.ActorId == invited.User.UserId);
        Assert.Equal(HttpStatusCode.OK, (await ownerClient.PutAsJsonAsync(
            $"/api/v1/studio/auth/users/{invited.User.UserId}/projects/prj-assigned/production-approval",
            new StudioProductionApprovalRequest(false))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await product.PutAsJsonAsync(
            $"/api/v1/projects/prj-assigned/tasks/{createdTask.TaskId}/release",
            new SetTaskReleaseRequest("approved", 1))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await product.PostAsJsonAsync("/api/v1/projects/prj-foreign/tasks",
            new CreateTaskRequest("Forbidden wish"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await product.GetAsync("/api/v1/management/credential-view")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await product.PostAsJsonAsync("/api/v1/studio/auth/invitations",
            new StudioInviteUserRequest("second", StudioUserRoles.Contributor, ["prj-assigned"]))).StatusCode);

        var expiring = (await (await ownerClient.PostAsJsonAsync("/api/v1/studio/auth/invitations",
            new StudioInviteUserRequest("later", StudioUserRoles.Contributor, ["prj-assigned"])))
            .Content.ReadFromJsonAsync<StudioInviteResult>())!;
        clock.Advance(TimeSpan.FromHours(25));
        var expiredToken = new Uri("https://studio.example" + expiring.SignInLink).Query.Split('=', 2)[1];
        Assert.Equal(HttpStatusCode.Unauthorized, (await edge.PostAsJsonAsync("/api/v1/studio/auth/invite/accept",
            new StudioAcceptInvitationRequest(expiredToken, "later password long enough"))).StatusCode);
    }
}

public sealed class ProductTaskIdentityTests : IdentityBootstrapTestBase
{
    [Fact]
    public async Task Product_moves_bind_one_target_lane_and_deny_duplicate_case_variant_or_malformed_keys()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero));
        await using var factory = new IdentityFactory(temp.Path, OwnerCode, clock);
        using var session = await SignInProductAsync(factory);
        Assert.Equal(HttpStatusCode.OK, (await session.Product.GetAsync("/api/v1/studio/auth/sessions")).StatusCode);
        var wish = await CreateTaskAsync(session.Product, """{"title":"A product wish"}""");

        foreach (var (method, route) in new[] { (HttpMethod.Post, "move"), (HttpMethod.Put, "state") })
        {
            foreach (var body in new[]
                     {
                         """{"targetState":"0-backlog","TargetState":"5-human-review"}""",
                         """{"TargetState":"2-ready","targetState":"6-completed"}""",
                         """{"targetState":"2-ready","targetState":"5-human-review"}""",
                         """{"TARGETSTATE":"5-human-review"}""",
                         """{"targetState":"3-progress"}""",
                         """{"targetState":"0-backlog",""",
                     })
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await SendJsonAsync(
                    session.Product, method, $"{ProductTasksPath}/{wish.TaskId}/{route}", body)).StatusCode);
            }
            Assert.Equal(StudioTaskLanes.Backlog, (await ReadTaskAsync(session.Owner, wish.TaskId)).State);
        }
        Assert.Equal(HttpStatusCode.OK, (await SendJsonAsync(session.Product, HttpMethod.Post,
            $"{ProductTasksPath}/{wish.TaskId}/move", """{"TargetState":"2-ready"}""")).StatusCode);
        Assert.Equal(StudioTaskLanes.Ready, (await ReadTaskAsync(session.Owner, wish.TaskId)).State);
        // The binder rejects case-variant duplicates for every caller, not only Product.
        Assert.Equal(HttpStatusCode.BadRequest, (await SendJsonAsync(session.Owner, HttpMethod.Post,
            $"{ProductTasksPath}/{wish.TaskId}/move", """{"targetState":"0-backlog","TargetState":"5-human-review"}""")).StatusCode);
        Assert.Equal(StudioTaskLanes.Ready, (await ReadTaskAsync(session.Owner, wish.TaskId)).State);

        var delivery = await CreateTaskAsync(session.Owner, """{"title":"A delivery"}""");
        Assert.Equal(HttpStatusCode.OK, (await SendJsonAsync(session.Owner, HttpMethod.Post,
            $"{ProductTasksPath}/{delivery.TaskId}/move", """{"targetState":"5-human-review"}""")).StatusCode);
        foreach (var body in new[]
                 {
                     """{"targetState":"6-completed","TargetState":"7-archive"}""",
                     """{"TargetState":"6-completed","targetState":"0-backlog"}""",
                     """{"targetState":"0-backlog"}""",
                 })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendJsonAsync(session.Product, HttpMethod.Put,
                $"{ProductTasksPath}/{delivery.TaskId}/state", body)).StatusCode);
        }
        Assert.Equal(StudioTaskLanes.HumanReview, (await ReadTaskAsync(session.Owner, delivery.TaskId)).State);
        Assert.Equal(HttpStatusCode.OK, (await SendJsonAsync(session.Product, HttpMethod.Put,
            $"{ProductTasksPath}/{delivery.TaskId}/state", """{"targetState":"6-completed"}""")).StatusCode);
        Assert.Equal(StudioTaskLanes.Completed, (await ReadTaskAsync(session.Owner, delivery.TaskId)).State);
    }

    [Fact]
    public async Task Product_create_and_update_bind_one_lane_and_no_mechanical_delta()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero));
        await using var factory = new IdentityFactory(temp.Path, OwnerCode, clock);
        using var session = await SignInProductAsync(factory);

        foreach (var body in new[]
                 {
                     """{"title":"Wish","state":"0-backlog","State":"5-human-review"}""",
                     """{"title":"Wish","State":"2-ready","state":"6-completed"}""",
                     """{"title":"Wish","STATE":"5-human-review"}""",
                     """{"title":"Wish","state":null}""",
                     """{"title":"Wish",""",
                 })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendJsonAsync(
                session.Product, HttpMethod.Post, ProductTasksPath, body)).StatusCode);
        }
        Assert.Empty((await session.Owner.GetFromJsonAsync<TaskDto[]>(ProductTasksPath))!);

        var wish = await CreateTaskAsync(session.Product, """{"Title":"Wish","STATE":"2-ready"}""");
        Assert.Equal(StudioTaskLanes.Ready, wish.State);
        foreach (var body in new[]
                 {
                     $$"""{"title":"Renamed","state":"0-backlog","State":"5-human-review","expectedVersion":{{wish.Version}}}""",
                     $$"""{"title":"Renamed","STATE":"6-completed","expectedVersion":{{wish.Version}}}""",
                     $$"""{"title":"Renamed","state":"2-ready","mechanicalDelta":null,"MechanicalDelta":{"reason":"run control"},"expectedVersion":{{wish.Version}}}""",
                     $$"""{"title":"Renamed","state":"2-ready","MECHANICALDELTA":{"reason":"run control"},"expectedVersion":{{wish.Version}}}""",
                     """{"title":"Renamed","expectedVersion":""",
                 })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendJsonAsync(
                session.Product, HttpMethod.Put, $"{ProductTasksPath}/{wish.TaskId}", body)).StatusCode);
        }
        var unchanged = await ReadTaskAsync(session.Owner, wish.TaskId);
        Assert.Equal((wish.Version, "Wish", StudioTaskLanes.Ready), (unchanged.Version, unchanged.Title, unchanged.State));

        Assert.Equal(HttpStatusCode.OK, (await SendJsonAsync(session.Product, HttpMethod.Put, $"{ProductTasksPath}/{wish.TaskId}",
            $$"""{"Title":"Renamed","State":"0-backlog","ExpectedVersion":{{wish.Version}}}""")).StatusCode);
        var renamed = await ReadTaskAsync(session.Owner, wish.TaskId);
        Assert.Equal(("Renamed", StudioTaskLanes.Backlog), (renamed.Title, renamed.State));
    }

    [Fact]
    public async Task Product_result_reads_serve_screenshots_reports_and_markdown_but_not_raw_output()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero));
        await using var factory = new IdentityFactory(temp.Path, OwnerCode, clock);
        using var session = await SignInProductAsync(factory);
        var task = await CreateTaskAsync(session.Owner, """{"title":"A delivery","state":"2-ready"}""");
        const string runnerId = "host-product-results";
        using var edge = Client(factory, StudioToken);
        var installationId = (await edge.GetFromJsonAsync<InstallationIdentityDto>("/api/v1/installation"))!.InstallationId;
        var enrolment = await EnrolAsync(factory, session.Owner, "runner:" + runnerId, runnerId, hostId: "host-" + runnerId);
        using var anonymous = Client(factory, credential: null);
        var exchanged = await anonymous.PostAsJsonAsync("/api/v1/enrolments/exchange",
            new ExchangeEnrolmentRequest(enrolment.EnrolmentCode, installationId));
        using var engine = Client(factory, (await exchanged.Content.ReadFromJsonAsync<ExchangedEnrolment>())!.Issued.Credential);
        (await engine.PutAsJsonAsync($"/api/v1/runners/{runnerId}", new RegisterRunnerRequest(
            "runner", "host-" + runnerId, "instance-" + runnerId, "1.0.0", TaskServerProtocol.Current,
            [ReviewCapabilities.CodingExecutor]))).EnsureSuccessStatusCode();
        // SM-9: an authenticated host claims only for the projects its policy names.
        await factory.Services.GetRequiredService<TaskServerStore>().UpdateHostProjectPolicyAsync(
            "host-" + runnerId, new UpdateHostProjectPolicyRequest(true, [], 0), "owner", default);
        var claimed = await engine.PostAsJsonAsync($"/api/v1/runners/{runnerId}/claims",
            new ClaimRequest(runnerId, "instance-" + runnerId));
        var claim = (await claimed.Content.ReadFromJsonAsync<ClaimResponse>())!;
        Assert.Equal("claimed", claim.Status);
        var artifacts = new (string Name, string MediaType)[]
        {
            ("results/report.html", "text/html"), ("results/notes.md", "text/markdown"),
            ("results/screens/final.png", "image/png"), ("results/run.log", "text/plain"),
            ("results/tests.trx", "application/xml"), ("results/events.jsonl", "application/x-ndjson"),
            ("results/bundle.png/raw.log", "text/plain"),
        };
        foreach (var (name, mediaType) in artifacts)
        {
            var content = Encoding.UTF8.GetBytes("content of " + name);
            (await engine.PostAsJsonAsync($"/api/v1/runs/{claim.Run!.RunId}/artifacts", new ArtifactIngestRequest(
                "artifact-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..12].ToLowerInvariant(),
                name, mediaType, Convert.ToBase64String(content),
                Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(),
                "idem-" + name, claim.Lease!.Fence))).EnsureSuccessStatusCode();
        }

        foreach (var path in new[] { "report.html", "notes.md", "screens/final.png" })
        {
            var response = await session.Product.GetAsync($"{ProductTasksPath}/{task.TaskId}/results/{path}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("content of results/" + path, await response.Content.ReadAsStringAsync());
        }
        foreach (var path in new[] { "run.log", "RUN.LOG", "tests.trx", "events.jsonl", "bundle.png", "screens" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await session.Product.GetAsync(
                $"{ProductTasksPath}/{task.TaskId}/results/{path}")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await session.Product.GetAsync(
            $"{ProductTasksPath}/{task.TaskId}/RESULTS/run.log")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await session.Owner.GetAsync(
            $"{ProductTasksPath}/{task.TaskId}/results/run.log")).StatusCode);
    }
}

public sealed class RepositoryIdentityTests : IdentityBootstrapTestBase
{
    [Fact]
    public async Task Invalid_runner_rolls_back_the_entire_registration()
    {
        using var temp = new TempDirectory();
        await using var factory = new IdentityFactory(temp.Path, OwnerCode);
        using var edge = Client(factory, StudioToken);
        var owner = await BootstrapOwnerAsync(edge, factory);
        using var client = Client(factory, StudioToken, owner.SessionToken);
        var workspace = await (await client.PostAsJsonAsync("/api/v1/workspaces",
            new CreateWorkspaceRequest("Workspace"))).Content.ReadFromJsonAsync<WorkspaceDto>();
        var request = new
        {
            projectId = "demo", workspaceId = workspace!.WorkspaceId, name = "Demo", taskKeyPrefix = "DEM",
            repositoryUrl = "https://example.org/demo.git", integrationRef = "main", pinnedRunnerId = "unknown"
        };
        var rejected = await client.PostAsJsonAsync("/api/v1/projects/registrations", request);
        Assert.Equal("invalid-request", await ErrorCodeAsync(rejected, HttpStatusCode.BadRequest));
        Assert.Empty((await client.GetFromJsonAsync<List<ProjectDto>>("/api/v1/projects"))!);
    }

    [Fact]
    public async Task Project_registration_owns_one_canonical_repository_and_a_fallback_probe_never_admits_it()
    {
        using var temp = new TempDirectory();
        await using var factory = new IdentityFactory(temp.Path, OwnerCode);
        using var edge = Client(factory, StudioToken);
        var owner = await BootstrapOwnerAsync(edge, factory);
        using var ownerClient = Client(factory, StudioToken, owner.SessionToken);
        var workspace = await (await ownerClient.PostAsJsonAsync("/api/v1/workspaces",
            new CreateWorkspaceRequest("Main"))).Content.ReadFromJsonAsync<WorkspaceDto>();

        Assert.Equal("invalid-request", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync("/api/v1/projects/registrations",
            Registration("prj-alpha", "https://bot:ghp_secret@github.com/org/alpha.git", workspace!.WorkspaceId)),
            HttpStatusCode.BadRequest));

        var created = await ownerClient.PostAsJsonAsync("/api/v1/projects/registrations",
            Registration("prj-alpha", "https://GitHub.com/org/alpha.git/", workspace.WorkspaceId));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var registration = (await created.Content.ReadFromJsonAsync<ProjectRepositoryDto>())!;
        Assert.Equal("https://github.com/org/alpha.git", registration.RepositoryUrl);
        Assert.Equal(RepositoryIdentityContract.FromUrl(registration.RepositoryUrl), registration.RepositoryId);

        var repeats = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
            ownerClient.PostAsJsonAsync("/api/v1/projects/registrations",
                Registration("prj-concurrent", "https://github.com/org/concurrent.git", workspace.WorkspaceId,
                    prefix: "CON"))));
        Assert.Single(repeats, response => response.StatusCode == HttpStatusCode.Created);
        Assert.Equal(15, repeats.Count(response => response.StatusCode == HttpStatusCode.OK));
        foreach (var response in repeats) response.Dispose();

        Assert.Equal(HttpStatusCode.OK, (await ownerClient.PostAsJsonAsync("/api/v1/projects/registrations",
            Registration("prj-alpha", "https://github.com/org/alpha.git", workspace.WorkspaceId))).StatusCode);
        var otherWorkspace = await (await ownerClient.PostAsJsonAsync("/api/v1/workspaces",
            new CreateWorkspaceRequest("Other"))).Content.ReadFromJsonAsync<WorkspaceDto>();
        var existingProject = await ownerClient.PostAsJsonAsync("/api/v1/projects",
            new CreateProjectRequest(workspace.WorkspaceId, "Existing", "EXIST", "prj-existing"));
        Assert.Equal(HttpStatusCode.Created, existingProject.StatusCode);
        var firstRegistration = Registration("prj-existing", "https://github.com/org/existing.git",
            workspace.WorkspaceId, prefix: "EXIST") with { Name = "Existing" };
        foreach (var changedProject in new[]
                 {
                     firstRegistration with { WorkspaceId = otherWorkspace!.WorkspaceId },
                     firstRegistration with { Name = "Changed name" },
                     firstRegistration with { TaskKeyPrefix = "CHANGED" }
                 })
        {
            Assert.Equal("project-repository-registered", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync(
                "/api/v1/projects/registrations", changedProject), HttpStatusCode.Conflict));
            Assert.Equal(HttpStatusCode.NotFound,
                (await ownerClient.GetAsync("/api/v1/projects/prj-existing/repository")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Created,
            (await ownerClient.PostAsJsonAsync("/api/v1/projects/registrations", firstRegistration)).StatusCode);
        var identicalRepository = Registration("prj-alpha", "https://github.com/org/alpha.git", workspace.WorkspaceId);
        foreach (var changedProject in new[]
                 {
                     identicalRepository with { WorkspaceId = otherWorkspace!.WorkspaceId },
                     identicalRepository with { Name = "Changed name" },
                     identicalRepository with { TaskKeyPrefix = "CHANGED" }
                 })
            Assert.Equal("project-repository-registered", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync(
                "/api/v1/projects/registrations", changedProject), HttpStatusCode.Conflict));
        Assert.Equal("project-repository-registered", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync(
            "/api/v1/projects/registrations",
            Registration("prj-alpha", "https://github.com/org/alpha.git", workspace.WorkspaceId, integrationRef: "main")),
            HttpStatusCode.Conflict));
        Assert.Equal("repository-owned-by-other-project", await ErrorCodeAsync(await ownerClient.PostAsJsonAsync(
            "/api/v1/projects/registrations",
            Registration("prj-beta", "git@github.com:org/alpha.git".Replace("git@github.com:", "https://github.com/"),
                workspace.WorkspaceId, prefix: "BETA")),
            HttpStatusCode.Conflict));
        Assert.DoesNotContain((await ownerClient.GetFromJsonAsync<List<ProjectDto>>("/api/v1/projects"))!,
            project => project.ProjectId == "prj-beta");
        Assert.Contains((await ownerClient.GetFromJsonAsync<List<ProjectDto>>("/api/v1/projects"))!,
            project => project.ProjectId == "prj-alpha");

        var enrolment = await EnrolAsync(factory, ownerClient, "runner:probe-host", "probe-host");
        var installationId = enrolment.InstallationId;
        var runner = (await (await Client(factory, null).PostAsJsonAsync("/api/v1/enrolments/exchange",
            new ExchangeEnrolmentRequest(enrolment.EnrolmentCode, installationId))).Content.ReadFromJsonAsync<ExchangedEnrolment>())!;
        using var runnerClient = Client(factory, runner.Issued.Credential);

        // The registered origin is broken; the runner's fallback remote passes. Not admitted.
        var fallback = await (await runnerClient.PostAsJsonAsync("/api/v1/runners/probe-host/project-probes/prj-alpha",
            new ProjectRepositoryProbeRequest("https://github.com/org/fallback.git", null, true, true, true,
                "fallback https://bot:tok@github.com/org/fallback.git ok")))
            .Content.ReadFromJsonAsync<ProjectRepositoryProbeDto>();
        Assert.False(fallback!.Admitted);
        Assert.Equal(ProjectRepositoryProbeVerdicts.FallbackRemoteOnly, fallback.Verdict);
        Assert.DoesNotContain("tok@", fallback.Detail, StringComparison.Ordinal);

        var pushDenied = await (await runnerClient.PostAsJsonAsync("/api/v1/runners/probe-host/project-probes/prj-alpha",
            new ProjectRepositoryProbeRequest("https://github.com/org/alpha.git", "https://github.com/org/alpha.git", true, false, false)))
            .Content.ReadFromJsonAsync<ProjectRepositoryProbeDto>();
        Assert.Equal(ProjectRepositoryProbeVerdicts.PushFailed, pushDenied!.Verdict);

        var admitted = await (await runnerClient.PostAsJsonAsync("/api/v1/runners/probe-host/project-probes/prj-alpha",
            new ProjectRepositoryProbeRequest("https://github.com/org/alpha.git", "https://github.com/org/alpha.git", true, true, false)))
            .Content.ReadFromJsonAsync<ProjectRepositoryProbeDto>();
        Assert.True(admitted!.Admitted);

        // A runner may report only for its own identity.
        Assert.Equal(HttpStatusCode.Forbidden, (await runnerClient.PostAsJsonAsync(
            "/api/v1/runners/other-host/project-probes/prj-alpha",
            new ProjectRepositoryProbeRequest("https://github.com/org/alpha.git", null, true, true, false))).StatusCode);

        var visibility = await ownerClient.PutAsJsonAsync("/api/v1/projects/repository-visibility",
            new SetProjectRepositoryVisibilityRequest("https://GitHub.com/org/alpha.git/", "private"));
        Assert.Equal(HttpStatusCode.OK, visibility.StatusCode);
        var status = await ownerClient.GetFromJsonAsync<ProjectRepositoryStatusDto>("/api/v1/projects/prj-alpha/repository");
        Assert.Equal("private", status!.Registration.RepositoryVisibility);
        Assert.Single(status!.Probes);
        Assert.True(status.Probes[0].Admitted);
    }

    [Fact]
    public async Task Review_origin_read_is_admitted_without_granting_a_coding_claim_or_write_credentials()
    {
        using var temp = new TempDirectory();
        await using var factory = new IdentityFactory(temp.Path, OwnerCode);
        using var edge = Client(factory, StudioToken);
        var owner = await BootstrapOwnerAsync(edge, factory);
        using var ownerClient = Client(factory, StudioToken, owner.SessionToken);
        var workspace = await (await ownerClient.PostAsJsonAsync("/api/v1/workspaces",
            new CreateWorkspaceRequest("Main"))).Content.ReadFromJsonAsync<WorkspaceDto>();
        const string origin = "https://github.com/org/demo.git";
        (await ownerClient.PostAsJsonAsync("/api/v1/projects/registrations",
            Registration("demo", origin, workspace!.WorkspaceId))).EnsureSuccessStatusCode();
        var enrolment = await EnrolAsync(factory, ownerClient, "runner:review", "review", role: RunnerCredentialRoles.Review);
        using var bootstrap = Client(factory, null);
        var exchanged = await (await bootstrap.PostAsJsonAsync("/api/v1/enrolments/exchange",
            new ExchangeEnrolmentRequest(enrolment.EnrolmentCode, enrolment.InstallationId)))
            .Content.ReadFromJsonAsync<ExchangedEnrolment>();
        using var review = Client(factory, exchanged!.Issued.Credential);
        const string route = "/api/v1/runners/review/project-probes/demo";
        var read = new ProjectRepositoryProbeRequest(origin, null, true, false, false);
        foreach (var (probe, verdict) in new[] {
            (read, ProjectRepositoryProbeVerdicts.AdmittedRead),
            (read with { ObservedFetchUrl = origin + "-other" }, ProjectRepositoryProbeVerdicts.OriginMismatch),
            (read with { UsedFallbackRemote = true }, ProjectRepositoryProbeVerdicts.FallbackRemoteOnly),
            (read with { FetchSucceeded = false }, ProjectRepositoryProbeVerdicts.FetchFailed),
        })
        {
            var result = await (await review.PostAsJsonAsync(route, probe)).Content.ReadFromJsonAsync<ProjectRepositoryProbeDto>();
            Assert.Equal(verdict, result!.Verdict);
            Assert.Equal(verdict == ProjectRepositoryProbeVerdicts.AdmittedRead, result.Admitted);
            Assert.Equal(ProjectRepositoryPolicy.ProbeDenied, ProjectRepositoryPolicy.ClaimRefusal(true, result.Verdict));
        }
        var denied = await review.PostAsJsonAsync("/api/v1/runners/review/repository-credentials", new { access = "write" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var error = await denied.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("write-access-denied", error.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Deleting_a_registered_project_releases_its_repository_and_drops_stale_probe_receipts()
    {
        using var temp = new TempDirectory();
        await using var factory = new IdentityFactory(temp.Path, OwnerCode);
        using var edge = Client(factory, StudioToken);
        var owner = await BootstrapOwnerAsync(edge, factory);
        using var ownerClient = Client(factory, StudioToken, owner.SessionToken);
        var workspace = await (await ownerClient.PostAsJsonAsync("/api/v1/workspaces",
            new CreateWorkspaceRequest("Main"))).Content.ReadFromJsonAsync<WorkspaceDto>();
        var registration = Registration("prj-gone", "https://github.com/org/gone.git", workspace!.WorkspaceId, prefix: "GONE");
        Assert.Equal(HttpStatusCode.Created,
            (await ownerClient.PostAsJsonAsync("/api/v1/projects/registrations", registration)).StatusCode);
        var enrolment = await EnrolAsync(factory, ownerClient, "runner:gone-host", "gone-host");
        var runner = (await (await Client(factory, null).PostAsJsonAsync("/api/v1/enrolments/exchange",
            new ExchangeEnrolmentRequest(enrolment.EnrolmentCode, enrolment.InstallationId)))
            .Content.ReadFromJsonAsync<ExchangedEnrolment>())!;
        using var runnerClient = Client(factory, runner.Issued.Credential);
        var admittedProbe = new ProjectRepositoryProbeRequest(
            "https://github.com/org/gone.git", "https://github.com/org/gone.git", true, true, false);
        Assert.Equal(HttpStatusCode.OK, (await runnerClient.PostAsJsonAsync(
            "/api/v1/runners/gone-host/project-probes/prj-gone", admittedProbe)).StatusCode);

        // Before the fix the new foreign keys made this delete fail with a server error.
        Assert.Equal(HttpStatusCode.OK, (await ownerClient.DeleteAsync("/api/v1/studio/projects/prj-gone")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await ownerClient.GetAsync("/api/v1/projects/prj-gone/repository")).StatusCode);
        // A receipt for a project that no longer exists is refused, not half-written.
        Assert.Equal(HttpStatusCode.NotFound, (await runnerClient.PostAsJsonAsync(
            "/api/v1/runners/gone-host/project-probes/prj-gone", admittedProbe)).StatusCode);

        // Re-registering the same id starts unproven: the old admitted receipt cannot admit it.
        Assert.Equal(HttpStatusCode.Created,
            (await ownerClient.PostAsJsonAsync("/api/v1/projects/registrations", registration)).StatusCode);
        var status = await ownerClient.GetFromJsonAsync<ProjectRepositoryStatusDto>("/api/v1/projects/prj-gone/repository");
        Assert.Empty(status!.Probes);
    }
}

public sealed class InstallationManifestIdentityTests : IdentityBootstrapTestBase
{
    [Fact]
    public async Task Loopback_development_store_keeps_first_caller_bootstrap_without_a_code()
    {
        using var temp = new TempDirectory();
        await using var factory = new IdentityFactory(temp.Path, ownerCode: null, authenticated: false);
        using var client = Client(factory, credential: null);
        var response = await client.PostAsJsonAsync("/api/v1/studio/auth/bootstrap",
            new StudioBootstrapRequest("owner", OwnerPassword));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task Owner_manifest_registration_checks_the_key_and_survives_a_task_server_restart()
    {
        const string route = "/api/v1/management/github-app";
        const string origin = "http://127.0.0.1:4011";
        using var temp = new TempDirectory();
        var keyFile = Path.Combine(Directory.CreateDirectory(temp.Path).FullName, "attempt_wrap_key");
        var request = new StartGitHubAppRegistrationRequest(origin, null);
        await using var host = new IdentityFactory(Path.Combine(temp.Path, "store"), OwnerCode);
        WebApplicationFactory<Program> StartServer() => host.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["TaskServer:AttemptCredentialWrappingKeyFile"] = keyFile }));
            builder.ConfigureTestServices(services => services.AddHttpClient("github-app")
                .ConfigurePrimaryHttpMessageHandler(() => new ManifestConversionHandler()));
        });

        string session;
        await using (var server = StartServer())
        {
            using var edge = Client(server, StudioToken);
            session = (await BootstrapOwnerAsync(edge, host)).SessionToken;
            using var owner = Client(server, StudioToken, session);
            await AssertStoreRefusalAsync(owner, "secret-store-unavailable");

            await File.WriteAllTextAsync(keyFile, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            if (!OperatingSystem.IsWindows())
            {
                var records = Directory.CreateDirectory(Path.Combine(temp.Path, "store", "attempt-root-secrets"));
                foreach (var (name, code, guidance) in new[]
                {
                    ("github-app-connection", "root-store-unavailable", "Check Task Server access"),
                    ("github-app-secrets", "secret-store-unavailable", "Restore the missing target"),
                })
                {
                    var link = File.CreateSymbolicLink(Path.Combine(records.FullName, name + ".enc"), "missing-target");
                    await AssertStoreRefusalAsync(owner, code, guidance);
                    link.Delete();
                }
            }
            using var registration = await owner.PostAsJsonAsync(route + "/registration", request);
            registration.EnsureSuccessStatusCode();
            var form = (await registration.Content.ReadFromJsonAsync<GitHubAppRegistrationForm>())!;
            Assert.StartsWith("https://github.com/settings/apps/new?state=", form.ActionUrl);
            using var flow = await owner.PostAsJsonAsync(route + "/flow",
                new AdvanceGitHubAppFlowRequest(origin, form.State, "local-code", null, null));
            flow.EnsureSuccessStatusCode();
            var step = (await flow.Content.ReadFromJsonAsync<GitHubAppFlowStep>())!;
            Assert.True(step.Status.Connected);
            Assert.StartsWith("https://github.com/apps/local-app/installations/new?", step.NextUrl);
        }

        await using var restarted = StartServer();
        using var returningOwner = Client(restarted, StudioToken, session);
        var status = await returningOwner.GetFromJsonAsync<GitHubAppStatus>(route);
        Assert.Equal("local-app", status!.Slug);
        Assert.Null(status.Problem); // Both the connection and its secrets decrypted.
        using var duplicate = await returningOwner.PostAsJsonAsync(route + "/registration", request);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        await File.WriteAllTextAsync(keyFile, "invalid base64");
        await AssertStoreRefusalAsync(returningOwner, "root-store-unavailable");

        async Task AssertStoreRefusalAsync(HttpClient owner, string code, string guidance = "TaskServer:AttemptCredentialWrappingKeyFile")
        {
            using var response = await owner.PostAsJsonAsync(route + "/registration", request);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(code, error.GetProperty("error").GetString());
            Assert.Contains(guidance, error.GetProperty("message").GetString());
            Assert.False(error.TryGetProperty("actionUrl", out _));
            Assert.Null(response.Headers.Location);
        }
    }
}
