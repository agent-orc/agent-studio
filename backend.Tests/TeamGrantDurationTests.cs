using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5466: the Owner sets the duration of team rights once per workspace. Rights without an end date
/// pause after 30 days without a completed run, and dated rights are announced three days before they end.
/// </summary>
public sealed class TeamGrantDurationTests : TeamMemberEndpointsTests
{
    private const string Warden = "operations-warden";
    private const string Cost = "cost-controller";

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    [Fact]
    public async Task Until_ended_rights_follow_completed_runs_pause_after_30_idle_days_and_continue_with_one_step_up()
    {
        using var factory = BuildFactory();
        var team = await TeamAsync(factory, Warden, Cost);
        await SetDurationAsync(factory, team, TeamGrantDurations.UntilEnded);
        var start = Now;

        _clock.SetUtcNow(start.AddDays(20));
        CompleteRun(factory, team.Workspace, Warden);

        _clock.SetUtcNow(start.AddDays(40));
        await SweepAsync(factory);

        Assert.Equal(TeamMemberOccurrenceStates.Admitted, Run(factory, team.Workspace, Warden).State);
        Assert.Equal("grant-not-live", Run(factory, team.Workspace, Cost).Reason);
        using var owner = await OwnerClientAsync(factory);
        var list = await ReadOk(owner.GetAsync(team.Url));
        Assert.True(list.GetProperty("permissionUntilEnded").GetBoolean());
        Assert.Equal(JsonValueKind.Null, list.GetProperty("permissionEndsAtUtc").ValueKind);
        var idle = Assert.Single(list.GetProperty("pausedPermissions").EnumerateArray());
        Assert.Equal(Member(factory, team.Workspace, Cost).InstanceId, idle.GetProperty("instanceId").GetString());
        // A run recorded after the pause does not lift it, and a second sweep does not record it again.
        await SweepAsync(factory);
        var pause = Assert.Single(Audit(factory, "standing-grant.pause"));
        Assert.Equal("system", pause.Actor);

        using (var refused = await owner.PostAsJsonAsync(team.Url + "/renew-grants", new { }))
            Assert.Equal("step-up-required", (await Body(refused)).GetProperty("error").GetString());
        await StepUpAsync(owner);
        await ReadOk(owner.PostAsJsonAsync(team.Url + "/renew-grants", new { }));
        Assert.Empty((await ReadOk(owner.GetAsync(team.Url))).GetProperty("pausedPermissions").EnumerateArray());
        Assert.True(Live(factory, team.Workspace, Cost));
        Assert.StartsWith("human:", Assert.Single(Audit(factory, "standing-grant.continue")).Actor);
    }

    [Fact]
    public async Task Seven_days_stay_the_default_and_end_without_a_pause()
    {
        using var factory = BuildFactory();
        var team = await TeamAsync(factory, Warden);
        using var owner = await OwnerClientAsync(factory);
        var list = await ReadOk(owner.GetAsync(team.Url));
        Assert.Equal(TeamGrantDurations.SevenDays, list.GetProperty("permissionDuration").GetString());
        var grant = Grant(factory, team.Workspace, Warden);
        Assert.Equal((grant.IssuedAt.AddDays(7), false), (grant.ExpiresAt, grant.UntilEnded));

        CompleteRun(factory, team.Workspace, Warden);
        _clock.SetUtcNow(grant.ExpiresAt.AddMinutes(1));
        await SweepAsync(factory);

        Assert.False(Live(factory, team.Workspace, Warden));
        Assert.Equal("grant-not-live", Run(factory, team.Workspace, Warden).Reason);
        Assert.Equal(grant.ExpiresAt, Grant(factory, team.Workspace, Warden).ExpiresAt);
        Assert.Empty(Audit(factory, "standing-grant.pause"));
        using var later = await OwnerClientAsync(factory);
        Assert.Equal(grant.ExpiresAt, (await ReadOk(later.GetAsync(team.Url))).GetProperty("permissionEndsAtUtc").GetDateTime());
    }

    [Theory]
    [InlineData(TeamGrantDurations.ThirtyDays, 30)]
    [InlineData(TeamGrantDurations.NinetyDays, 90)]
    public async Task A_dated_duration_renews_the_team_and_applies_to_reactivation_and_attribute_changes(string duration, int days)
    {
        using var factory = BuildFactory();
        var team = await TeamAsync(factory, Warden, Cost);
        await SetDurationAsync(factory, team, duration);
        foreach (var member in new[] { Warden, Cost })
            Assert.Equal(Now.AddDays(days), Grant(factory, team.Workspace, member).ExpiresAt);
        var change = Assert.Single(Audit(factory, "team-member.grants.set-duration"));
        Assert.StartsWith("human:", change.Actor);
        Assert.Contains(duration, change.Raw);

        _clock.Advance(TimeSpan.FromDays(1));
        var store = factory.Services.GetRequiredService<TeamMemberActivationStore>();
        store.ChangeAttributes(team.Workspace, Warden, new TeamMemberAttributeChangeRequest(new TeamMemberAttributesOverrideV1(Thoroughness: 4)),
            SteppedUpOwner(factory));
        Assert.Equal(Now.AddDays(days), Grant(factory, team.Workspace, Warden).ExpiresAt);

        _clock.Advance(TimeSpan.FromDays(1));
        var owner = SteppedUpOwner(factory);
        store.Deactivate(team.Workspace, Cost, new TeamMemberChangeRequest(), owner);
        store.Activate(team.Workspace, Cost, new TeamMemberActivateRequest(), owner);
        Assert.Equal(Now.AddDays(days), Grant(factory, team.Workspace, Cost).ExpiresAt);
    }

    [Fact]
    public async Task One_attention_item_announces_the_end_three_days_ahead_and_a_renewal_clears_it()
    {
        using var factory = BuildFactory();
        var team = await TeamAsync(factory, Warden, Cost);
        var end = Grant(factory, team.Workspace, Warden).ExpiresAt;

        _clock.SetUtcNow(end.AddDays(-3).AddHours(-1));
        Assert.Empty(await EndingAsync(factory));
        _clock.SetUtcNow(end.AddDays(-3).AddMinutes(1));
        var item = Assert.Single(await EndingAsync(factory));
        Assert.Equal(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Team rights end on {end:d MMMM}"),
            item.GetProperty("title").GetString());
        Assert.Equal($"/workspace/team?tab=manage&workspace={team.Workspace}",
            Assert.Single(item.GetProperty("evidence").EnumerateArray()).GetProperty("href").GetString());
        Assert.True(item.GetProperty("isDecision").GetBoolean());

        using var owner = await OwnerClientAsync(factory);
        await StepUpAsync(owner);
        await ReadOk(owner.PostAsJsonAsync(team.Url + "/renew-grants", new { }));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(await EndingAsync(factory));

        // Rights without an end date are never announced, not even close to their idle deadline.
        await SetDurationAsync(factory, team, TeamGrantDurations.UntilEnded);
        _clock.Advance(TimeSpan.FromDays(28));
        Assert.Empty(await EndingAsync(factory));
    }

    [Fact]
    public async Task Only_the_owner_with_a_step_up_changes_the_duration()
    {
        using var factory = BuildFactory();
        var team = await TeamAsync(factory, Warden);
        var before = Grant(factory, team.Workspace, Warden);
        using var owner = await OwnerClientAsync(factory);
        var body = new { duration = TeamGrantDurations.NinetyDays };

        using (var refused = await owner.PutAsJsonAsync(team.Url + "/grant-duration", body))
            Assert.Equal((HttpStatusCode.Forbidden, "step-up-required"),
                (refused.StatusCode, (await Body(refused)).GetProperty("error").GetString()));
        var session = factory.Services.GetRequiredService<AccessSecurityStore>()
            .MintTeamMemberOccurrenceSession(team.Workspace, Warden, "occ-duration");
        using (var member = BearerClient(factory, session.Secret, "occ-duration"))
        using (var refused = await member.PutAsJsonAsync(team.Url + "/grant-duration", body))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        await StepUpAsync(owner);
        using (var invalid = await owner.PutAsJsonAsync(team.Url + "/grant-duration", new { duration = "365-days" }))
            Assert.Equal((HttpStatusCode.BadRequest, "invalid-grant-duration"),
                (invalid.StatusCode, (await Body(invalid)).GetProperty("error").GetString()));

        Assert.Equal(before.ExpiresAt, Grant(factory, team.Workspace, Warden).ExpiresAt);
        Assert.Empty(Audit(factory, "team-member.grants.set-duration"));
        await ReadOk(owner.PutAsJsonAsync(team.Url + "/grant-duration", body));
        Assert.Equal(Now.AddDays(90), Grant(factory, team.Workspace, Warden).ExpiresAt);
    }

    [Fact]
    public async Task Stopping_a_member_or_the_team_ends_until_ended_rights_at_once()
    {
        using var factory = BuildFactory();
        var team = await TeamAsync(factory, Warden, Cost);
        await SetDurationAsync(factory, team, TeamGrantDurations.UntilEnded);
        using var owner = await OwnerClientAsync(factory);

        await ReadOk(owner.PostAsJsonAsync($"{team.Url}/{Warden}/deactivate", new { }));
        Assert.Equal((false, true), (Live(factory, team.Workspace, Warden), Live(factory, team.Workspace, Cost)));
        await ReadOk(owner.PostAsJsonAsync(team.Url + "/stop-all", new { }));
        Assert.False(Live(factory, team.Workspace, Cost));
    }

    [Fact]
    public void The_idle_deadline_never_moves_back_and_only_applies_to_rights_without_an_end()
    {
        var start = Now;
        var dated = TeamGrantPolicy.WithDuration(new StandingGrant
        {
            Id = "sgr_1", PrincipalId = "opa_1", Scope = new(OperatorScopeKinds.Workspace), IssuedBy = "owner", IssuedAt = start, Reason = "Test",
        }, TeamGrantDurations.SevenDays, start);
        Assert.Same(dated, TeamGrantPolicy.Review(dated, null, start.AddDays(40)));

        var open = TeamGrantPolicy.WithDuration(dated, TeamGrantDurations.UntilEnded, start);
        Assert.Equal(open, TeamGrantPolicy.Review(open, start.AddDays(-10), start.AddDays(29)));
        // The deadline alone stops admission, even while no sweep has recorded the pause.
        Assert.False(OperatorPolicy.IsLive(open, start.AddDays(30)));
        Assert.Equal(StandingGrantStates.Paused, OperatorPolicy.State(open, start.AddDays(30)));
        var paused = TeamGrantPolicy.Review(open, null, start.AddDays(30));
        Assert.Equal(start.AddDays(30), paused.PausedAt);
        Assert.Same(paused, TeamGrantPolicy.Review(paused, start.AddDays(31), start.AddDays(31)));
        Assert.Equal(start.AddDays(50), TeamGrantPolicy.Review(open, start.AddDays(20), start.AddDays(40)).ExpiresAt);
    }

    private sealed record Team(string Workspace, string Url);

    private async Task<Team> TeamAsync(WebApplicationFactory<Program> factory, params string[] members)
    {
        var project = RegisterAlpha(factory);
        var team = new Team(project.WorkspaceId, $"/api/workspaces/{project.WorkspaceId}/team-members");
        using var owner = await OwnerClientAsync(factory);
        foreach (var member in members)
        {
            await StepUpAsync(owner);
            await ReadOk(owner.PostAsJsonAsync($"{team.Url}/{member}/activate", new { }));
        }
        return team;
    }

    private async Task StepUpAsync(HttpClient owner)
        => await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));

    private HumanPrincipal SteppedUpOwner(WebApplicationFactory<Program> factory)
    {
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.AuthenticateSession(
            security.Login("first.owner", Password, "team-grant-tests", CurrentCode()).SessionToken)!;
        return security.ConfirmStepUp(owner, StepUpActions.TeamMemberChange, CurrentCode());
    }

    private async Task SetDurationAsync(WebApplicationFactory<Program> factory, Team team, string duration)
    {
        using var owner = await OwnerClientAsync(factory);
        await StepUpAsync(owner);
        await ReadOk(owner.PutAsJsonAsync(team.Url + "/grant-duration", new { duration }));
    }

    private static TeamMemberActivationV1 Member(WebApplicationFactory<Program> factory, string workspace, string member)
        => factory.Services.GetRequiredService<TeamMemberActivationStore>().FindInstance(workspace, member)!;

    private static bool Live(WebApplicationFactory<Program> factory, string workspace, string member)
        => factory.Services.GetRequiredService<AccessSecurityStore>().HasLiveTeamMemberGrant(workspace, member);

    private static StandingGrant Grant(WebApplicationFactory<Program> factory, string workspace, string member)
    {
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        return security.ListStandingGrants(security.FindTeamMemberPrincipal(workspace, member)!.Id)
            .First(grant => grant.RevokedAt is null);
    }

    private static IReadOnlyList<ControlPlaneAuditEntry> Audit(WebApplicationFactory<Program> factory, string operation)
        => factory.Services.GetRequiredService<AccessSecurityStore>().ControlPlaneAudit
            .ReadNewest(entry => entry.Operation == operation, 10);

    private async Task SweepAsync(WebApplicationFactory<Program> factory)
        => await factory.Services.GetRequiredService<TeamMemberSweepCoordinator>().SweepAsync(Now, [], default);

    /// <summary>
    /// One scheduler sweep for the member with its real grant. The daily occurrence can be due as well and
    /// take the member's only slot, so an admitted row wins over one that waits behind it.
    /// </summary>
    private TeamMemberOccurrenceReceipt Run(WebApplicationFactory<Program> factory, string workspace, string member)
    {
        var activation = Member(factory, workspace, member);
        var reference = "duration-test:" + Guid.NewGuid().ToString("N");
        var rows = factory.Services.GetRequiredService<TeamMemberSchedulingService>().Sweep(workspace, Now, null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [activation.InstanceId!] = [new(Now, TeamMemberSchedulingService.ManualRunTrigger, reference)],
            }, _ => new("ok", true, ["runner"], Live(factory, workspace, member)));
        return rows.FirstOrDefault(row => row.State == TeamMemberOccurrenceStates.Admitted) ?? rows.Last(row => row.TriggerRefs.Contains(reference));
    }

    private void CompleteRun(WebApplicationFactory<Program> factory, string workspace, string member)
    {
        var admitted = Run(factory, workspace, member);
        Assert.Equal((TeamMemberOccurrenceStates.Admitted, null), (admitted.State, admitted.Reason));
        factory.Services.GetRequiredService<TeamMemberSchedulingService>()
            .Complete(workspace, admitted.Key, 10, 5, 0, 0, null, Now);
    }

    private async Task<JsonElement[]> EndingAsync(WebApplicationFactory<Program> factory)
    {
        using var owner = await OwnerClientAsync(factory);
        var attention = await ReadOk(owner.GetAsync("/api/operator/attention"));
        return attention.GetProperty("items").EnumerateArray()
            .Where(item => item.GetProperty("type").GetString() == OperatorDecisionTypes.TeamRightsEnding).ToArray();
    }
}
