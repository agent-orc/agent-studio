using AgentStudio.Goals;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5291: when a goal's team lead runs, and what its answer may hold.</summary>
public sealed class TeamMemberGoalRunTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "team-member-goal-run-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Day = new(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Eight = Day.AddHours(8);
    private static readonly TeamMemberAdmissionFacts Open = new("ok", true, ["runner-a", "runner-b"], true);

    [Fact]
    public void The_day_starts_with_the_daily_run_unless_a_run_read_the_goal_in_the_hour_before()
    {
        Assert.Equal([new(Eight, TeamMemberGoalRunPolicy.Daily)],
            TeamMemberGoalRunPolicy.Schedule(Eight.AddMinutes(5), Eight, [Eight.AddMinutes(-30)], []));
        Assert.Empty(TeamMemberGoalRunPolicy.Schedule(Eight.AddMinutes(5), Eight, [],
            [Run(Eight.AddMinutes(-40), Eight.AddMinutes(-30))]));
        Assert.Equal([new(Eight, TeamMemberGoalRunPolicy.Daily)], TeamMemberGoalRunPolicy.Schedule(Eight.AddMinutes(5), Eight, [],
            [Run(Eight.AddHours(-2), Eight.AddHours(-1))]));
    }

    [Fact]
    public void Events_after_the_last_read_ask_for_one_run_an_hour_after_it_and_older_events_ask_for_none()
    {
        var read = Eight.AddMinutes(2);
        var runs = new[] { Run(Eight, read) };
        Assert.Empty(TeamMemberGoalRunPolicy.Schedule(Eight.AddMinutes(30), Eight, [Eight.AddMinutes(1)], runs));
        Assert.Equal([new(read.AddHours(1), TeamMemberGoalRunPolicy.Event)], TeamMemberGoalRunPolicy.Schedule(
            Eight.AddMinutes(50), Eight, [Eight.AddMinutes(10), Eight.AddMinutes(40)], runs));
        var late = Eight.AddHours(3);
        Assert.Equal([new(late, TeamMemberGoalRunPolicy.Event)], TeamMemberGoalRunPolicy.Schedule(
            late.AddMinutes(5), Eight, [Eight.AddMinutes(10), late, late.AddMinutes(10)], runs));
    }

    [Fact]
    public void A_refused_run_is_asked_for_again_and_no_new_run_beside_it()
    {
        var waiting = new TeamMemberGoalRunHistory(Eight, Eight, Waiting: true, TeamMemberGoalRunPolicy.Daily);
        Assert.Equal([new(Eight, TeamMemberGoalRunPolicy.Daily)], TeamMemberGoalRunPolicy.Schedule(
            Eight.AddHours(5), Eight, [Eight.AddHours(4)], [Run(Eight.AddHours(-20), Eight.AddHours(-20)), waiting]));
        // After the retry week the waiting receipt is no longer a slot; the day's run is due again.
        var weekLater = Eight.AddDays(8);
        Assert.Equal([new(weekLater, TeamMemberGoalRunPolicy.Daily)],
            TeamMemberGoalRunPolicy.Schedule(weekLater.AddMinutes(1), weekLater, [], [waiting]));
    }

    [Fact]
    public void The_daily_run_is_at_eight_in_the_workspace_time_zone()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        Assert.Equal(Day.AddDays(-1).AddHours(7), TeamMemberGoalRunPolicy.DailySlot(Day.AddHours(6.5), berlin));
        Assert.Equal(Day.AddHours(7), TeamMemberGoalRunPolicy.DailySlot(Day.AddHours(7), berlin));
        Assert.Equal(Eight, TeamMemberGoalRunPolicy.DailySlot(Day.AddHours(23), TimeZoneInfo.Utc));
    }

    [Fact]
    public void An_event_burst_produces_at_most_one_run_of_the_goal_per_hour()
    {
        var lead = Lead();
        var scheduling = new TeamMemberSchedulingService(_root);
        var events = Enumerable.Range(2, 35).Select(step => Eight.AddMinutes(5 * step)).ToArray();
        var reads = new List<DateTime>();
        for (var now = Eight; now <= Eight.AddHours(4); now = now.AddMinutes(5))
        {
            var at = now;
            var triggers = TeamMemberGoalRuns.GoalTriggers(lead, "PROJ-1", "Alpha", "AGT-G1",
                events.Where(time => time <= at).ToArray(), scheduling.Receipts("main"), at, TeamMemberGoalRunPolicy.DailySlot(at, TimeZoneInfo.Utc));
            foreach (var admitted in scheduling.Sweep("main", at, null, [lead], Triggers(lead, triggers), _ => Open)
                         .Where(receipt => receipt.State == TeamMemberOccurrenceStates.Admitted))
            {
                Assert.EndsWith("|goal|PROJ-1/AGT-G1", admitted.Key);
                Assert.True(TeamMemberGoalRunPolicy.IsGoalRun(admitted.TriggerRefs));
                var claim = scheduling.Claim("main", admitted.Key, admitted.HostId!, at, "digest", "model")!;
                scheduling.Finish("main", claim.Key, claim.HostId!, claim.ClaimToken!, true, null, 1, 1, null, finishedAt: at.AddMinutes(1));
                reads.Add(at);
            }
        }

        // The daily run at 08:00, then the burst from 08:10 to 11:00 runs once in each following hour.
        Assert.Equal([Eight, Eight.AddHours(1), Eight.AddHours(2), Eight.AddHours(3)], reads);
        Assert.All(reads.Zip(reads.Skip(1)), pair => Assert.True(pair.Second - pair.First >= TimeSpan.FromHours(1)));
    }

    [Fact]
    public void A_goal_run_never_merges_with_another_run_of_the_same_window()
    {
        var lead = Lead();
        var scheduling = new TeamMemberSchedulingService(_root);
        var at = Eight.AddMinutes(10);
        var receipts = scheduling.Sweep("main", at, null, [lead], Triggers(lead,
        [
            new(at, TeamMemberSchedulingService.ManualRunTrigger, "run-now:a"),
            new(at, TeamMemberSchedulingService.GoalRunTrigger, TeamMemberGoalRunPolicy.Ref("PROJ-1", "AGT-G1", TeamMemberGoalRunPolicy.Event)),
            new(at, TeamMemberSchedulingService.GoalRunTrigger, TeamMemberGoalRunPolicy.Ref("PROJ-1", "AGT-G2", TeamMemberGoalRunPolicy.Event)),
        ]), _ => Open);

        Assert.Equal(3, receipts.Select(receipt => receipt.Key).Distinct().Count());
        Assert.Equal(["run-now:a"], Assert.Single(receipts, receipt => !TeamMemberGoalRunPolicy.IsGoalRun(receipt.TriggerRefs)).TriggerRefs);
        Assert.Equal(["PROJ-1/AGT-G1", "PROJ-1/AGT-G2"], receipts.Where(receipt => TeamMemberGoalRunPolicy.IsGoalRun(receipt.TriggerRefs))
            .Select(receipt => TeamMemberGoalRunPolicy.Goal(Assert.Single(receipt.TriggerRefs))).Order());
        // Goal runs never become unread events of the member's own runs.
        Assert.DoesNotContain(scheduling.WithUnreadEvents(receipts[0]).UnreadEvents,
            trigger => trigger.Type == TeamMemberSchedulingService.GoalRunTrigger);
    }

    [Fact]
    public void A_goal_run_answer_becomes_the_assessment_and_one_line_per_action()
    {
        var report = new TeamMemberGoalRunReport("AGT-G1", "M1 is late: two cards wait for review.",
        [
            new("order-ready", "AGT-12", "It unblocks M1."),
            new("move-milestone", "M1", "The review queue needs a week."),
            new("request-owner-decision", "DEC-AGT-4", "Scope of M2 is open."),
            new("create-card", "Add a review checklist", "Reviews repeat the same findings."),
            new("none", null, "Nothing else is due."),
        ]);

        Assert.Null(TeamMemberGoalRunPolicy.Validate(Response(report), Ground()));
        Assert.Equal("M1 is late: two cards wait for review.\norder-ready AGT-12: It unblocks M1.\n" +
            "move-milestone M1: The review queue needs a week.\nrequest-owner-decision DEC-AGT-4: Scope of M2 is open.\n" +
            "create-card Add a review checklist: Reviews repeat the same findings.\nnone: Nothing else is due.",
            TeamMemberGoalRunPolicy.JournalText(report));
        Assert.Equal(["AGT-12", "M1", "DEC-AGT-4"], TeamMemberGoalRunPolicy.JournalRefs(report));
    }

    [Fact]
    public void A_goal_run_answer_holds_its_goal_report_and_nothing_else()
    {
        var report = new TeamMemberGoalRunReport("AGT-G1", "Running.", [new("none", "", "Nothing is due.")]);
        var ground = Ground();
        Assert.Equal("goal-run-unavailable", TeamMemberGoalRunPolicy.Validate(Response(report), null));
        Assert.Null(TeamMemberGoalRunPolicy.Validate(new TeamMemberOccurrenceResponseV1([]), null));
        Assert.Equal("goal-run-report-missing", TeamMemberGoalRunPolicy.Validate(new TeamMemberOccurrenceResponseV1([]), ground));
        Assert.Equal("goal-run-output-invalid", TeamMemberGoalRunPolicy.Validate(new TeamMemberOccurrenceResponseV1(
            [new TeamMemberItemDraftV1(TeamMemberItemKinds.ReportLine, "Line", "Body", null, [], 1, 1, 0.5, "line")]) { GoalRun = report }, ground));
        Assert.Equal("goal-run-output-invalid", TeamMemberGoalRunPolicy.Validate(Response(report) with
            { GoalDraft = new("Alpha", "Draft", "outcome", null, null) }, ground));
        Assert.Equal("goal-run-output-invalid", TeamMemberGoalRunPolicy.Validate(Response(report) with
            { GoalReports = [new("AGT-G1", "active", "steady")] }, ground));
        Assert.Equal("goal-run-output-invalid", TeamMemberGoalRunPolicy.Validate(Response(report) with { NextWakeAt = Eight }, ground));

        foreach (var invalid in new[]
        {
            report with { Key = "AGT-G2" },
            report with { Assessment = " " },
            report with { Assessment = new string('a', TeamMemberGoalRunPolicy.MaxAssessment + 1) },
            report with { IntendedActions = [new("merge-card", "AGT-1", "Not a kind.")] },
            report with { IntendedActions = [new("order-ready", null, "A target is required.")] },
            report with { IntendedActions = [new("order-ready", "AGT-1", "Two\nlines.")] },
            report with { IntendedActions = [new("order-ready", new string('k', TeamMemberGoalRunPolicy.MaxTarget + 1), "Too long.")] },
            report with { IntendedActions = Enumerable.Repeat(new TeamMemberGoalRunAction("none", null, "Nothing."), TeamMemberGoalRunPolicy.MaxActions + 1).ToArray() },
        })
            Assert.Equal("goal-run-report-invalid", TeamMemberGoalRunPolicy.Validate(Response(invalid), ground));

        // The longest valid answer still fits one journal entry.
        var longest = new TeamMemberGoalRunReport("AGT-G1", new string('a', TeamMemberGoalRunPolicy.MaxAssessment),
            Enumerable.Repeat(new TeamMemberGoalRunAction("request-owner-decision", new string('t', TeamMemberGoalRunPolicy.MaxTarget),
                new string('r', TeamMemberGoalRunPolicy.MaxReason)), TeamMemberGoalRunPolicy.MaxActions).ToArray());
        Assert.Null(TeamMemberGoalRunPolicy.Validate(Response(longest), ground));
    }

    [Fact]
    public void Grounds_drop_the_oldest_journal_entries_then_the_last_cards_until_they_fit()
    {
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var journal = Enumerable.Range(0, 20).Select(index => new GoalJournalEntry($"entry:{index:D12}", Eight.AddMinutes(-index),
            "@wren-ops", "team-member", GoalJournalKinds.TeamLeadReport, new string('j', 400), [])).ToArray();
        var cards = Enumerable.Range(1, 40).Select(index => new TeamMemberGoalRunCard($"AGT-{index}", new string('c', 160), "3-progress", null)).ToArray();
        var heavy = Ground() with { Journal = journal, Cards = cards };
        Assert.True(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(heavy, json).Length > TeamMemberGoalRunPolicy.MaxGroundBytes);

        var fitted = TeamMemberGoalRuns.Fit(heavy, json)!;
        Assert.InRange(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(fitted, json).Length, 1, TeamMemberGoalRunPolicy.MaxGroundBytes);
        Assert.Equal(journal.Take(fitted.Journal.Count).Select(entry => entry.Id), fitted.Journal.Select(entry => entry.Id));
        Assert.True(fitted.Journal.Count == 0 || fitted.Cards.Count == cards.Length);
        var light = Ground();
        Assert.Same(light, TeamMemberGoalRuns.Fit(light, json));
        Assert.Null(TeamMemberGoalRuns.Fit(Ground() with { Title = new string('t', TeamMemberGoalRunPolicy.MaxGroundBytes) }, json));
    }

    [Fact]
    public void Only_a_trigger_ref_that_names_one_goal_marks_a_goal_run()
    {
        var reference = TeamMemberGoalRunPolicy.Ref("PROJ-002", "AGT-G12", TeamMemberGoalRunPolicy.Daily);
        Assert.Equal("goal.run:PROJ-002/AGT-G12@daily", reference);
        Assert.Equal("PROJ-002/AGT-G12", TeamMemberGoalRunPolicy.Goal(reference));
        Assert.True(TeamMemberGoalRunPolicy.IsGoalRun([reference, TeamMemberGoalRunPolicy.Ref("PROJ-002", "AGT-G12", "event")]));
        Assert.False(TeamMemberGoalRunPolicy.IsGoalRun([reference, "cadence"]));
        Assert.False(TeamMemberGoalRunPolicy.IsGoalRun([]));
        Assert.Null(TeamMemberGoalRunPolicy.Goal("goal.run:PROJ-002/AGT-12@daily"));
        Assert.Null(TeamMemberGoalRunPolicy.Goal("goal.run:PROJ-002/AGT-G12@weekly"));
    }

    private static TeamMemberGoalRunHistory Run(DateTime window, DateTime read) =>
        new(window, read, Waiting: false, TeamMemberGoalRunPolicy.Daily);

    private static TeamMemberOccurrenceResponseV1 Response(TeamMemberGoalRunReport report) => new([]) { GoalRun = report };

    private static TeamMemberGoalRunGround Ground() => new("PROJ-1", "Alpha", "AGT-G1", "Ship the beta", GoalModes.Shadow,
        null, null, new("AGT-G1", "running", "Q1", [], null, null, null, null, Eight), [], [], [], [], null);

    private static IReadOnlyDictionary<string, IReadOnlyList<TeamMemberTrigger>> Triggers(TeamMemberActivationV1 lead,
        IReadOnlyList<TeamMemberTrigger> triggers) =>
        new Dictionary<string, IReadOnlyList<TeamMemberTrigger>> { [lead.InstanceId ?? lead.TeamMemberId] = triggers };

    /// <summary>A lead activated after the day's cadence, so only goal runs are due in the window under test.</summary>
    private static TeamMemberActivationV1 Lead()
    {
        var descriptor = new TeamMemberCatalogue().Find("operations-warden")!.Descriptor;
        return new TeamMemberActivationV1(descriptor.Id, TeamMemberSources.Catalogue, TeamMemberStates.Active, 1,
            descriptor.Revision, TeamMemberDescriptorDigest.Compute(descriptor), descriptor,
            new TeamMemberActivationSettingsV1(null, null, null), descriptor.Attributes, descriptor.Budget with { SessionsPerWeek = 50 },
            descriptor.Scope, descriptor.Operations, Eight.AddMinutes(-30), "owner", Eight.AddMinutes(-20),
            null, null, []) { RoleId = descriptor.Id, Handle = "@wren-ops" };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
