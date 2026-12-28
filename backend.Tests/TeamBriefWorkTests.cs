using System.Text;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Goals;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the step dates are texts that come back as written; every "now" is the test clock.
/// <summary>AGT-5418: what <c>/team-members/brief?view=work</c> adds for the Work tab of the Team page.</summary>
public sealed class TeamBriefWorkTests : TeamMemberEndpointsTests
{
    private static readonly Dictionary<string, IReadOnlyList<TeamMemberTrigger>> NoTriggers = [];

    [Fact]
    public async Task Without_the_view_the_answer_has_only_the_fields_of_the_phone()
    {
        using var factory = BuildFactory();
        var (project, team, owner, member) = await TeamOfOne(factory);
        using var client = owner;
        AddGoal(factory, project, member, "A new version every day", 2);
        Publish(factory, project, member, "run-1");
        var plain = await ReadOk(owner.GetAsync(team + "/brief"));
        foreach (var other in new[] { "?view=", "?view=people" })
            Assert.Equal(plain.GetRawText(), (await ReadOk(owner.GetAsync(team + "/brief" + other))).GetRawText());

        Assert.Equal(["team", "goals", "members", "activity"], Names(plain));
        Assert.Equal(["project", "projectName", "key", "title", "kind", "state", "steps", "stepsDone", "next", "responsible", "since"],
            Names(plain.GetProperty("goals")[0]));
        Assert.Equal(["at", "member", "text"], Names(plain.GetProperty("activity")[0]));
        var work = await ReadOk(owner.GetAsync(team + "/brief?view=work"));
        Assert.Equal(["team", "goals", "members", "activity", "today", "proposalsOpen", "week", "next"], Names(work));
        // The fields both answers have are the same.
        Assert.Equal(plain.GetProperty("members").GetRawText(), work.GetProperty("members").GetRawText());
        Assert.Equal(plain.GetProperty("team").GetRawText(), work.GetProperty("team").GetRawText());
    }

    [Fact]
    public async Task A_failed_session_says_why_and_when_the_next_try_is_and_a_run_that_never_started_is_no_activity()
    {
        using var factory = BuildFactory();
        var (project, team, owner, member) = await TeamOfOne(factory);
        using var client = owner;
        var scheduling = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        var now = Now;
        var admitted = Admit(scheduling, project, member, TeamMemberSchedulingService.ManualRunTrigger, "asked");

        // Admitted and planned sessions did not run.
        var planned = await Work(owner, team);
        Assert.Equal((0, 0), (planned.GetProperty("activity").GetArrayLength(), planned.GetProperty("today").GetInt32()));

        var claim = scheduling.Claim(project.WorkspaceId, admitted.Key, "runner", now, "digest", "model")!;
        var running = (await Work(owner, team)).GetProperty("next")[0];
        Assert.Equal((member.InstanceId, true, TeamBriefSessionKinds.Asked, project.DisplayName), (Text(running, "member"),
            running.GetProperty("running").GetBoolean(), Text(running, "kind"), Text(running, "target")));

        // The phone names the session beside the member (AGT-5593).
        var busy = (await ReadOk(owner.GetAsync(team + "/brief"))).GetProperty("members")[0].GetProperty("session");
        Assert.Equal((TeamBriefSessionKinds.Asked, project.DisplayName), (Text(busy, "kind"), Text(busy, "target")));

        Assert.NotNull(scheduling.Finish(project.WorkspaceId, claim.Key, "runner", claim.ClaimToken!, false,
            "team-member-session-timeout", 100, 20, null, finishedAt: now.AddMinutes(5)));
        _clock.Advance(TimeSpan.FromMinutes(10));
        var work = await Work(owner, team);
        var row = Assert.Single(work.GetProperty("activity").EnumerateArray());
        Assert.Equal((TeamBriefOutcomes.Failed, "The session took too long.", "Could not finish the session a person asked for."),
            (Text(row, "result"), Text(row, "reason"), Text(row, "text")));
        var next = work.GetProperty("next").EnumerateArray().First();
        Assert.False(next.GetProperty("running").GetBoolean());
        Assert.Equal(next.GetProperty("at").GetDateTime(), row.GetProperty("nextTryAt").GetDateTime());
        Assert.Equal(1, work.GetProperty("today").GetInt32());
        Assert.DoesNotContain("team-member-session-timeout", work.GetRawText());
        // The phone still shows results only.
        var phone = await ReadOk(owner.GetAsync(team + "/brief"));
        Assert.Equal(0, phone.GetProperty("activity").GetArrayLength());
        Assert.False(phone.GetProperty("members")[0].TryGetProperty("session", out _));

        // The next local day starts a new count; the workspace is in UTC here.
        _clock.SetUtcNow(new DateTimeOffset(now.Date.AddDays(1).AddMinutes(1), TimeSpan.Zero));
        using var later = await OwnerClientAsync(factory);
        Assert.Equal(0, (await Work(later, team)).GetProperty("today").GetInt32());
    }

    [Fact]
    public async Task A_run_a_person_asked_for_is_next_before_a_sweep_plans_it()
    {
        using var factory = BuildFactory();
        var (project, team, owner, member) = await TeamOfOne(factory);
        using var client = owner;
        using var accepted = await owner.PostAsync($"{team}/{member.InstanceId}/run-now", null);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, accepted.StatusCode);

        var next = (await Work(owner, team)).GetProperty("next")[0];
        Assert.Equal((member.InstanceId, Now, false, TeamBriefSessionKinds.Asked, project.DisplayName), (Text(next, "member"),
            next.GetProperty("at").GetDateTime(), next.GetProperty("running").GetBoolean(), Text(next, "kind"), Text(next, "target")));
    }

    [Fact]
    public async Task Goals_name_their_people_steps_and_last_report_and_plan_a_daily_check()
    {
        using var factory = BuildFactory();
        var (project, team, owner, member) = await TeamOfOne(factory);
        using var client = owner;
        var key = AddGoal(factory, project, member, "A new version every day", 2);
        var goals = factory.Services.GetRequiredService<GoalService>();
        Assert.True(goals.ReachMilestone(project.Id, key, "M1", new(null), null).Success);
        factory.Services.GetRequiredService<GoalJournalStore>().Append(project.Id, key, Now, member.Handle!, "team-member",
            GoalJournalKinds.TeamLeadReport, string.Join(' ', Enumerable.Repeat("The night check runs again and stays stable", 12)) + ".\ncreate-card AGT-12: x");
        _clock.Advance(TimeSpan.FromMinutes(1));

        var work = await Work(owner, team);
        var goal = Assert.Single(work.GetProperty("goals").EnumerateArray());
        Assert.False(goal.TryGetProperty("responsible", out _));
        Assert.Equal(("Quinn", "Step 2"), (Text(goal.GetProperty("lead"), "name"), Text(goal, "next")));
        Assert.Equal(member.InstanceId, Text(goal.GetProperty("lead"), "member"));
        Assert.Equal([("Step 1", "2026-12-01", "reached"), ("Step 2", "2026-12-02", "planned")], goal.GetProperty("stepList").EnumerateArray()
            .Select(step => (Text(step, "title"), Text(step, "due"), Text(step, "state"))));
        var report = goal.GetProperty("lastReport");
        Assert.Equal("Quinn", Text(report, "by"));
        Assert.InRange(Text(report, "text")!.Length, 100, 240);
        Assert.DoesNotContain("create-card", Text(report, "text"));
        Assert.Equal(TeamBriefOutcomes.NothingToDo, Text(work.GetProperty("activity")[0], "result"));

        var next = work.GetProperty("next").EnumerateArray().ToArray();
        Assert.InRange(next.Length, 1, 8);
        var check = next.First(session => Text(session, "kind") == TeamBriefSessionKinds.GoalCheck);
        Assert.Equal(("A new version every day", new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc)),
            (Text(check, "target"), check.GetProperty("at").GetDateTime()));
        Assert.Equal(next.Select(session => session.GetProperty("at").GetDateTime()).Order(), next.Select(session => session.GetProperty("at").GetDateTime()));
    }

    [Fact]
    public async Task Only_the_phone_gets_the_ids_of_what_a_goal_waits_for()
    {
        using var factory = BuildFactory();
        var (project, team, owner, member) = await TeamOfOne(factory);
        using var client = owner;
        var key = AddGoal(factory, project, member, "A new version every day", 1);
        Assert.False((await ReadOk(owner.GetAsync(team + "/brief"))).GetProperty("goals")[0].TryGetProperty("waitsForKeys", out _));
        var decision = factory.Services.GetRequiredService<StudioDecisionStore>().Create("goal-wait", project.Id, "Which host runs the check?", [],
            new StudioDecisionPlaces { GoalKeys = [key], CardKeys = ["AGT-12"] },
            new StudioDecisionStep("model-requested", Now, StudioDecisionStatuses.Open, null, null, []))!;

        var phone = (await ReadOk(owner.GetAsync(team + "/brief"))).GetProperty("goals")[0];
        Assert.Equal("Which host runs the check?", Text(phone, "waitsFor"));
        Assert.Equal([decision, "AGT-12"], phone.GetProperty("waitsForKeys").EnumerateArray().Select(id => id.GetString()));
        var work = (await Work(owner, team)).GetProperty("goals")[0];
        Assert.Equal("Which host runs the check?", Text(work, "waitsFor"));
        Assert.False(work.TryGetProperty("waitsForKeys", out _));
    }

    [Theory]
    [InlineData(null, TeamBriefOutcomes.WaitsForYou, 1)]
    [InlineData("accepted", TeamBriefOutcomes.Accepted, 0)]
    [InlineData("rejected", TeamBriefOutcomes.Rejected, 0)]
    public async Task A_result_says_what_became_of_its_proposal(string? decision, string outcome, int open)
    {
        using var factory = BuildFactory();
        var (project, team, owner, member) = await TeamOfOne(factory);
        using var client = owner;
        var items = factory.Services.GetRequiredService<TeamMemberItemStore>();
        var item = items.Upsert(project.WorkspaceId, member.TeamMemberId, member.RoleId!, "run-1",
            new("proposal", "Check the backup", "Every night.", project.Id, [new("case:checks")], 3, 3, .8, "backup"), 0, Now);
        if (decision is not null) Assert.NotNull(items.RecordDecision(project.WorkspaceId, item.Id, decision, "Because.", Now));
        Publish(factory, project, member, "run-1");
        Publish(factory, project, member, "run-2", minutes: -1);

        var work = await Work(owner, team);
        Assert.Equal([outcome, TeamBriefOutcomes.NothingToDo], work.GetProperty("activity").EnumerateArray().Select(row => Text(row, "result")));
        Assert.Equal(open, work.GetProperty("proposalsOpen").GetInt32());
        Assert.True(work.GetProperty("week").GetProperty("limit").GetInt64() > 0);
    }

    [Fact]
    public void Thirty_members_and_twenty_goals_with_twenty_steps_stay_below_60_KB()
    {
        var at = Now;
        // Umlauts need two bytes, so a limit in characters alone would not hold.
        string Words(int length) => string.Concat(Enumerable.Repeat("größer ", length / 7 + 1))[..length];
        string Id(int index) => "prs_" + index.ToString("x32");
        TeamBriefPerson Person(int index) => new("Maximiliane " + index);
        var answer = new TeamBriefResponse(
            new("partly-working", at, TeamStopReasons.PermissionEnded, at, "ending", TeamGrantDurations.UntilEnded, true, 30, 20),
            Enumerable.Range(0, 20).Select(goal => new TeamBriefGoal("PROJ-002", "Agent Studio", "AGT-G" + goal, Words(120), "goal", "waiting-for-owner")
            {
                Steps = 20, StepsDone = 3, Next = Words(120), WaitsFor = Words(120), Since = at, Lead = Person(goal) with { Member = Id(goal) },
                Contributors = Enumerable.Range(0, 5).Select(Person).ToArray(), Due = "2027-01-10",
                StepList = Enumerable.Range(0, GoalContracts.MaxMilestones).Select(_ => new TeamBriefStep(Words(120), "2027-01-10", "planned")).ToArray(),
                LastReport = new(at, "Maximiliane", Words(TeamBriefText.ReportLimit)),
            }).ToArray(),
            Enumerable.Range(0, 30).Select(member => new TeamBriefMember(Id(member), "Maximiliane " + member, "Reliability engineer", "operations", "working")
                { LastRun = new(at, Words(200)), NextRunAt = at }).ToArray(),
            Enumerable.Range(0, 20).Select(row => new TeamBriefResult(at, Id(row), Words(200))
            {
                Target = new("document", Words(120), "PROJ-002", "AGT-W" + row) { Id = "a-long-document-id-" + row }, Result = TeamBriefOutcomes.Failed,
                Reason = "The permission or the settings of the member changed during the session.", NextTryAt = at,
            }).ToArray())
        {
            Today = 12, ProposalsOpen = 3, Week = new(1_000_000, 4_000_000),
            Next = Enumerable.Range(0, 8).Select(row => new TeamBriefSession(Id(row), at, false, "regular-look") { Target = Words(120) }).ToArray(),
        };

        var bytes = TeamBriefWire.WriteWork(answer);
        Assert.InRange(bytes.Length, 1, 59_999);
        var read = JsonDocument.Parse(Encoding.UTF8.GetString(bytes)).RootElement;
        Assert.Equal((20, 30, 20, 8), (read.GetProperty("goals").GetArrayLength(), read.GetProperty("members").GetArrayLength(),
            read.GetProperty("activity").GetArrayLength(), read.GetProperty("next").GetArrayLength()));
        // The phone has its own fields and a smaller limit.
        var phone = answer with
        {
            Goals = answer.Goals.Select((goal, index) => goal with
            {
                Lead = null, Contributors = null, Due = null, StepList = null, LastReport = null, WaitsForKeys = ["DEC-AGT-1234", "AGT-12345"],
                Responsible = new("@maximiliane-" + index, "Maximiliane " + index, "reliability-engineer", true) { InstanceId = Id(index) },
            }).ToArray(),
            Members = answer.Members.Select(member => member with { Session = new(at, TeamBriefSessionKinds.RegularLook) { Target = Words(120) } }).ToArray(),
            Today = null, ProposalsOpen = null, Week = null, Next = null,
        };
        Assert.InRange(TeamBriefWire.Write(phone).Length, 1, 39_999);
        Assert.All(read.GetProperty("goals").EnumerateArray(), goal => Assert.Equal(20, goal.GetProperty("stepList").GetArrayLength()));
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private async Task<(ProjectRecord Project, string Team, HttpClient Owner, TeamMemberActivationV1 Member)> TeamOfOne(WebApplicationFactory<Program> factory)
    {
        var project = RegisterAlpha(factory);
        var team = $"/api/workspaces/{project.WorkspaceId}/team-members";
        var owner = await OwnerClientAsync(factory);
        var member = await CreateNoteTeamMember(owner, team + "/instances",
            new("reliability-engineer", new(TeamMemberPlaces.Project, project.Id), "Quinn"));
        return (project, team, owner, member);
    }

    private static TeamMemberOccurrenceReceipt Admit(TeamMemberSchedulingService scheduling, ProjectRecord project,
        TeamMemberActivationV1 member, string kind, string reference, DateTime? at = null)
    {
        var now = at ?? member.ActivatedAt;
        return Assert.Single(scheduling.Sweep(project.WorkspaceId, now, null, [member],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(NoTriggers) { [member.InstanceId!] = [new(now, kind, reference)] },
            _ => new("ok", true, ["runner"], true)));
    }

    private void Publish(WebApplicationFactory<Program> factory, ProjectRecord project, TeamMemberActivationV1 member, string run, int minutes = 0)
        => factory.Services.GetRequiredService<TeamMemberReportStore>().SaveCompleted(project.WorkspaceId,
            DepartmentReportTests.Report(run, member.InstanceId!, _clock.GetUtcNow().AddMinutes(minutes), 1));

    /// <summary>An active goal the member leads, with steps from 1 December on.</summary>
    private static string AddGoal(WebApplicationFactory<Program> factory, ProjectRecord project, TeamMemberActivationV1 lead, string title, int steps)
    {
        var services = factory.Services;
        services.GetRequiredService<StudioDataRepository>().Write(null, new Dictionary<string, string?>
        {
            [new TeamScope(project.WorkspaceId, project.Id).Path] = JsonSerializer.Serialize(
                new TeamDefinition(1, [lead.InstanceId!], [], []), TeamDefinition.Json),
        }, StudioDataAuthor.Studio, "Define goal team");
        var goals = services.GetRequiredService<GoalService>();
        GoalView Done(GoalWriteResult result) => result.Success ? result.Goal! : throw new InvalidOperationException(result.Error);
        var goal = Done(goals.Create(project.Id, new CreateGoalRequest { Type = "outcome", Title = title, Owner = lead.Handle,
            HumanOwner = "human-1", Team = "project", TeamLeadRole = lead.RoleId }));
        for (var step = 1; step <= steps; step++)
            Done(goals.AddMilestone(project.Id, goal.Key, new("Step " + step, $"2026-12-{step:00}", [], null), null));
        Done(goals.Move(project.Id, goal.Key, new MoveGoalRequest { To = "active", Reason = "Start." }));
        return goal.Key;
    }

    private static Task<JsonElement> Work(HttpClient client, string team) => ReadOk(client.GetAsync(team + "/brief?view=work"));
    private static string[] Names(JsonElement row) => row.EnumerateObject().Select(property => property.Name).ToArray();
    private static string? Text(JsonElement row, string name) => row.TryGetProperty(name, out var value) ? value.GetString() : null;
}
