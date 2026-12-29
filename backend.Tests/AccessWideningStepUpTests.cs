using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.Tests.Architecture;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5465 on the networked host with a real Owner session: each route that
/// creates or widens access refuses without a second factor and changes
/// nothing, and runs exactly once with one. Taking access away needs none.
/// </summary>
public sealed class AccessWideningStepUpTests(AccessWideningStepUpTests.StudioHost studio) : IClassFixture<AccessWideningStepUpTests.StudioHost>
{
    private const string Password = "correct horse battery staple!";
    private static readonly IReadOnlyList<IamGrantRequest> Viewer = [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject("alpha"))];

    public sealed record Call(HttpMethod Method, string Path, object Body);

    /// <summary>One request per action; the arrangement around it is not under test.</summary>
    private static readonly IReadOnlyDictionary<string, Func<StudioHost, Call>> Widening = new Dictionary<string, Func<StudioHost, Call>>
    {
        [StepUpActions.ApiTokenCreate] = _ => new(HttpMethod.Post, "/api/auth/api-tokens", new { name = "ci", role = "viewer", projects = new[] { "*" } }),
        [StepUpActions.UserCreate] = _ => new(HttpMethod.Post, "/api/auth/users", new { username = "created.user", displayName = "New", role = "viewer", projects = new[] { "alpha" } }),
        [StepUpActions.UserInvite] = _ => new(HttpMethod.Post, "/api/auth/invitations", new { username = "invited.user", displayName = "New", role = "viewer", projects = new[] { "alpha" } }),
        [StepUpActions.UserAccessWiden] = host => new(HttpMethod.Put, $"/api/auth/users/{host.User()}", new { role = "operator", projects = new[] { "alpha" } }),
        ["enable a user"] = host => new(HttpMethod.Put, $"/api/auth/users/{host.User(disabled: true)}", new { disabled = false }),
        [StepUpActions.UserPasswordReset] = host => new(HttpMethod.Post, $"/api/auth/users/{host.User()}/reset-password", new { }),
        [StepUpActions.RunnerEnrollmentCreate] = _ => new(HttpMethod.Post, "/api/auth/runner-enrollments", new { name = "runner" }),
        [StepUpActions.RunnerCredentialIssue] = host => new(HttpMethod.Post, $"/api/auth/runners/{host.Runner()}/credentials", new { }),
        [StepUpActions.RunnerProjectsAdd] = host => new(HttpMethod.Put, $"/api/auth/runners/{host.Runner()}/projects", new { projects = new[] { "*" } }),
        [StepUpActions.RunnerRenewalEnable] = host => new(HttpMethod.Put, $"/api/auth/runners/{host.Runner(renewal: false)}/renewal", new { enabled = true }),
        [StepUpActions.GroupMembersAdd] = host => new(HttpMethod.Put, $"/api/auth/iam/groups/{host.Group()}", new { members = new[] { host.User() } }),
        [StepUpActions.RoleBindingAdd] = host => new(HttpMethod.Post, "/api/auth/iam/bindings", new { principalKind = "user", principalId = host.User(), role = "admin", scope = new { kind = "workspace" } }),
        [StepUpActions.ServiceAccountCreate] = _ => new(HttpMethod.Post, "/api/auth/iam/service-accounts", new { name = "with role", bindings = new[] { new { role = "viewer", scope = new { kind = "workspace" } } } }),
        [StepUpActions.ServiceAccountTokenCreate] = host => new(HttpMethod.Post, $"/api/auth/iam/service-accounts/{host.Account()}/tokens", new { name = "ci" }),
        [StepUpActions.OperatorAgentCreate] = _ => new(HttpMethod.Post, "/api/auth/iam/operator-agents", new { name = "with role", bindings = new[] { new { role = "viewer", scope = new { kind = "workspace" } } } }),
        [StepUpActions.OperatorSessionStart] = host => new(HttpMethod.Post, $"/api/auth/iam/operator-agents/{host.Agent()}/sessions", new { name = "night" }),
        [StepUpActions.OperatorSessionRenew] = host =>
        {
            var (agent, session) = host.Session();
            return new(HttpMethod.Post, $"/api/auth/iam/operator-agents/{agent}/sessions/{session}/renew", new { lifetimeHours = 8 });
        },
        ["management " + StepUpActions.RunnerEnrollmentCreate] = _ => Command("runner-enrollment-create", null, "managed"),
        ["management " + StepUpActions.RunnerCredentialIssue] = host => Command("runner-credential-rotate", host.Runner(), null),
    };

    internal static Call ProtectedCall(string action, StudioHost host) => Widening[action](host);

    public static TheoryData<string> WideningCases() => new(Widening.Keys);

    [Theory]
    [MemberData(nameof(WideningCases))]
    public async Task Widening_access_needs_one_second_factor_and_uses_it_up(string name)
    {
        var call = Widening[name](studio);
        var action = name == "enable a user" ? StepUpActions.UserAccessWiden : name.Replace("management ", "");
        var before = studio.Access();

        using (var refused = await studio.SendAsync(call))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("step-up-required", await ErrorAsync(refused));
        }
        Assert.Equal(before, studio.Access());

        await studio.ConfirmAsync(action, call);
        using (var admitted = await studio.SendAsync(call))
            Assert.True(admitted.IsSuccessStatusCode, await admitted.Content.ReadAsStringAsync());
        var after = studio.Access();
        Assert.NotEqual(before, after);

        // The confirmation is spent: the same request changes nothing more.
        using (await studio.SendAsync(call)) Assert.Equal(after, studio.Access());
    }

    [Fact]
    public void Every_widening_route_of_the_inventory_is_sent()
        => Assert.Equal(
            AccessRouteStepUpGuardTests.Inventory.Values.Where(mark => mark.Effect == AccessRouteStepUpGuardTests.Effect.Widens)
                .Select(mark => mark.Action!).Except(ConfirmedElsewhere).Distinct().Order(StringComparer.Ordinal),
            Widening.Keys.Where(StepUpActions.All.Contains).Order(StringComparer.Ordinal));

    /// <summary>Actions that needed a second factor before this rule and have tests of their own.</summary>
    private static readonly string[] ConfirmedElsewhere =
    [
        StepUpActions.DeviceMark, StepUpActions.HostEnrollmentApprove, StepUpActions.StandingGrantIssue, StepUpActions.StandingGrantRenew, StepUpActions.OperatorSignInConfirm,
        StepUpActions.OperatorBatchDecide, StepUpActions.OperatorApprovalDecide, StepUpActions.SessionLimitsChange,
        StepUpActions.AgentLifetimeLimitChange, StepUpActions.OperatorClassRearm, StepUpActions.ConfirmationLevelChange,
        StepUpActions.BreakGlassCredentialIssue, StepUpActions.BreakGlassWindowOpen, StepUpActions.AuthenticatorAdd, StepUpActions.PasskeyAdd,
    ];

    [Fact]
    public async Task A_confirmation_for_other_content_creates_nothing()
    {
        await studio.ConfirmAsync(StepUpActions.ApiTokenCreate, new(HttpMethod.Post, "/api/auth/api-tokens", new { name = "reader", role = "viewer", projects = new[] { "alpha" } }));
        var before = studio.Access();
        using var refused = await studio.SendAsync(new(HttpMethod.Post, "/api/auth/api-tokens", new { name = "reader", role = "operator", projects = new[] { "*" } }));
        Assert.Equal("step-up-other-action", await ErrorAsync(refused));
        Assert.Equal(before, studio.Access());
    }

    [Fact]
    public async Task A_refused_management_command_runs_with_its_own_key_once_it_is_confirmed()
    {
        var call = Command("runner-enrollment-create", null, "same-key");
        using (var refused = await studio.SendAsync(call)) Assert.Equal("step-up-required", await ErrorAsync(refused));
        await studio.ConfirmAsync(StepUpActions.RunnerEnrollmentCreate, call);
        using var first = await studio.SendAsync(call);
        var created = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.StartsWith("enr.", created.GetProperty("detail").GetProperty("enrollmentCode").GetString(), StringComparison.Ordinal);
        // A repeat answers from the audit, as before, and shows no code again.
        using var repeat = await studio.SendAsync(call);
        Assert.Equal(created.GetProperty("commandId").GetString(), (await repeat.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("commandId").GetString());
    }

    [Fact]
    public async Task Taking_access_away_needs_no_second_factor()
    {
        var store = studio.Store;
        var owner = studio.OwnerId;
        var user = studio.User();
        var token = store.CreateApiToken(new CreateApiTokenRequest("revoked", StudioRoles.Viewer, ["alpha"], null), owner).Token.Id;
        var binding = store.AddBinding(new IamBindingRequest(IamPrincipalKind.User, user, IamRoles.Developer, IamScope.ForProject("alpha")), owner).Id;
        var account = studio.Account();
        var accountToken = store.CreateServiceAccountToken(account, new CreateServiceAccountTokenRequest("ci", null), owner).Token.Id;
        var group = studio.Group(user);
        var runner = studio.Runner(projects: ["*"]);
        var credential = store.RotateRunner(runner, new RunnerRotateRequest(null, null)).Credential.Id;
        var enrollment = store.CreateEnrollment(new RunnerEnrollmentRequest("unused", null, null, null)).Enrollment.Id;
        var (agent, session) = studio.Session();
        var admin = store.InviteUser(new InviteUserRequest("admin." + Guid.NewGuid().ToString("N")[..8], null, StudioRoles.Operator, ["*"]), owner).User.Id;

        Call[] calls =
        [
            new(HttpMethod.Delete, $"/api/auth/api-tokens/{token}", new { }),
            new(HttpMethod.Delete, $"/api/auth/iam/bindings/{binding}", new { }),
            new(HttpMethod.Delete, $"/api/auth/iam/service-accounts/{account}/tokens/{accountToken}", new { }),
            new(HttpMethod.Delete, $"/api/auth/iam/service-accounts/{account}", new { }),
            new(HttpMethod.Put, $"/api/auth/iam/groups/{group}", new { members = Array.Empty<string>() }),
            new(HttpMethod.Delete, $"/api/auth/iam/groups/{group}", new { }),
            new(HttpMethod.Put, $"/api/auth/users/{admin}", new { role = "viewer", projects = new[] { "alpha" } }),
            new(HttpMethod.Put, $"/api/auth/users/{user}", new { disabled = true }),
            new(HttpMethod.Put, $"/api/auth/runners/{runner}/projects", new { projects = Array.Empty<string>() }),
            new(HttpMethod.Put, $"/api/auth/runners/{runner}/renewal", new { enabled = false }),
            new(HttpMethod.Delete, $"/api/auth/runners/{runner}/credentials/{credential}", new { }),
            new(HttpMethod.Delete, $"/api/auth/runners/{runner}", new { }),
            new(HttpMethod.Delete, $"/api/auth/runner-enrollments/{enrollment}", new { }),
            new(HttpMethod.Delete, $"/api/auth/iam/operator-agents/{agent}/sessions/{session}", new { }),
            new(HttpMethod.Delete, $"/api/auth/iam/operator-agents/{agent}", new { }),
        ];
        foreach (var call in calls)
        {
            var before = studio.Access();
            using var response = await studio.SendAsync(call);
            Assert.True(response.IsSuccessStatusCode, $"{call.Method} {call.Path}: {await response.Content.ReadAsStringAsync()}");
            Assert.NotEqual(before, studio.Access());
        }
    }

    [Fact]
    public async Task The_kill_switch_needs_no_second_factor()
    {
        using var host = new StudioHost();
        await host.InitializeAsync();
        var (agent, session) = host.Session();
        using var killed = await host.SendAsync(new(HttpMethod.Post, "/api/auth/iam/operator-kill-switch/end-all", new { reason = "Emergency" }));
        Assert.True(killed.IsSuccessStatusCode, await killed.Content.ReadAsStringAsync());
        Assert.NotNull(host.Store.ListOperatorAgents().Single(candidate => candidate.Id == agent).Sessions!.Single(candidate => candidate.Id == session).RevokedAt);
    }

    [Fact]
    public async Task What_grants_nothing_needs_no_second_factor()
    {
        var user = studio.User();
        Call[] calls =
        [
            new(HttpMethod.Put, $"/api/auth/users/{user}", new { displayName = "Renamed" }),
            new(HttpMethod.Post, "/api/auth/iam/groups", new { name = "no role yet", members = new[] { user } }),
            new(HttpMethod.Post, "/api/auth/iam/service-accounts", new { name = "no role yet" }),
            new(HttpMethod.Post, "/api/auth/iam/operator-agents", new { name = "no role yet" }),
        ];
        foreach (var call in calls)
        {
            using var response = await studio.SendAsync(call);
            Assert.True(response.IsSuccessStatusCode, $"{call.Method} {call.Path}: {await response.Content.ReadAsStringAsync()}");
        }
    }

    [Fact]
    public void A_refused_change_is_not_kept_for_the_next_save()
    {
        var owner = new HumanPrincipal(studio.Store.ListUsers().Single(user => user.Id == studio.OwnerId),
            new StudioSession { Id = "gone", UserId = studio.OwnerId, TokenHash = "", CsrfHash = "", CreatedAt = default, LastSeenAt = default, ExpiresAt = default, AbsoluteExpiresAt = default });
        var before = studio.Access();
        Assert.Equal("step-up-required", Assert.Throws<SecurityOperationException>(() =>
            studio.Store.CreateUser(new CreateUserRequest("ghost.user", "", StudioRoles.Viewer, ["alpha"], null), owner)).Code);
        studio.Store.RevokeEnrollment(studio.Store.CreateEnrollment(new RunnerEnrollmentRequest("next save", null, null, null)).Enrollment.Id);
        Assert.DoesNotContain(studio.Store.ListUsers(), user => user.Username == "ghost.user");
        Assert.NotEqual(before, studio.Access());
    }

    private static Call Command(string kind, string? runnerId, string? runnerName)
        => new(HttpMethod.Post, "/api/v1/management/commands", new
        {
            kind, dryRun = false, confirmation = kind, idempotencyKey = Guid.NewGuid().ToString("N"), runnerId, runnerName,
        });

    private static async Task<string?> ErrorAsync(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();

    /// <summary>One networked Studio whose first Owner was created by the first run and signed in with a second factor.</summary>
    public sealed class StudioHost : IAsyncLifetime, IDisposable
    {
        private readonly string _workspace = Path.Combine(Path.GetTempPath(), "access-step-up-" + Guid.NewGuid().ToString("N"));
        private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.Zero));
        private WebApplicationFactory<Program> _factory = null!;
        private HttpClient _owner = null!;
        private string _secret = "";
        private int _names;

        public AccessSecurityStore Store { get; private set; } = null!;
        public string OwnerId { get; private set; } = "";

        public async Task InitializeAsync()
        {
            _factory = new TestHostFactory().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _workspace, ["Secrets:KeyFile"] = _workspace + ".kek", ["AllowedHosts"] = "studio.test",
                    ["Security:Profile"] = SecurityProfiles.Networked, ["Security:BootstrapCode"] = "installer-code",
                }));
                builder.ConfigureServices(services => services.AddSingleton(provider => new AccessSecurityStore(
                    provider.GetRequiredService<IConfiguration>(), NullLogger<AccessSecurityStore>.Instance, _clock)));
            });
            Store = _factory.Services.GetRequiredService<AccessSecurityStore>();
            _owner = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = true });
            _owner.DefaultRequestHeaders.Add("Origin", "https://studio.test");
            // The first run has no factor yet and still creates its Owner.
            using var bootstrap = await _owner.PostAsJsonAsync("/api/auth/bootstrap",
                new { username = "first.owner", password = Password, displayName = "Owner", bootstrapCode = "installer-code" });
            Assert.True(bootstrap.IsSuccessStatusCode, await bootstrap.Content.ReadAsStringAsync());
            _owner.DefaultRequestHeaders.Add("X-CSRF-Token", (await bootstrap.Content.ReadFromJsonAsync<AuthStatusResponse>())!.CsrfToken!);
            using var start = await _owner.PostAsJsonAsync("/api/auth/totp/start", new { });
            _secret = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
            using var confirm = await _owner.PostAsJsonAsync("/api/auth/totp/confirm", new { code = SecondFactorCodes.CurrentTotp(_secret, _clock.GetUtcNow().UtcDateTime) });
            confirm.EnsureSuccessStatusCode();
            OwnerId = Assert.Single(Store.ListUsers()).Id;
        }

        internal HttpClient Browser => _owner;
        internal void Advance(TimeSpan by) => _clock.Advance(by);

        internal HttpClient MachineClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });

        internal async Task<HttpClient> NewBrowserAsync()
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = true });
            client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
            _clock.Advance(TimeSpan.FromSeconds(31));
            using var login = await client.PostAsJsonAsync("/api/auth/login", new
            {
                username = "first.owner", password = Password, secondFactorCode = SecondFactorCodes.CurrentTotp(_secret, _clock.GetUtcNow().UtcDateTime)
            });
            Assert.True(login.IsSuccessStatusCode, await login.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Add("X-CSRF-Token", (await login.Content.ReadFromJsonAsync<AuthStatusResponse>())!.CsrfToken!);
            return client;
        }

        internal async Task ConfirmAsync(string action, Call call, HttpClient? client = null, string? confirmationId = null)
        {
            // An authenticator code is accepted once, so each confirmation takes the next one.
            _clock.Advance(TimeSpan.FromSeconds(31));
            var purpose = new StepUpPurposeRequest(action, call.Method.Method, call.Path, "", await JsonContent.Create(call.Body).ReadAsStringAsync(), confirmationId);
            using var response = await (client ?? _owner).PostAsJsonAsync("/api/auth/step-up",
                new { code = SecondFactorCodes.CurrentTotp(_secret, _clock.GetUtcNow().UtcDateTime), purpose });
            Assert.True(response.StatusCode == HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
        }

        internal Task<HttpResponseMessage> SendAsync(Call call)
            => _owner.SendAsync(new HttpRequestMessage(call.Method, call.Path) { Content = JsonContent.Create(call.Body) });

        /// <summary>Everything that grants access, as stored.</summary>
        internal string Access()
        {
            var iam = Store.ReadIamSnapshot();
            return JsonSerializer.Serialize(new
            {
                iam.Users, iam.Groups, iam.ServiceAccounts, iam.Bindings, iam.Invitations,
                enrollments = Store.ListEnrollments(), runners = Store.ListRunners(),
            });
        }

        internal string User(bool disabled = false)
        {
            var user = Store.InviteUser(new InviteUserRequest(Name("user"), null, StudioRoles.Viewer, ["alpha"]), OwnerId).User.Id;
            if (disabled) Store.UpdateUser(user, new UpdateUserRequest(null, null, null, true), OwnerId);
            return user;
        }

        internal string Runner(bool renewal = true, string[]? projects = null)
        {
            var code = Store.CreateEnrollment(new RunnerEnrollmentRequest(Name("runner"), null, null, null, projects ?? ["alpha"])).Code;
            var id = Store.EnrollRunner(code).Runner.Id;
            if (!renewal) Store.SetRunnerRenewal(id, false);
            return id;
        }

        internal string Group(params string[] members)
        {
            var group = Store.CreateGroup(new CreateGroupRequest(Name("group"), null, members), OwnerId).Id;
            Store.AddBinding(new IamBindingRequest(IamPrincipalKind.Group, group, IamRoles.Viewer, IamScope.Workspace), OwnerId);
            return group;
        }

        internal string Account() => Store.CreateServiceAccount(new CreateServiceAccountRequest(Name("account"), null, Viewer), OwnerId).Id;
        internal string Agent() => Store.CreateOperatorAgent(new CreateOperatorAgentRequest(Name("agent"), null, Viewer), OwnerId).Id;

        internal (string Agent, string Session) Session()
        {
            var agent = Agent();
            return (agent, Store.StartOperatorSession(agent, new StartOperatorSessionRequest(null, 1), OwnerId).Session.Id);
        }

        private string Name(string kind) => $"{kind}.{Interlocked.Increment(ref _names)}";

        public Task DisposeAsync() { Dispose(); return Task.CompletedTask; }

        public void Dispose()
        {
            _owner?.Dispose();
            _factory?.Dispose();
            if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true);
            File.Delete(_workspace + ".kek");
        }
    }
}
