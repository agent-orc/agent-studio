using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AgentStudio.Host;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DecisionDeskReadTests
{
    [Fact]
    public async Task PersonStep_TeamMember_activation_is_read_from_Team_after_the_Owner_uses_its_step_up()
    {
        const string key = "ALPHA-21";
        WriteCard(key, TaskStates.Escalated, TaskModes.Research);
        using var factory = Build(networked: true);
        ConfigurePersonStep(factory.Services, "TeamMemberActivations", key, ("TeamMemberId", "cost-controller"));
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("owner.account", "owner password phrase!", null));
        using var http = SessionClient(factory, owner.SessionToken, owner.CsrfToken);
        var occurrence = await Occurrence(http, key);
        using var response = await Read(http, occurrence, key);
        var step = (await Body(response))["personStep"]!;
        Assert.Equal("team-member-activation", Value(step, "kind"));
        Assert.Equal("required", Value(step, "status"));
        Assert.Contains("cost-controller", Value(step, "subject"));
        Assert.Equal("/workspace/team", Value(step["surface"]!, "href"));
        Assert.True(step["canAct"]!.GetValue<bool>());
        var path = Value(step, "recheck");
        Assert.Contains($"/api/workspaces/{DefaultWorkspace.Id}/team-members", path);

        var activate = $"/api/workspaces/{DefaultWorkspace.Id}/team-members/cost-controller/activate";
        using var refusal = await http.PostAsJsonAsync(activate, new { });
        Assert.Equal(HttpStatusCode.Forbidden, refusal.StatusCode);
        await StepUpAsync(factory.Services, security, owner.SessionToken, activate);
        using var activated = await http.PostAsJsonAsync(activate, new { });
        await Body(activated);

        using var refreshed = await Read(http, occurrence, key);
        var observed = (await Body(refreshed))["personStep"]!;
        Assert.Equal("observed", Value(observed, "status"));
        Assert.Null(observed["instruction"]);
    }

    [Fact]
    public async Task PersonStep_Pending_approval_is_decided_in_place_and_observes_its_outcome()
    {
        using var factory = Build(networked: true);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("owner.account", "owner password phrase!", null));
        var request = new OperatorApprovalRequestFacts("fixture-agent", "fixture-session", "operator:fixture",
            owner.User.Id, OperatorOperationCatalog.Find(OperatorOperationIds.HostEnrollment)!, "POST",
            "/api/auth/runner-enrollments", "", null, "sha256:fixture-digest", null, OperatorInstructionSources.Card,
            "Prepare the fixture coding host.");
        var approval = security.RequestOperatorApproval(request).Approval;
        using var http = SessionClient(factory, owner.SessionToken, owner.CsrfToken);
        var occurrence = $"{OperatorDecisionTypes.OperatorApprovalPending}|{approval.Id}";
        using var response = await http.GetAsync("/api/operator/attention");
        var listed = Assert.Single((await Body(response))["items"]!.AsArray(), item => Value(item!, "id") == occurrence)!;
        Assert.True(listed["isDecision"]!.GetValue<bool>());
        Assert.False(listed["canDismiss"]!.GetValue<bool>());
        // The row says what the request does; the agent's own words stay inside the request.
        Assert.Equal("Add or remove a host of this workspace", Value(listed, "title"));
        Assert.DoesNotContain("Prepare the fixture coding host.", listed.ToJsonString());

        var query = new DecisionDeskQuery(occurrence, "attention", occurrence, Project: null);
        using var detail = await http.PostAsJsonAsync(Route, query);
        var step = (await Body(detail))["personStep"]!;
        Assert.Contains(approval.Id, Value(step, "subject"));
        Assert.Null(step["surface"]);
        Assert.Equal("required", Value(step, "status"));
        Assert.True(step["canAct"]!.GetValue<bool>());

        var approve = $"{DecisionDeskPersonSteps.ApprovalsPath}/{approval.Id}/approve";
        await StepUpAsync(factory.Services, security, owner.SessionToken, approve);
        using var decided = await http.PostAsJsonAsync(approve, new { });
        Assert.Equal("approved", Value(await Body(decided), "state"));
        using var refreshed = await http.GetAsync("/api/operator/attention");
        Assert.DoesNotContain((await Body(refreshed))["items"]!.AsArray(), item => Value(item!, "id") == occurrence);
    }

    [Fact]
    public async Task PersonStep_Standalone_host_uses_current_ledger_generation_then_the_exact_provider_probe()
    {
        const string key = "ALPHA-22";
        const string host = "fixture-coding-host";
        WriteCard(key, TaskStates.Escalated, TaskModes.Research);
        var plane = new DeskHostPlane(host);
        using var factory = Build(networked: true,
            configure: config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskServer:BaseUrl"] = "https://task-server.test",
            }),
            servicesForTest: services => services.AddHttpClient(TaskServerPlaneProxy.ClientName,
                client => client.BaseAddress = new Uri("https://task-server.test"))
                .ConfigurePrimaryHttpMessageHandler(() => plane));
        ConfigurePersonStep(factory.Services, "CodingHosts", key, ("HostId", host), ("Provider", "codex"));
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("owner.account", "owner password phrase!", null));
        using var http = SessionClient(factory, owner.SessionToken, owner.CsrfToken);
        var occurrence = $"{DecisionDeskPersonSteps.HostHandoffType}|{host}";
        using var list = await http.GetAsync("/api/operator/attention");
        var listed = Assert.Single((await Body(list))["items"]!.AsArray());
        Assert.Equal(occurrence, Value(listed!, "id"));
        Assert.True(listed!["isDecision"]!.GetValue<bool>());
        using var legacy = await Read(http, occurrence, key);
        Assert.Equal(HttpStatusCode.NotFound, legacy.StatusCode);

        var issue = await Step();
        Assert.True(Value(issue, "kind") == "runner-principal", issue.ToJsonString());
        Assert.Equal($"runner:{host}", StepEvidence(issue, "Principal ID"));

        plane.PrincipalIssued = true;
        var enrol = await Step();
        Assert.Equal("host-enrollment", Value(enrol, "kind"));
        Assert.Equal("4", StepEvidence(enrol, "Current generation"));
        Assert.Equal(host, StepEvidence(enrol, "Coding runner binding"));
        Assert.Equal($"PUT /api/v1/management/remote-hosts/{host}/enrolment", Value(enrol, "request"));

        plane.Enrolled = true;
        var waiting = await Step();
        Assert.Equal("waiting", Value(waiting, "status"));
        Assert.Contains("operator can continue", Value(waiting, "instruction"));

        plane.ProviderOutcome = "credential_invalid";
        var renew = await Step();
        Assert.Equal("provider-sign-in", Value(renew, "kind"));
        Assert.Equal("Sign in Codex", Value(renew, "title"));
        Assert.Equal("5", StepEvidence(renew, "Observed enrollment generation"));
        Assert.Contains($"host={host}&capability=provider-auth%3Acodex", Value(renew["surface"]!, "href"));
        Assert.Null(renew["request"]);

        plane.ProviderOutcome = "healthy";
        var complete = await Step();
        Assert.Equal("observed", Value(complete, "status"));
        Assert.Null(complete["instruction"]);
        Assert.Contains("UTC", complete["evidence"]!.ToJsonString());

        async Task<JsonNode> Step()
        {
            using var response = await http.PostAsJsonAsync(Route,
                new DecisionDeskQuery(occurrence, "attention", occurrence, Project: null));
            return (await Body(response))["personStep"]!;
        }
    }

    private static async Task StepUpAsync(IServiceProvider services, AccessSecurityStore security, string sessionToken, string path)
    {
        var human = security.AuthenticateSession(sessionToken)!;
        var clock = (FakeTimeProvider)services.GetRequiredService<TimeProvider>();
        var seed = security.BeginTotpEnrollment(human);
        security.ConfirmTotpEnrollment(human, SecondFactorCodes.CurrentTotp(seed, clock.GetUtcNow().UtcDateTime));
        clock.Advance(TimeSpan.FromSeconds(30));
        await security.ConfirmRequestAsync(human, SecondFactorCodes.CurrentTotp(seed, clock.GetUtcNow().UtcDateTime), HttpMethod.Post, path, new { });
    }

    private static void ConfigurePersonStep(IServiceProvider services, string section, string card,
        params (string Key, string Value)[] fields)
    {
        var config = services.GetRequiredService<IConfiguration>();
        var project = services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName(Project)!;
        var root = $"DecisionDesk:{section}:0";
        config[$"{root}:Project"] = project.Id;
        config[$"{root}:Card"] = card;
        foreach (var (key, value) in fields) config[$"{root}:{key}"] = value;
    }

    private static string StepEvidence(JsonNode step, string label)
        => Value(Assert.Single(step["evidence"]!.AsArray(), item => Value(item!, "label") == label)!, "value");

    private sealed class DeskHostPlane(string host) : HttpMessageHandler
    {
        public bool PrincipalIssued { get; set; }
        public bool Enrolled { get; set; }
        public string? ProviderOutcome { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            object? result = request.RequestUri!.AbsolutePath switch
            {
                "/api/v1/management/principals" => PrincipalIssued ? new PrincipalDto[]
                {
                    new($"runner:{host}", TaskServerPrincipalKinds.Runner, [TaskServerScopes.RunsClaim], host, At, null, At, HostRoles.Coding),
                } : Array.Empty<PrincipalDto>(),
                "/api/v1/management/remote-hosts/enrolments" => new HostEnrolmentDto[]
                {
                    new(host, "linux", Enrolled ? HostEnrolmentStatuses.Enrolled : HostEnrolmentStatuses.Removed,
                        Enrolled ? 5 : 4, Enrolled ? [new(HostRoles.Coding, host)] : [],
                        new(4, 4, 0), At, At, Enrolled ? null : At),
                },
                "/api/v1/management/remote-hosts" => ProviderOutcome is { } outcome ? new object[]
                {
                    new { hostId = host, runnerId = host, status = "active", capabilities = new object[]
                    {
                        new { key = CapabilityProtocol.CodingExecutor },
                        new { key = CapabilityProtocol.ProviderAuthentication("codex"), healthOutcome = outcome, isFresh = true,
                            healthState = outcome == "healthy" ? "healthy" : "unhealthy",
                            advertisedStatus = outcome == "healthy" ? "ready" : "unavailable",
                            lastRealSuccessAt = outcome == "healthy" ? At : (DateTime?)null },
                    } },
                } : Array.Empty<object>(),
                _ => null,
            };
            return Task.FromResult(result is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }
}
