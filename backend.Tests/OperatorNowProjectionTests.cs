using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Operator;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5398: the pure rules behind <c>GET /api/operator/now</c>.</summary>
public sealed class OperatorNowProjectionTests
{
    // clock-independent: every comparison uses this fixed value.
    private static readonly DateTime Now = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    [Theory]
    [InlineData("2026-10-27T10:00:00Z", "2026-10-25", 25, "2026-10-24T22:00:00Z")]
    [InlineData("2026-03-31T10:00:00Z", "2026-03-29", 23, "2026-03-28T23:00:00Z")]
    public void Day_of_a_clock_change_keeps_its_local_bounds(string at, string day, int hours, string startsAt)
    {
        var start = DateTime.Parse(startsAt).ToUniversalTime();
        var days = OperatorNowProjection.Days(DateTime.Parse(at).ToUniversalTime(), Berlin);
        Assert.Equal(7, days.Count);
        for (var index = 1; index < days.Count; index++) Assert.Equal(days[index - 1].EndUtc, days[index].StartUtc);
        var changed = Assert.Single(days, row => row.Date == DateOnly.Parse(day));
        Assert.Equal(start, changed.StartUtc);
        Assert.Equal(TimeSpan.FromHours(hours), changed.EndUtc - changed.StartUtc);

        var finished = OperatorNowProjection.Finished(days,
            [start.AddSeconds(-1), start, start.AddHours(hours).AddSeconds(-1), start.AddHours(hours)]);
        Assert.Equal(2, finished.Single(row => row.Date == day).Finished);
        Assert.Equal(4, finished.Sum(row => row.Finished));
    }

    [Fact]
    public void Coding_review_and_merge_are_told_apart_and_idle_cards_do_not_run()
    {
        var entered = Now.AddMinutes(-30);
        TaskInfo Card(string state) => new() { Id = "c", Key = "A-1", Title = "Card", State = state, EnteredLaneAt = entered };
        NowRunningCard? Run(TaskInfo task, TaskLiveStatus? live = null, PipelineExecutionRecord? record = null)
            => OperatorNowProjection.Running(new(task, "Alpha", live, record), Now);
        TaskLiveStatus Queue(string state, DateTime? since = null, string? code = null)
            => new() { Queue = new TaskLiveQueue { Kind = "review", State = state, Since = since, ReasonCode = code } };

        var coding = Run(Card(TaskStates.Progress))!;
        Assert.Equal(("coding", 30), (coding.Step, coding.Minutes));
        Assert.Null(Run(Card(TaskStates.Progress) with { SteerPendingSince = Now }));
        Assert.Null(Run(Card(TaskStates.Progress) with { Phase = LifecyclePhases.QuotaWaiting }));
        Assert.Null(Run(Card(TaskStates.Progress) with { QuotaWait = new("claude", Now, Now.AddHours(1), 5, "quota") }));
        Assert.Null(Run(Card(TaskStates.Progress) with { CauseWait = new("cause", "print", "class", Now, "reason") }));
        Assert.Null(Run(Card(TaskStates.Progress) with { OperatorPark = new() }));
        Assert.Null(Run(Card(TaskStates.Ready)));
        // Two ready cards, one idle card and one running card; the parked card counts nowhere.
        Assert.Equal(3, OperatorNowProjection.Waiting(2, [Card(TaskStates.Progress), Card(TaskStates.AutoReview),
            Card(TaskStates.Progress) with { OperatorPark = new() }], running: 1));

        var record = new PipelineExecutionRecord { Steps =
        [
            new() { StepId = "core", Kind = StepKind.Core, StartedAt = Now.AddMinutes(-90), CompletedAt = Now.AddMinutes(-31) },
            new() { StepId = "aspect", Kind = StepKind.Module, StartedAt = Now.AddMinutes(-20), CompletedAt = Now.AddMinutes(-8) },
        ] };
        var review = Run(Card(TaskStates.AutoReview), Queue(TaskLiveQueueStates.Reviewing, Now.AddMinutes(-6)), record)!;
        Assert.Equal(("review", 6), (review.Step, review.Minutes));
        Assert.Equal([new("coding", Now.AddMinutes(-90), Now.AddMinutes(-31)), new("review", Now.AddMinutes(-6), null)], review.Steps);
        Assert.Null(Run(Card(TaskStates.AutoReview), Queue(TaskLiveQueueStates.Queued)));
        Assert.Null(Run(Card(TaskStates.AutoReview), Queue(TaskLiveQueueStates.Stalled)));
        Assert.Null(Run(Card(TaskStates.AutoReview)));

        var merge = Run(Card(TaskStates.AutoReview), Queue(TaskLiveQueueStates.Integration), record)!;
        Assert.Equal(("merge", 8), (merge.Step, merge.Minutes));
        Assert.Null(Run(Card(TaskStates.AutoReview), Queue(TaskLiveQueueStates.Integration, code: "integration-conflict-hold")));
        var step = new TaskLiveStatus { ActiveStep = new TaskLiveStep
            { StepId = PipelineCatalogue.MergeIntoDevelopStepId, StartedAt = Now.AddMinutes(-2) } };
        Assert.Equal(("merge", 2), Run(Card(TaskStates.AutoReview), step) is { } merging ? (merging.Step, merging.Minutes) : default);
    }

    [Fact]
    public void Problems_are_plain_worst_first_and_at_most_three()
    {
        OperatorAttentionItem Item(string type, string? project = null, string? card = null)
            => new(type, type, project, card, [], "ingest sha 0542d1af8b3 in 4-auto-review", Now, [], []);
        NowHealth Health(IEnumerable<OperatorAttentionItem> items, NowHostFacts? hosts = null, bool stalled = false, int ready = 0)
            => OperatorNowProjection.Health(items, hosts, stalled, ready, name => name.ToUpperInvariant());

        Assert.Equal("good", Health([]).State);
        // Decisions and a card's own quota wait belong to other pages.
        Assert.Equal("good", Health([Item(OperatorDecisionTypes.HumanReviewReady, "alpha", "A-1"),
            Item(OperatorDecisionTypes.QuotaExhausted, "alpha", "A-1")]).State);

        var busy = Health([Item(OperatorDecisionTypes.ProgressIdleWithReady)], new(2, 2, 2, 2), ready: 4);
        Assert.Equal("slow", busy.State);
        Assert.Equal(new NowProblem("slow", "New cards wait: the server is busy.", "#/workspace/settings/environment"),
            Assert.Single(busy.Problems));
        Assert.Equal("good", Health([], new(2, 2, 2, 2), ready: 0).State);
        Assert.Equal("good", Health([], new(2, 2, 1, 1), ready: 4).State);
        Assert.Equal("good", Health([], new(0, 0, 0, 0), ready: 4).State);
        Assert.Equal("broken", Health([], new(1, 0, 0, 0), ready: 4).State);

        var many = Health([Item(OperatorDecisionTypes.HostDiskPressure), Item(OperatorDecisionTypes.HostDiskPressure),
            Item(OperatorDecisionTypes.BatchGateStuck), Item(OperatorDecisionTypes.EnvironmentIncidentOpen, "alpha", "A 1")], stalled: true);
        Assert.Equal("broken", many.State);
        Assert.Equal(["An app of ALPHA is not reachable.", "The Studio answers slowly right now.",
            "Finished work waits: its tests do not move on."], many.Problems.Select(row => row.Text));
        Assert.Equal("#/tasks/A%201", many.Problems[0].Target);
    }

    [Theory]
    [InlineData(OperatorDecisionTypes.EnvironmentIncidentOpen, "broken", "An app is not reachable.")]
    [InlineData(OperatorDecisionTypes.ServerCheckoutDamaged, "broken", "The code on the server is damaged.")]
    [InlineData(OperatorDecisionTypes.GateHostUnreachable, "broken", "Tests stand still: their server does not answer.")]
    [InlineData(OperatorDecisionTypes.PostMergeRedIncident, "broken", "The newest code fails its tests.")]
    [InlineData(OperatorDecisionTypes.PushBlocked, "slow", "Finished work waits: it could not be saved to the code store.")]
    [InlineData(OperatorDecisionTypes.BatchRunningWithoutGate, "slow", "Finished work waits: its tests do not move on.")]
    [InlineData(OperatorDecisionTypes.ProgressIdleWithReady, "slow", "New cards wait: nobody picks them up.")]
    [InlineData(OperatorDecisionTypes.ReviewRetrySchedulerStalled, "slow", "Reviews wait: a stopped review does not start again.")]
    [InlineData(OperatorDecisionTypes.BackendStalled, "slow", "A server needs attention.")]
    [InlineData(OperatorDecisionTypes.HostDiskPressure, "slow", "A server has little free space left.")]
    [InlineData(OperatorDecisionTypes.QuotaExhausted, "slow", "An AI subscription is used up.")]
    public void Each_installation_problem_has_its_sentence_and_level(string type, string level, string text)
    {
        var health = OperatorNowProjection.Health([new(type, type, null, null, [], "raw text", Now, [], [])],
            null, stalled: false, ready: 0, name => name);
        var problem = Assert.Single(health.Problems);
        Assert.Equal((level, level, text), (health.State, problem.Level, problem.Text));
        Assert.StartsWith("#/", problem.Target);
    }

    [Fact]
    public void Hosts_that_leave_are_not_missed_and_a_closed_load_gate_is_overload()
    {
        RunnerCapabilitySnapshotDto Host(string id) => new(id, id, "physical-" + id, "instance", "1", 1, "active", Now, Now,
            new("physical-" + id, "open", null, null, null, null),
            [new(CapabilityProtocol.CodingExecutor, "runtime", "ready", "healthy", null, Now, Now.AddMinutes(10), true,
                null, null, null, null, 0, null, null, null, [], [])],
            new(Now, 20, null, null, null, null, null, null, null, null, null, 8, 0),
            RuntimeCapacity: new("physical-" + id, 2, 80, "balanced", 3, Now),
            EffectiveMaxParallelism: 2, RuntimeCapacityAppliedVersion: 3, RoleMaxParallelism: 2);
        var open = Host("open");
        var busy = Host("busy");
        busy = busy with { Telemetry = busy.Telemetry! with { ClaimLoadGate = new("closed", 5, 4, 100, Now, 0) } };
        var silent = Host("silent") with { LastSeenAt = Now.AddHours(-1) };

        Assert.Equal(new NowHostFacts(0, 0, 0, 0), OperatorNowProjection.Hosts(Now, [], []));
        Assert.Equal(new NowHostFacts(3, 2, 1, 1), OperatorNowProjection.Hosts(Now, [], [open, busy, silent]));
        foreach (var leaving in new[]
        {
            new ClientIdentity { Id = "SILENT", Kind = ClientIdentityKind.Retired },
            new ClientIdentity { Id = "silent", RetireRequestedAt = Now },
            new ClientIdentity { Id = "silent", DrainRequestedAt = Now },
        })
            Assert.Equal(new NowHostFacts(0, 0, 0, 0), OperatorNowProjection.Hosts(Now, [leaving], [silent]));

        // Closed for another reason than load.
        Assert.Equal("New cards wait: the server takes no new work right now.",
            Assert.Single(OperatorNowProjection.Health([], new(1, 1, 1, 0), false, 1, name => name).Problems).Text);
        Assert.True(OperatorNowProjection.Stalled([Now.AddHours(-1), Now.AddMinutes(-5)], Now));
        Assert.False(OperatorNowProjection.Stalled([Now.AddMinutes(-6)], Now));
        Assert.False(OperatorNowProjection.Stalled([], Now));
    }

    [Fact]
    public void A_card_is_finished_at_its_last_real_completion_or_its_lane_entry()
    {
        var entered = Now.AddHours(-1);
        var anchor = Now.AddDays(-2);
        TaskInfo Card(string state) => new() { Id = "c", Key = "A-1", State = state, EnteredLaneAt = entered };
        var none = CompletionAnchors.Find([]);
        var real = CompletionAnchors.Find([new() { Ts = anchor, Kind = TimelineEventKinds.LaneChanged,
            Details = new() { ["to"] = TaskStates.Completed } }]);

        Assert.Equal(anchor, CompletionAnchors.CompletedAt(Card(TaskStates.Completed), real));
        Assert.Equal(anchor, CompletionAnchors.CompletedAt(Card(TaskStates.Archive), real));
        Assert.Equal(entered, CompletionAnchors.CompletedAt(Card(TaskStates.Completed), none));
        Assert.Null(CompletionAnchors.CompletedAt(Card(TaskStates.Completed) with { EnteredLaneAt = default }, none));
        Assert.Null(CompletionAnchors.CompletedAt(Card(TaskStates.Archive), none));
        Assert.Null(CompletionAnchors.CompletedAt(Card(TaskStates.Progress), real));
    }

    [Theory]
    [InlineData("1.4.0", "1.4.0")]
    [InlineData("1.4.0-g0542d1af8", "1.4.0")]
    [InlineData("1.4.0+0542d1af8b3c", "1.4.0")]
    [InlineData("20261127", "20261127")]
    [InlineData("0542d1af8", null)]
    [InlineData("unknown", null)]
    public void Version_name_carries_no_commit_hash(string version, string? expected)
        => Assert.Equal(expected, OperatorNowProjection.VersionName(version, "0542d1af8b3c210ce34256880d029b958b7867bb"));

    [Fact]
    public void Version_is_unhealthy_only_when_its_own_switch_or_checks_failed()
    {
        var live = new InstanceReleaseView("r1", "1.4.0", "aaa", Now.AddHours(-3), [], true, false, new Dictionary<string, string>());
        NowVersion Read(string commit, string state, params InstanceDeployStep[] steps) => OperatorNowProjection.Version(
            new InstanceDeployView("alpha", "p", "Production", live, new InstanceDeployRunView("run", "r", "v", commit, state, Now, null,
                Now, null, null, new Dictionary<string, string>(), steps, false, null), [], null, null, null, 30), "0.1", "bbb");
        var brokenSwitch = new InstanceDeployStep { Name = "server_switch", Kind = InstanceDeployStepKinds.ServerSwitch, State = "failed" };

        Assert.Equal(new NowVersion("1.4.0", Now.AddHours(-3), true), Read("aaa", InstanceDeployStates.Succeeded));
        Assert.False(Read("aaa", InstanceDeployStates.Failed).Healthy);
        Assert.Null(Read("ccc", InstanceDeployStates.Running).Healthy);
        Assert.True(Read("ccc", InstanceDeployStates.Failed).Healthy);
        Assert.False(Read("ccc", InstanceDeployStates.Failed, brokenSwitch).Healthy);
        Assert.Equal(new NowVersion("0.1", null, null), OperatorNowProjection.Version(null, "0.1", "bbb"));
    }

    [Fact]
    public void Subscriptions_show_the_fullest_current_week_per_provider()
    {
        QuotaSnapshot Snapshot(string cli, double used, string label = "Weekly", int ageMinutes = 1, string? error = null) => new()
        {
            CliType = cli, FetchedAt = Now.AddMinutes(-ageMinutes), Error = error,
            Windows = [new QuotaWindow { Label = label, UsedPct = used, ResetAt = Now.AddDays(2) }],
        };
        var report = new QuotaReport { TtlSeconds = 600, Snapshots =
        [
            Snapshot("claude", 10), Snapshot("claude", 42.4), Snapshot("claude", 99, "5-hour"),
            Snapshot("codex", 80, ageMinutes: 11), Snapshot("gemini", 5, error: "signed out"),
        ] };
        Assert.Equal(new NowSubscription("claude", 42, Now.AddDays(2)),
            Assert.Single(OperatorNowProjection.Subscriptions(report, Now)));
    }

    [Fact]
    public void Recoveries_count_what_a_person_decides_and_leave_metadata_sidecars_out()
    {
        PendingCrashRecovery Found(string? job, params string[] files) => new() { Id = "r", JobId = job, Files = files };
        Assert.Equal(0, OperatorNowProjection.Recoveries([]));
        Assert.Equal(2, OperatorNowProjection.Recoveries([Found(null, "evidence/a.meta.json"), Found(null, "src/app.cs"),
            Found("ALPHA-1", "evidence/b.meta.json")]));
    }

    [Fact]
    public void Twenty_cards_with_the_longest_non_ascii_text_stay_below_the_limit()
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var card = new NowRunningCard("ALPHA-12345", string.Concat(Enumerable.Repeat("🚀ä", 200)), new string('ü', 200), "merge", 12,
            [new("coding", Now, Now), new("review", Now, Now), new("merge", Now, null)]) { Summary = new string('ß', 2000) };
        var response = new OperatorNowResponse(Now, "Europe/Berlin", new("good", []), new(20, 0, 0, 0), [],
            Enumerable.Repeat(card, 20).ToArray(), null, [], [])
        {
            QuickChanges = Enumerable.Repeat(new NowSureness(new string('ü', 60), "Master", 90, 10, true, Now, 59), 10).ToArray(),
        };

        var fitted = OperatorNowProjection.Fit(response, json);
        Assert.Equal(20, fitted.Running!.Count);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(fitted, json).Length, 1, 20 * 1024 - 1);
        Assert.All(fitted.Running, row => Assert.DoesNotContain('\uFFFD', JsonSerializer.Serialize(row, json)));
        // Text that cannot be shortened enough drops the list and says so instead of breaking the limit.
        var oversized = OperatorNowProjection.Fit(response with { Running = [card with { Key = new string('K', 30_000) }] }, json);
        Assert.Null(oversized.Running);
        Assert.Equal(["running"], oversized.Unavailable);
        Assert.Equal("Read the guide and run it", OperatorNowProjection.Plain("## Read [the guide](docs/a.md)\n- and **run** `it`"));
    }
}
