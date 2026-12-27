using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>Run now answers what happens to the request, and a small pass plans it within seconds (AGT-5409).</summary>
public sealed class TeamMemberRunNowEndpointTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Run_now_names_the_reason_and_stores_nothing_when_the_member_cannot_run()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var workspace = RegisterAlpha(factory).WorkspaceId;
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var security = services.GetRequiredService<AccessSecurityStore>();
        using var owner = await OwnerClientAsync(factory);
        var path = $"/api/workspaces/{workspace}/team-members";
        foreach (var member in new[] { "operations-warden", "cost-controller", "card-steward", "budget-steward" })
            await ActivateAsync(owner, workspace, member);

        // The week of the budget steward: its one session is taken.
        var activations = services.GetRequiredService<TeamMemberActivationStore>().Instances(workspace);
        var steward = Assert.Single(activations, row => row.RoleId == "budget-steward");
        scheduling.RequestRun(workspace, steward.InstanceId!, _clock.GetUtcNow().UtcDateTime);
        Assert.Single(AdmitOn(scheduling, workspace, steward, "host-a"), Manual);
        await ReadOk(owner.PostAsJsonAsync($"{path}/cost-controller/pause", new { }));
        var warden = Assert.Single(activations, row => row.RoleId == "operations-warden");
        security.StopTeamMemberPrincipal(workspace, warden.InstanceId!, warden.ActivatedBy, "permission ended");
        var before = scheduling.Receipts(workspace);

        await RefusedAsync("operations-warden", "grant-not-live", "The permission of this member has ended.");
        await RefusedAsync("card-steward", "role-without-sessions", "This role works on request only. It has no sessions of its own.");
        await RefusedAsync("cost-controller", "member-not-running", "This member is paused or deactivated.");
        await RefusedAsync("budget-steward", "team-member-allowance-exhausted", "The sessions of this week are used up.");
        // A role that nobody activated is refused with the same facts.
        await RefusedAsync("developer", "role-without-sessions", "This role works on request only. It has no sessions of its own.");

        Assert.False(scheduling.HasRunRequests(workspace));
        Assert.Equal(before, scheduling.Receipts(workspace));

        async Task RefusedAsync(string member, string reason, string text)
        {
            using var response = await owner.PostAsJsonAsync($"{path}/{member}/run-now", new { });
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var body = await Body(response);
            Assert.Equal((reason, text), (body.GetProperty("reason").GetString(), body.GetProperty("reasonText").GetString()));
            var refusal = (await ReadOk(owner.GetAsync($"{path}/{member}/latest-run"))).GetProperty("refusal");
            Assert.Equal((reason, text), (refusal.GetProperty("reason").GetString(), refusal.GetProperty("reasonText").GetString()));
        }
    }

    [Fact]
    public async Task Three_requests_lead_to_one_pass_and_one_run_without_the_watcher()
    {
        using var factory = BuildFactory();
        var workspace = RegisterAlpha(factory).WorkspaceId;
        var scheduling = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        using var owner = await OwnerClientAsync(factory);
        await ActivateAsync(owner, workspace, "operations-warden");
        using var worker = ActivatorUtilities.CreateInstance<TeamMemberRunNowWorker>(factory.Services);
        await worker.StartAsync(default);

        var requestedAt = _clock.GetUtcNow().UtcDateTime;
        for (var n = 0; n < 3; n++)
        {
            var accepted = await RunNowAsync(owner, workspace);
            Assert.Equal("planned", accepted.GetProperty("state").GetString());
            Assert.Equal(requestedAt, accepted.GetProperty("requestedAtUtc").GetDateTime());
            _clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Equal("planned", (await LatestAsync(owner, workspace)).GetProperty("state").GetString());

        await PassAsync(() => worker.Passes == 1);

        Assert.True(_clock.GetUtcNow().UtcDateTime - requestedAt <= TimeSpan.FromSeconds(13));
        Assert.Single(scheduling.Receipts(workspace), Manual);
        var run = await LatestAsync(owner, workspace);
        Assert.Equal(("waiting", "runner-slot-unavailable"), (run.GetProperty("state").GetString(), run.GetProperty("reason").GetString()));
        Assert.Equal("No host is free at the moment.", run.GetProperty("reasonText").GetString());

        // No further pass follows without a further request.
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Task.Delay(100);
        Assert.Equal(1, worker.Passes);
        await worker.StopAsync(default);
    }

    [Fact]
    public async Task A_request_survives_a_restart_and_is_planned_after_it()
    {
        string workspace;
        using (var before = BuildFactory())
        {
            workspace = RegisterAlpha(before).WorkspaceId;
            using var owner = await OwnerClientAsync(before);
            await ActivateAsync(owner, workspace, "operations-warden");
            await RunNowAsync(owner, workspace);
        }

        using var after = BuildFactory(bootstrapOwner: false);
        var scheduling = after.Services.GetRequiredService<TeamMemberSchedulingService>();
        Assert.True(scheduling.HasRunRequests(workspace));
        using var worker = ActivatorUtilities.CreateInstance<TeamMemberRunNowWorker>(after.Services);
        await worker.StartAsync(default);
        await PassAsync(() => worker.Passes == 1);
        Assert.False(scheduling.HasRunRequests(workspace));
        Assert.Single(scheduling.Receipts(workspace), Manual);
        await worker.StopAsync(default);
    }

    [Fact]
    public async Task A_sweep_keeps_a_later_request_and_answers_one_that_leads_to_no_session()
    {
        using var factory = BuildFactory();
        var (workspace, _, now) = await ActivateFleetAsync(factory);
        var sweeps = factory.Services.GetRequiredService<TeamMemberSweepCoordinator>();
        var scheduling = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        using var owner = await OwnerClientAsync(factory);
        Assert.Null(sweeps.RequestRun(workspace, FleetOperatorPolicy.RoleId, now.AddSeconds(1)).Refusal);

        // This sweep read its clock before the request came in.
        await sweeps.SweepAsync(now, [], default);
        Assert.True(scheduling.HasRunRequests(workspace));

        await sweeps.SweepAsync(now.AddSeconds(2), [], default);
        Assert.False(scheduling.HasRunRequests(workspace));
        var run = await LatestAsync(owner, workspace, FleetOperatorPolicy.RoleId);
        Assert.Equal(("failed", "There is no open case to look at."),
            (run.GetProperty("state").GetString(), run.GetProperty("reasonText").GetString()));
    }

    [Fact]
    public async Task Latest_run_follows_the_session_from_the_host_to_its_report()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var workspace = RegisterAlpha(factory).WorkspaceId;
        using var owner = await OwnerClientAsync(factory);
        await ActivateAsync(owner, workspace, "operations-warden");
        var security = services.GetRequiredService<AccessSecurityStore>();
        var runner = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "Build host 1", [RunnerScopes.Claim], null, null)).Code).Runner.Id;
        services.GetRequiredService<AgentStudio.Clients.ClientIdentityStore>().EnsureEnrolledRunner(runner, "Build host 1");
        var activation = Assert.Single(services.GetRequiredService<TeamMemberActivationStore>().Instances(workspace));
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var now = _clock.GetUtcNow().UtcDateTime;
        scheduling.RequestRun(workspace, activation.InstanceId!, now);
        var admitted = Assert.Single(AdmitOn(scheduling, workspace, activation, runner), Manual);
        Assert.Equal("planned", (await LatestAsync(owner, workspace)).GetProperty("state").GetString());

        var claimed = scheduling.Claim(workspace, admitted.Key, runner, now, "digest", "model")!;
        var running = await LatestAsync(owner, workspace);
        Assert.Equal(("running", "Build host 1"), (running.GetProperty("state").GetString(), running.GetProperty("host").GetString()));
        Assert.Equal(now, running.GetProperty("startedAtUtc").GetDateTime());

        scheduling.Finish(workspace, admitted.Key, runner, claimed.ClaimToken!, false, "response-schema-invalid", 10, 1, null);
        var failed = await LatestAsync(owner, workspace);
        Assert.Equal(("failed", "The answer had the wrong format."),
            (failed.GetProperty("state").GetString(), failed.GetProperty("reasonText").GetString()));

        Assert.Equal("Fleet operator report", TeamMemberReportTemplates.Title("fleet-operator-v1"));
    }

    private IReadOnlyList<TeamMemberOccurrenceReceipt> AdmitOn(TeamMemberSchedulingService scheduling, string workspace,
        TeamMemberActivationV1 activation, string host)
        => scheduling.Sweep(workspace, _clock.GetUtcNow().UtcDateTime, null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(),
            _ => new TeamMemberAdmissionFacts(AgentStudio.Quota.WorkspaceQuotaPolicy.Ok, true, [host], true));

    private static bool Manual(TeamMemberOccurrenceReceipt row) => row.TriggerKinds.Contains(TeamMemberSchedulingService.ManualRunTrigger);

    private async Task ActivateAsync(HttpClient owner, string workspace, string member)
    {
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"/api/workspaces/{workspace}/team-members/{member}/activate", new { }));
    }

    private static async Task<JsonElement> RunNowAsync(HttpClient owner, string workspace)
    {
        using var response = await owner.PostAsJsonAsync($"/api/workspaces/{workspace}/team-members/operations-warden/run-now", new { });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return await Body(response);
    }

    private static async Task<JsonElement> LatestAsync(HttpClient owner, string workspace, string member = "operations-warden")
        => (await ReadOk(owner.GetAsync($"/api/workspaces/{workspace}/team-members/{member}/latest-run"))).GetProperty("run");

    /// <summary>Moves the test clock by at most ten seconds, one second at a time, until the pass has run.</summary>
    private async Task PassAsync(Func<bool> done)
    {
        for (var second = 0; second < 10 && !done(); second++)
        {
            await Task.Delay(50);
            _clock.Advance(TimeSpan.FromSeconds(1));
        }
        for (var wait = 0; wait < 200 && !done(); wait++) await Task.Delay(50);
        Assert.True(done());
    }
}
