using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentStudio.Goals;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the step and review dates are texts that come back as written; every "now" is the test clock.
/// <summary>AGT-5397: <c>/api/workspaces/{id}/team-members/brief</c> and its two details over HTTP.</summary>
public sealed class TeamBriefEndpointsTests : TeamMemberEndpointsTests
{
    private const string Commit = "0a1b2c3d4e5f60718293a4b5c6d7e8f901234567";

    [Fact]
    public async Task The_team_works_stands_still_after_seven_days_and_works_again_after_the_renewal()
    {
        using var factory = BuildFactory();
        var project = RegisterAlpha(factory);
        var team = $"/api/workspaces/{project.WorkspaceId}/team-members";
        using (var empty = await OwnerClientAsync(factory))
        {
            var none = Team(await ReadOk(empty.GetAsync(team + "/brief")));
            Assert.Equal((TeamStandings.StandingStill, TeamStopReasons.NoMembers), (Text(none, "state"), Text(none, "reason")));
        }
        using var first = await OwnerClientAsync(factory);
        var member = await CreateNoteTeamMember(first, team + "/instances",
            new("reliability-engineer", new(TeamMemberPlaces.Project, project.Id), "Quinn"));

        var ends = factory.Services.GetRequiredService<AccessSecurityStore>()
            .TeamMemberPermissions(project.WorkspaceId, _clock.GetUtcNow().UtcDateTime)[member.InstanceId!].ExpiresAtUtc;
        var started = await ReadOk(first.GetAsync(team + "/brief"));
        Assert.Equal((TeamStandings.Working, TeamPermissionStates.Valid, true, 1),
            (Text(Team(started), "state"), Text(Team(started), "permission"), Team(started).GetProperty("canRenew").GetBoolean(),
                Team(started).GetProperty("workingMembers").GetInt32()));
        Assert.True(started.GetProperty("members")[0].TryGetProperty("nextRunAt", out _));
        Assert.Equal(TeamGrantDurations.SevenDays, Text(Team(started), "permissionDuration"));

        _clock.SetUtcNow(ends.AddHours(-23));
        using (var owner = await OwnerClientAsync(factory))
            Assert.Equal((TeamStandings.Working, TeamPermissionStates.Ending), States(await ReadOk(owner.GetAsync(team + "/brief"))));

        _clock.SetUtcNow(ends.AddDays(4));
        using var later = await OwnerClientAsync(factory);
        // The run that was planned while the permission had ended left a stub. It is no result.
        factory.Services.GetRequiredService<TeamMemberReportStore>().SaveStub(project.WorkspaceId,
            new TeamMemberOccurrenceReceipt("missed", project.WorkspaceId, member.TeamMemberId, member.RoleId!, "1", ends, ends,
                TeamMemberOccurrenceStates.Waiting, "grant-not-live", [], null), member.Descriptor, [], [], ends.AddDays(1));
        var stopped = await ReadOk(later.GetAsync(team + "/brief"));
        Assert.Equal((TeamStandings.StandingStill, TeamPermissionStates.Ended), States(stopped));
        Assert.Equal((TeamStopReasons.PermissionEnded, ends.AddTicks(-(ends.Ticks % TimeSpan.TicksPerSecond))),
            (Text(Team(stopped), "reason"), Team(stopped).GetProperty("since").GetDateTime()));
        Assert.Equal(0, stopped.GetProperty("activity").GetArrayLength());
        var row = stopped.GetProperty("members")[0];
        Assert.Equal(("Quinn", "Reliability engineer", TeamStopReasons.PermissionEnded), (Text(row, "name"), Text(row, "role"), Text(row, "state")));
        Assert.False(row.TryGetProperty("lastRun", out _));
        Assert.False(row.TryGetProperty("nextRunAt", out _));

        await ReadOk(later.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(later.PostAsJsonAsync(team + "/renew-grants", new { }));
        Assert.Equal((TeamStandings.Working, TeamPermissionStates.Valid), States(await ReadOk(later.GetAsync(team + "/brief"))));
    }

    [Fact]
    public async Task A_team_without_an_end_date_pauses_after_30_idle_days_and_the_same_renewal_continues_it()
    {
        using var factory = BuildFactory();
        var project = RegisterAlpha(factory);
        var team = $"/api/workspaces/{project.WorkspaceId}/team-members";
        DateTime deadline;
        using (var owner = await OwnerClientAsync(factory))
        {
            var member = await CreateNoteTeamMember(owner, team + "/instances",
                new("reliability-engineer", new(TeamMemberPlaces.Project, project.Id), "Quinn"));
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(owner.PutAsJsonAsync(team + "/grant-duration", new { duration = TeamGrantDurations.UntilEnded }));
            deadline = factory.Services.GetRequiredService<AccessSecurityStore>()
                .TeamMemberPermissions(project.WorkspaceId, _clock.GetUtcNow().UtcDateTime)[member.InstanceId!].ExpiresAtUtc;
        }

        _clock.SetUtcNow(deadline.AddHours(-5));
        using (var owner = await OwnerClientAsync(factory))
        {
            var working = await ReadOk(owner.GetAsync(team + "/brief"));
            Assert.Equal((TeamStandings.Working, TeamPermissionStates.Valid), States(working));
            Assert.Equal(TeamGrantDurations.UntilEnded, Text(Team(working), "permissionDuration"));
            Assert.False(Team(working).TryGetProperty("permissionEndsAt", out _));
        }

        _clock.SetUtcNow(deadline.AddDays(2));
        using var later = await OwnerClientAsync(factory);
        var paused = await ReadOk(later.GetAsync(team + "/brief"));
        Assert.Equal((TeamStandings.StandingStill, null), States(paused));
        Assert.Equal((TeamStopReasons.PermissionPaused, deadline.AddTicks(-(deadline.Ticks % TimeSpan.TicksPerSecond))),
            (Text(Team(paused), "reason"), Team(paused).GetProperty("since").GetDateTime()));
        Assert.False(Team(paused).TryGetProperty("permissionEndsAt", out _));
        Assert.Equal(TeamStopReasons.PermissionPaused, Text(paused.GetProperty("members")[0], "state"));

        await ReadOk(later.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(later.PostAsJsonAsync(team + "/renew-grants", new { }));
        Assert.Equal((TeamStandings.Working, TeamPermissionStates.Valid), States(await ReadOk(later.GetAsync(team + "/brief"))));
    }

    [Fact]
    public async Task Results_goals_and_limits_read_as_plain_text_and_open_their_details()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var team = $"/api/workspaces/{project.WorkspaceId}/team-members";
        using var owner = await OwnerClientAsync(factory);
        var member = await CreateNoteTeamMember(owner, team + "/instances",
            new("reliability-engineer", new(TeamMemberPlaces.Project, project.Id), "Quinn"));

        var goals = services.GetRequiredService<GoalService>();
        GoalView Done(GoalWriteResult result) => result.Success ? result.Goal! : throw new InvalidOperationException(result.Error);
        var goal = Done(goals.Create(project.Id, new CreateGoalRequest { Type = "outcome", Title = "A new version every day", Owner = member.Handle }));
        Done(goals.AddMilestone(project.Id, goal.Key, new("The checks run at night", "2026-12-01", [], null), null));
        Done(goals.AddMilestone(project.Id, goal.Key, new("The check takes 20 minutes", "2026-12-20", [], null), null));
        Done(goals.ReachMilestone(project.Id, goal.Key, "M1", new(null), null));
        Done(goals.Move(project.Id, goal.Key, new MoveGoalRequest { To = "active", Reason = "Start." }));
        var limit = Done(goals.Create(project.Id, new CreateGoalRequest { Type = "guardrail", Title = "The Studio stays fast", Owner = member.Handle,
            CheckWhat = "Time to open the board", CheckFrequency = "daily", Threshold = "2 seconds", Consequence = "Stop new work", Rank = 3,
            ReviewDate = "2027-01-15" }));
        var draft = goals.List(project.Id)!.Count;
        Assert.Equal(2, draft);

        var now = _clock.GetUtcNow();
        var reports = services.GetRequiredService<TeamMemberReportStore>();
        for (var index = 0; index < 25; index++)
            reports.SaveCompleted(project.WorkspaceId, DepartmentReportTests.Report("run-" + index, member.InstanceId!, now.AddMinutes(index), index) with
            {
                StatusReason = $"Work on {goal.Key} flows after commit `{Commit}`.",
                GoalReports = [new(project.Id, goal.Key, "active", "steady")],
            });
        _clock.Advance(TimeSpan.FromHours(1));

        var response = await owner.GetAsync(team + "/brief");
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync();
        Assert.InRange(Encoding.UTF8.GetByteCount(body), 1, 40_000);
        var brief = JsonDocument.Parse(body).RootElement;
        var activity = brief.GetProperty("activity").EnumerateArray().ToArray();
        Assert.Equal(20, activity.Length);
        Assert.Equal("Work on “A new version every day” flows after the commit.", Text(activity[0], "text"));
        Assert.Equal((member.InstanceId, "goal", goal.Key, "A new version every day"), (Text(activity[0], "member"),
            Text(activity[0].GetProperty("target"), "kind"), Text(activity[0].GetProperty("target"), "key"), Text(activity[0].GetProperty("target"), "title")));
        Assert.Equal(activity.Select(row => row.GetProperty("at").GetDateTime()).OrderDescending(), activity.Select(row => row.GetProperty("at").GetDateTime()));
        Assert.Equal(Text(activity[0], "text"), Text(brief.GetProperty("members")[0].GetProperty("lastRun"), "text"));

        var rows = brief.GetProperty("goals").EnumerateArray().ToArray();
        Assert.Equal((goal.Key, "goal", 2, 1, "The check takes 20 minutes"), (Text(rows[0], "key"), Text(rows[0], "kind"),
            rows[0].GetProperty("steps").GetInt32(), rows[0].GetProperty("stepsDone").GetInt32(), Text(rows[0], "next")));
        // The list names the same member as the detail (AGT-5593); a limit names none here.
        Assert.Equal((member.InstanceId, "reliability-engineer", true), (Text(rows[0].GetProperty("responsible"), "instanceId"),
            Text(rows[0].GetProperty("responsible"), "role"), rows[0].GetProperty("responsible").GetProperty("filled").GetBoolean()));
        Assert.False(rows[1].TryGetProperty("responsible", out _));
        Assert.Equal((limit.Key, "limit", "defined", "2 seconds"), (Text(rows[1], "key"), Text(rows[1], "kind"), Text(rows[1], "state"), Text(rows[1], "threshold")));

        var detail = await ReadOk(owner.GetAsync($"{team}/brief/goals/{project.Id}/{goal.Key}"));
        Assert.Equal(["The checks run at night", "The check takes 20 minutes"], detail.GetProperty("steps").EnumerateArray().Select(step => Text(step, "title")));
        Assert.Equal("reached", Text(detail.GetProperty("steps")[0], "state"));
        Assert.Equal("Quinn", Text(detail, "who"));
        var responsible = detail.GetProperty("responsible");
        Assert.Equal((member.Handle, "reliability-engineer", true),
            (Text(responsible, "handle"), Text(responsible, "role"), responsible.GetProperty("filled").GetBoolean()));
        var journal = detail.GetProperty("journal").EnumerateArray().Select(entry => Text(entry, "text")).ToArray();
        Assert.Contains("Started. Start.", journal);
        Assert.Contains("The checks run at night: Reached.", journal);

        // AGT-5558: an achieved goal leaves the list for the archive.
        Assert.Empty((await ReadOk(owner.GetAsync(team + "/brief/archive"))).GetProperty("goals").EnumerateArray());
        var achieved = Done(goals.ReachMilestone(project.Id, goal.Key, "M2", new(null), null));
        var archived = Assert.Single((await ReadOk(owner.GetAsync(team + "/brief/archive"))).GetProperty("goals").EnumerateArray());
        Assert.Equal((project.Id, goal.Key, "A new version every day", "achieved", "Quinn", achieved.ArchivedAt), (Text(archived, "project"),
            Text(archived, "key"), Text(archived, "title"), Text(archived, "state"), Text(archived, "by"), Text(archived, "at")));
        Assert.Equal([limit.Key], (await ReadOk(owner.GetAsync(team + "/brief"))).GetProperty("goals").EnumerateArray().Select(row => Text(row, "key")));

        var person = await ReadOk(owner.GetAsync($"{team}/brief/members/{member.InstanceId}"));
        Assert.Equal(5, person.GetProperty("results").GetArrayLength());
        Assert.EndsWith(".", Text(person, "purpose"));
        Assert.DoesNotContain("Name affected goals", Text(person, "purpose"));
        Assert.Equal(member.Allowance.TokensPerWeek, person.GetProperty("budget").GetProperty("allowance").GetInt64());
        // A member in its trial week does not answer in the chat yet.
        Assert.False(person.TryGetProperty("chat", out _));

        foreach (var text in new[] { body, detail.GetRawText(), person.GetRawText() }) Assert.DoesNotContain(Commit, text);
        foreach (var missing in new[] { $"goals/{project.Id}/{goal.Key}9", $"goals/unknown/{goal.Key}", "members/prs_unknown" })
        {
            using var refused = await owner.GetAsync($"{team}/brief/{missing}");
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
            var error = await refused.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(missing.StartsWith("goals/", StringComparison.Ordinal) ? "goal-not-found" : "team-member-not-found",
                Text(error, "error"));
            Assert.False(string.IsNullOrEmpty(Text(error, "message")));
        }
    }

    [Fact]
    public async Task Only_a_person_with_the_permission_reads_the_team_and_only_an_owner_may_renew()
    {
        using var factory = BuildFactory();
        var project = RegisterAlpha(factory);
        var team = $"/api/workspaces/{project.WorkspaceId}/team-members";
        using var owner = await OwnerClientAsync(factory);
        var member = await CreateNoteTeamMember(owner, team + "/instances", new("reliability-engineer", new(TeamMemberPlaces.Project, project.Id)));
        string[] routes = ["/brief", $"/brief/members/{member.InstanceId}", $"/brief/goals/{project.Id}/ALPHA-G1"];

        using (var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false }))
        using (var product = Person(factory, "product.person", StudioRoles.Contributor, [project.Id]))
            foreach (var route in routes)
            {
                using var unknown = await anonymous.GetAsync(team + route);
                Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
                using var refused = await product.GetAsync(team + route);
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            }

        using var reader = Person(factory, "team.reader", StudioRoles.Operator, null);
        Assert.False(Team(await ReadOk(reader.GetAsync(team + "/brief"))).GetProperty("canRenew").GetBoolean());
        using var installation = await owner.GetAsync($"/api/workspaces/{InstallationModelWatch.ScopeId}/team-members/brief");
        Assert.Equal(HttpStatusCode.NotFound, installation.StatusCode);
    }

    private static HttpClient Person(WebApplicationFactory<Program> factory, string name, string role, string[]? projects)
    {
        var access = factory.Services.GetRequiredService<AccessSecurityStore>();
        var created = access.CreateUser(new CreateUserRequest(name, name, role, projects ?? ["*"], null));
        var login = access.Login(name, created.TemporaryPassword, name + "|127.0.0.1");
        access.ChangePassword(new HumanPrincipal(login.User, access.AuthenticateSession(login.SessionToken)!.Session),
            new ChangePasswordRequest(created.TemporaryPassword, "a new quiet harbour phrase!"));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={login.SessionToken}");
        return client;
    }

    private static JsonElement Team(JsonElement brief) => brief.GetProperty("team");
    private static string? Text(JsonElement row, string name) => row.TryGetProperty(name, out var value) ? value.GetString() : null;
    private static (string?, string?) States(JsonElement brief) => (Text(Team(brief), "state"), Text(Team(brief), "permission"));
}
