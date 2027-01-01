using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5391: Needs you shows one item per workspace while members stand still, through the real grants,
/// session records and routes. <see cref="TeamStandstillPolicyTests"/> covers the sentences.
/// </summary>
public sealed class TeamStandstillTests : TeamMemberEndpointsTests
{
    private const string Warden = "operations-warden";
    private static readonly string[] Five = [Warden, "cost-controller", "quality-lead", "card-steward", "platform"];

    [Fact]
    public async Task An_ended_grant_raises_one_item_and_the_renewal_clears_it_at_once()
    {
        using var factory = BuildOwnerFactory();
        var team = await TeamAsync(factory, Warden, "cost-controller");
        _clock.SetUtcNow(End(factory, team, Warden).AddMinutes(1));

        using var owner = await OwnerClientAsync(factory);
        var item = Assert.Single(await ItemsAsync(owner));
        Assert.Equal("The team stands still", item.GetProperty("title").GetString());
        Assert.True(item.GetProperty("isDecision").GetBoolean());
        Assert.StartsWith("/workspace/team?tab=people&workspace=", item.GetProperty("evidence")[0].GetProperty("href").GetString());
        var standstill = item.GetProperty("teamStandstill");
        Assert.Equal([TeamStandstillKinds.PermissionEnded], Kinds(item));
        Assert.StartsWith("The permission of 2 members ended ", standstill.GetProperty("cases")[0].GetProperty("text").GetString());
        Assert.Equal("No session was completed so far.", standstill.GetProperty("lastCompletedText").GetString());
        Assert.True(standstill.GetProperty("canRenew").GetBoolean());
        // The Team page states the same facts.
        Assert.Equal(standstill.GetRawText(), (await ReadOk(owner.GetAsync(team.Url))).GetProperty("standstill").GetRawText());

        using (var refused = await owner.PostAsJsonAsync(team.Url + "/renew-grants", new { }))
            Assert.Equal((HttpStatusCode.Forbidden, "step-up-required"),
                (refused.StatusCode, (await Body(refused)).GetProperty("error").GetString()));
        Assert.Single(await ItemsAsync(owner));
        await StepUpAsync(owner);
        await ReadOk(owner.PostAsJsonAsync(team.Url + "/renew-grants", new { }));

        // The clock has not moved: the cached facts of the last sweep still hold the item.
        Assert.Empty(await ItemsAsync(owner));
        Assert.Equal(JsonValueKind.Null, (await ReadOk(owner.GetAsync(team.Url))).GetProperty("standstill").ValueKind);
    }

    [Theory]
    [InlineData(23, true)]
    [InlineData(25, false)]
    public async Task A_grant_is_announced_24_hours_before_its_end_by_one_item_only(int hours, bool announced)
    {
        using var factory = BuildOwnerFactory();
        var team = await TeamAsync(factory, Warden);
        _clock.SetUtcNow(End(factory, team, Warden).AddHours(-hours));

        using var owner = await OwnerClientAsync(factory);
        Assert.Equal(announced ? [TeamStandstillKinds.PermissionEnding] : [], (await ItemsAsync(owner)).SelectMany(Kinds));
        Assert.Equal(announced ? 0 : 1, (await ItemsAsync(owner, OperatorDecisionTypes.TeamRightsEnding)).Length);
        // The brief list states the same end as the date of the answer, in both items (AGT-5592).
        var waiting = Assert.Single((await ReadOk(owner.GetAsync("/api/operator/attention/brief"))).GetProperty("items").EnumerateArray(),
            item => item.GetProperty("occurrenceId").GetString()!.StartsWith("team", StringComparison.Ordinal));
        Assert.Equal(End(factory, team, Warden), waiting.GetProperty("dueAt").GetDateTime());
        Assert.Equal("Then the permission of the team ends.", waiting.GetProperty("dueReason").GetString());
    }

    [Fact]
    public async Task One_ended_grant_among_five_members_is_named_and_a_deactivated_member_is_not()
    {
        using var factory = BuildOwnerFactory();
        var team = await TeamAsync(factory, Warden);
        var end = End(factory, team, Warden);
        _clock.Advance(TimeSpan.FromDays(3));
        await ActivateAsync(factory, team, Five[1..]);
        _clock.SetUtcNow(end.AddMinutes(1));

        using var owner = await OwnerClientAsync(factory);
        var item = Assert.Single(await ItemsAsync(owner));
        var warden = Member(factory, team, Warden);
        var ended = Assert.Single(item.GetProperty("teamStandstill").GetProperty("cases").EnumerateArray());
        Assert.Equal([warden.InstanceId], ended.GetProperty("instanceIds").EnumerateArray().Select(id => id.GetString()));
        Assert.StartsWith($"The permission of {TeamStandingReader.Name(warden)} ended on ", ended.GetProperty("text").GetString());

        await ReadOk(owner.PostAsJsonAsync($"{team.Url}/{Warden}/deactivate", new { }));
        Assert.Empty(await ItemsAsync(owner));
    }

    [Fact]
    public async Task Three_failed_sessions_in_a_row_raise_the_item_and_a_completed_one_clears_it()
    {
        using var factory = BuildOwnerFactory();
        var team = await TeamAsync(factory, Warden);
        RunSession(factory, team, success: true);
        var completed = Now;
        RunSession(factory, team, success: false);
        RunSession(factory, team, success: false);
        using var owner = await OwnerClientAsync(factory);
        Assert.Empty(await ItemsAsync(owner));

        RunSession(factory, team, success: false);
        _clock.Advance(TimeSpan.FromMinutes(1));
        var item = Assert.Single(await ItemsAsync(owner));
        Assert.Equal([TeamStandstillKinds.SessionsFailed], Kinds(item));
        Assert.EndsWith(" failed: The text for the session was too long.",
            item.GetProperty("teamStandstill").GetProperty("cases")[0].GetProperty("text").GetString());
        Assert.Equal(completed, item.GetProperty("teamStandstill").GetProperty("lastCompletedAtUtc").GetDateTime());

        RunSession(factory, team, success: true);
        Assert.Empty(await ItemsAsync(owner));
    }

    [Fact]
    public async Task An_ended_grant_and_failed_sessions_give_one_item_with_two_sentences()
    {
        using var factory = BuildOwnerFactory();
        var team = await TeamAsync(factory, Warden);
        for (var run = 0; run < 3; run++) RunSession(factory, team, success: false);
        _clock.SetUtcNow(End(factory, team, Warden).AddMinutes(1));

        using var owner = await OwnerClientAsync(factory);
        var item = Assert.Single(await ItemsAsync(owner));
        Assert.Equal([TeamStandstillKinds.PermissionEnded, TeamStandstillKinds.SessionsFailed], Kinds(item));
        Assert.Equal(3, item.GetProperty("reason").GetString()!.Split('\n').Length);
    }

    [Fact]
    public async Task A_person_of_a_project_sees_the_item_without_the_right_and_the_route_refuses_the_renewal()
    {
        using var factory = BuildOwnerFactory();
        var team = await TeamAsync(factory, Warden);
        _clock.SetUtcNow(End(factory, team, Warden).AddMinutes(1));
        using var member = Viewer(factory, "member", "alpha");
        using var stranger = Viewer(factory, "stranger", "elsewhere");

        var item = Assert.Single(await ItemsAsync(member));
        Assert.False(item.GetProperty("teamStandstill").GetProperty("canRenew").GetBoolean());
        using (var refused = await member.PostAsJsonAsync(team.Url + "/renew-grants", new { }))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Empty(await ItemsAsync(stranger));
    }

    [Fact]
    public async Task Consecutive_sessions_that_wait_for_the_same_reason_share_one_row()
    {
        using var factory = BuildOwnerFactory();
        var team = await TeamAsync(factory, Warden);
        RunSession(factory, team, success: true);
        var member = Member(factory, team, Warden);
        TeamMemberOccurrenceReceipt Waiting(int day, string reason) => new("wait-" + day, team.Workspace, member.InstanceId!, Warden,
            "1", Now.AddDays(day), Now.AddDays(day), TeamMemberOccurrenceStates.Waiting, reason, [], null);
        var receipts = factory.Services.GetRequiredService<TeamMemberSchedulingService>().Receipts(team.Workspace)
            .Concat([Waiting(1, "ready-card-waiting"), .. Enumerable.Range(2, 12).Select(day => Waiting(day, "grant-not-live"))]).ToArray();

        var rows = TeamMemberStatsProjection.Build(member, [], receipts, [], Now.AddDays(14)).Sessions;

        Assert.Equal(("wait-2", "The permission of this member has ended.", (DateTime?)Now.AddDays(2)),
            (rows[0].Key, rows[0].ReasonText, rows[0].WaitingSinceUtc));
        Assert.Equal(("wait-1", null), (rows[1].Key, rows[1].WaitingSinceUtc));
        Assert.Equal(TeamMemberOccurrenceStates.Completed, rows[2].State);
    }

    private sealed record Team(string Workspace, string Url);

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private async Task<Team> TeamAsync(WebApplicationFactory<Program> factory, params string[] members)
    {
        var project = RegisterAlpha(factory);
        var team = new Team(project.WorkspaceId, $"/api/workspaces/{project.WorkspaceId}/team-members");
        await ActivateAsync(factory, team, members);
        return team;
    }

    private async Task ActivateAsync(WebApplicationFactory<Program> factory, Team team, params string[] members)
    {
        using var owner = await OwnerClientAsync(factory);
        foreach (var member in members)
        {
            await StepUpAsync(owner);
            await ReadOk(owner.PostAsJsonAsync($"{team.Url}/{member}/activate", new { }));
        }
    }

    private async Task StepUpAsync(HttpClient owner)
        => await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));

    private static TeamMemberActivationV1 Member(WebApplicationFactory<Program> factory, Team team, string member)
        => factory.Services.GetRequiredService<TeamMemberActivationStore>().FindInstance(team.Workspace, member)!;

    private static DateTime End(WebApplicationFactory<Program> factory, Team team, string member)
    {
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        return security.ListStandingGrants(security.FindTeamMemberPrincipal(team.Workspace, member)!.Id)
            .Single(grant => grant.RevokedAt is null).ExpiresAt;
    }

    /// <summary>One session through the real ledger: planned by a sweep, taken by a host and finished by it.</summary>
    private void RunSession(WebApplicationFactory<Program> factory, Team team, bool success)
    {
        _clock.Advance(TimeSpan.FromMinutes(10));
        var scheduling = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        var member = Member(factory, team, Warden);
        var admitted = scheduling.Sweep(team.Workspace, Now, null, [member],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [member.InstanceId!] = [new(Now, TeamMemberSchedulingService.ManualRunTrigger, "run-now:" + Guid.NewGuid().ToString("N"))],
            }, _ => new("ok", true, ["runner"], true)).Last(row => row.State == TeamMemberOccurrenceStates.Admitted);
        var claim = scheduling.Claim(team.Workspace, admitted.Key, admitted.HostId!, Now, "digest", "model")!;
        Assert.NotNull(scheduling.Finish(team.Workspace, claim.Key, claim.HostId!, claim.ClaimToken!, success,
            success ? null : "team-member-ground-cap-exceeded", 0, 0, null, finishedAt: Now));
    }

    /// <summary>A signed-in Viewer who may read one project.</summary>
    private static HttpClient Viewer(WebApplicationFactory<Program> factory, string name, string project)
    {
        var access = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = access.ListUsers().Single(user => user.Username == "first.owner").Id;
        var invite = access.InviteUser(new InviteUserRequest(name, name, "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject(project))]), owner);
        var session = access.AcceptInvitation(new AcceptInvitationRequest(invite.Token, Password));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session.SessionToken}");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", session.CsrfToken);
        return client;
    }

    private static async Task<JsonElement[]> ItemsAsync(HttpClient client, string type = OperatorDecisionTypes.TeamStandstill)
        => (await ReadOk(client.GetAsync("/api/operator/attention"))).GetProperty("items").EnumerateArray()
            .Where(item => item.GetProperty("type").GetString() == type).ToArray();

    private static string?[] Kinds(JsonElement item)
        => item.GetProperty("teamStandstill").GetProperty("cases").EnumerateArray().Select(row => row.GetProperty("kind").GetString()).ToArray();
}
