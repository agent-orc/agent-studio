using AgentStudio.Deploy;
using AgentStudio.Operator;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5587: the pure rules behind the phone's page of a card.</summary>
public sealed class OperatorCardBriefProjectionTests
{
    // clock-independent: every comparison uses this fixed value.
    private static readonly DateTime Now = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TeamBriefText Text = new(_ => null);

    private static TaskInfo Card(string state) => new() { Id = "c", Key = "A-1", Title = "Card", State = state, EnteredLaneAt = Now.AddMinutes(-30) };

    private static TimelineEvent Lane(int minutesAgo, string to)
        => new() { Ts = Now.AddMinutes(-minutesAgo), Kind = TimelineEventKinds.LaneChanged, Summary = to, Details = new() { ["to"] = to } };

    private static TimelineEvent Merged(int minutesAgo)
        => new() { Ts = Now.AddMinutes(-minutesAgo), Kind = TimelineEventKinds.IntegrationSucceeded, Summary = "merged" };

    private static IReadOnlyList<NowStep> Steps(string state, TimelineEvent[] ledger, int? finished = null, PipelineExecutionRecord? record = null)
        => OperatorCardBriefProjection.Steps(new(Card(state), "", null, record), ledger,
            finished is { } minutes ? Now.AddMinutes(-minutes) : null, Now);

    [Theory]
    [InlineData(TaskStates.Backlog, false, false, "not-started")]
    [InlineData(TaskStates.Preparation, false, false, "not-started")]
    [InlineData(TaskStates.Ready, false, false, "in-line")]
    [InlineData(TaskStates.Progress, false, false, "in-work")]
    [InlineData(TaskStates.FailedPickup, false, false, "stuck")]
    [InlineData(TaskStates.CodeNotComplete, false, false, "stuck")]
    [InlineData(TaskStates.AutoReview, false, false, "in-review")]
    [InlineData(TaskStates.HumanReview, false, false, "waits-for-person")]
    [InlineData(TaskStates.Escalated, false, false, "stuck")]
    [InlineData(TaskStates.Completed, true, false, "finished")]
    [InlineData(TaskStates.Completed, true, true, "live")]
    [InlineData(TaskStates.Archive, true, false, "finished")]
    [InlineData(TaskStates.Archive, true, true, "live")]
    [InlineData(TaskStates.Archive, false, false, "closed")]
    public void Every_lane_has_one_plain_state(string lane, bool finished, bool live, string state)
        => Assert.Equal(state, OperatorCardBriefProjection.State(lane, finished ? Now : null, live));

    [Fact]
    public void Steps_come_from_the_last_round_and_a_merge_ends_the_review()
    {
        TimelineEvent[] ledger = [Lane(300, TaskStates.Progress), Lane(280, TaskStates.AutoReview), Merged(270),
            Lane(200, TaskStates.Progress), Lane(120, TaskStates.AutoReview), Merged(70), Lane(60, TaskStates.HumanReview),
            Lane(20, TaskStates.Completed)];
        var record = new PipelineExecutionRecord { Steps =
            [new() { StepId = PipelineCatalogue.MergeIntoDevelopStepId, Kind = StepKind.Module, StartedAt = Now.AddMinutes(-80), CompletedAt = Now.AddMinutes(-70) }] };
        Assert.Equal([new("coding", Now.AddMinutes(-200), Now.AddMinutes(-120)), new("review", Now.AddMinutes(-120), Now.AddMinutes(-80)),
            new("merge", Now.AddMinutes(-80), Now.AddMinutes(-70)), new("finished", null, Now.AddMinutes(-20))],
            Steps(TaskStates.Completed, ledger, 20, record));

        // Without a recorded start the merge has only its end, and nothing is made up.
        Assert.Equal(new("merge", null, Now.AddMinutes(-70)), Steps(TaskStates.Completed, ledger, 20)[2]);
        // The merge of the first round is no step of a second round that did not merge.
        Assert.Equal(["coding", "review"], Steps(TaskStates.Escalated, ledger[..5]).Select(step => step.Step));
    }

    [Fact]
    public void A_card_that_waits_for_its_next_round_has_no_steps_and_an_old_card_without_records_only_its_end()
    {
        Assert.Empty(Steps(TaskStates.Ready, [Lane(200, TaskStates.Progress), Lane(100, TaskStates.Ready)]));
        Assert.Equal([new("finished", null, Now.AddMinutes(-20))], Steps(TaskStates.Completed, [], 20));
        Assert.Empty(Steps(TaskStates.Escalated, []));
    }

    [Fact]
    public void The_result_is_the_solution_then_the_words_of_the_agent_and_never_a_scaffold()
    {
        const string agent = "# Delivery\n\n- Result: success\n- Commit: 0542d1af8b3\n\nThe list opens at once. It keeps its place.\n";
        Assert.Equal("The list is **quick** now.".Replace("**", ""),
            OperatorCardBriefProjection.Result("- Result: success\n- Solution: The list is **quick** now.\n", agent, Text));
        Assert.StartsWith("The list opens at once.", OperatorCardBriefProjection.Result(
            TaskTransitionService.ResultScaffoldMarker + "\n- Solution: Written by the Studio.\n", agent, Text));
        Assert.Null(OperatorCardBriefProjection.Result("- Reason: escalated\n", null, Text));
        Assert.Null(OperatorCardBriefProjection.Result(null, null, Text));
    }

    [Fact]
    public void The_version_is_the_first_production_release_with_the_card_until_that_place_goes_back()
    {
        var old = Record("r1", "1.0.0", 100, []);
        var first = Record("r2", "1.1.0", 80, ["a-1"]);
        var next = Record("r3", "1.2.0", 60, ["A-2"]);
        ReleaseRecord[] releases = [old, first, next];

        Assert.Null(OperatorCardBriefProjection.Version("A-1", releases, [Run("r1", "production", 90)]));
        Assert.Null(OperatorCardBriefProjection.Version("A-1", releases, [Run("r2", "stage", 70)]));
        Assert.Null(OperatorCardBriefProjection.Version("A-1", releases, [Run("r2", "production", 70, DeploymentStates.Failed)]));
        DeploymentRecord[] live = [Run("r1", "production", 90), Run("r2", "production", 70), Run("r3", "production", 50)];
        Assert.Equal(new("1.1.0", Now.AddMinutes(-70)), OperatorCardBriefProjection.Version("A-1", releases, live));
        Assert.Null(OperatorCardBriefProjection.Version("A-9", releases, live));
        Assert.Null(OperatorCardBriefProjection.Version("A-1", releases, [.. live, Run("r1", "production", 10)]));
    }

    [Fact]
    public void The_version_of_the_studio_itself_is_the_switch_that_brought_the_card()
    {
        var live = Record("r2", "1.1.0", 80, []).Release;
        InstanceDeployOverlay Studio(params (string Card, string Release)[] cards) => new(
            new DeployEnvironment("studio", "p", "Studio", 0, EnvironmentKinds.Production), [], [], "healthy", [live], null,
            cards.ToDictionary(row => row.Card, row => row.Release),
            new Dictionary<string, DateTime> { ["r2"] = Now.AddMinutes(-40) }, new Dictionary<string, IReadOnlyList<InstanceDeployStep>>());

        Assert.Equal(new("1.1.0", Now.AddMinutes(-40)), OperatorCardBriefProjection.Version("A-1", Studio(("A-1", "r2"))));
        Assert.Null(OperatorCardBriefProjection.Version("A-2", Studio(("A-1", "r2"))));
        // A release that is not live any more brings nothing.
        Assert.Null(OperatorCardBriefProjection.Version("A-1", Studio(("A-1", "r1"))));
    }

    [Fact]
    public void The_summary_prefers_the_written_short_version_and_is_absent_without_one()
    {
        Assert.Equal("Short.", OperatorCardBriefProjection.Summary(Card(TaskStates.Ready) with { ShortVersion = "**Short.**", Summary = "Long." }, Text));
        Assert.Equal("Long.", OperatorCardBriefProjection.Summary(Card(TaskStates.Ready) with { Summary = "Long." }, Text));
        Assert.Null(OperatorCardBriefProjection.Summary(Card(TaskStates.Ready), Text));
    }

    private static ReleaseRecord Record(string id, string version, int minutesAgo, string[] cards)
        => new(new Release(id, "p", version, "0542d1af8b3", [], "1", "1", cards, Now.AddMinutes(-minutesAgo), "default"),
            [Environment("stage", EnvironmentKinds.Staging), Environment("production", EnvironmentKinds.Production)]);

    private static EnvironmentDeclaration Environment(string id, string kind)
        => new(id, id, kind, "host", "", "static", "", null, "", [], 0);

    private static DeploymentRecord Run(string release, string environment, int minutesAgo, string state = DeploymentStates.Succeeded)
        => new() { Id = $"{release}-{minutesAgo}", ReleaseId = release, EnvironmentId = environment, State = state, Trigger = "manual",
            DeployStep = "publish-static", FinishedAtUtc = Now.AddMinutes(-minutesAgo) };
}
