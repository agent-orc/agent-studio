using AgentStudio.Operator;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5029: the operator mark "run alone in this project". On 13 December
/// 2026 the Owner asked that an operator can hold a cross-cutting refactoring
/// or a migration alone in its project. ADR-0052 already had the rule; these
/// tests pin that the mark reaches it on the remote claim path in both
/// directions, and that the local pick-gate source honours it too.
/// </summary>
public sealed class ExclusiveMarkTests
{
    private const string Project = "demo";
    // clock-independent: the mark's time is stored data; no rule compares it with "now".
    private static readonly ExclusiveMark Mark = new()
    {
        Reason = "Migration touches every module",
        By = "operator:owner",
        At = new DateTime(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc),
    };
    private static readonly IReadOnlyDictionary<string, TaskIntegrationStatus> NoIntegration =
        new Dictionary<string, TaskIntegrationStatus>(StringComparer.OrdinalIgnoreCase);

    private static TaskInfo Card(string id, string state, ExclusiveMark? mark = null, string project = Project,
        string mode = TaskModes.Coding, string title = "")
        => new()
        {
            Id = id,
            TaskKey = id,
            Key = id,
            Title = title,
            State = state,
            ProjectName = project,
            Mode = mode,
            Exclusive = mark,
        };

    private static ProjectSettings Settings(string? window = null)
        => window is null ? new ProjectSettings() : new ProjectSettings { DispatchOverlapWindow = window };

    [Fact]
    public void Prediction_is_exclusive_only_for_a_marked_card_and_never_for_a_read_only_one()
    {
        Assert.False(TaskScopePrediction.Predict(Card("plain", TaskStates.Ready)).Exclusive);
        Assert.True(TaskScopePrediction.Predict(Card("marked", TaskStates.Ready, Mark)).Exclusive);

        var research = TaskScopePrediction.Predict(Card("research", TaskStates.Ready, Mark, mode: TaskModes.Research));
        Assert.True(research.ReadOnly);
        Assert.False(research.Exclusive);
    }

    [Fact]
    public void A_dispatcher_plan_mark_stays_exclusive_without_an_operator_mark()
    {
        var planMarked = new TaskParallelism(true, ["docs/a.md"]);
        Assert.Same(planMarked, TaskScopePrediction.HonourExclusiveMark(Card("plain", TaskStates.Ready), planMarked));
        var unmarked = new TaskParallelism(false, ["docs/a.md"]);
        var honoured = TaskScopePrediction.HonourExclusiveMark(Card("marked", TaskStates.Ready, Mark), unmarked);
        Assert.True(honoured.Exclusive);
        Assert.Equal(["docs/a.md"], honoured.PredictedScope);
    }

    [Fact]
    public void Decide_overlap_with_a_marked_candidate_waits_for_the_running_cards_to_drain()
    {
        var candidate = TaskScopePrediction.Predict(Card("marked", TaskStates.Ready, Mark));
        var running = new[] { new RunningTask("other", TaskParallelism.Default) };

        var waits = ParallelSlotPolicy.DecideOverlap("marked", candidate, running, [], OverlapWindows.Off);
        Assert.Equal(SlotDecision.Serialize, waits.Decision);
        Assert.Equal("exclusive: waits for 1 running task(s) to drain", waits.Reason);

        var alone = ParallelSlotPolicy.DecideOverlap("marked", candidate, [], [], OverlapWindows.Off);
        Assert.Equal(SlotDecision.RunExclusive, alone.Decision);
    }

    [Fact]
    public void Decide_overlap_with_a_marked_running_card_holds_every_other_candidate()
    {
        var set = OverlapComparisonSet.ForProject([Card("alone", TaskStates.Progress, Mark)], Project,
            OverlapWindows.Running, TaskScopePrediction.Predict);
        var running = Assert.Single(set.Running);
        Assert.True(running.Parallelism.Exclusive);

        var held = ParallelSlotPolicy.DecideOverlap("next", new TaskParallelism(false, ["tools/x.sh"]),
            set.Running, set.InFlight, OverlapWindows.Running);
        Assert.Equal(SlotDecision.Serialize, held.Decision);
        Assert.Equal("exclusive task 'alone' is running", held.Reason);
    }

    [Fact]
    public void A_running_card_keeps_its_mark_whatever_the_prediction_source()
    {
        // The dispatcher's forecast or any other predictor builds the scope;
        // the operator mark on the running card still holds the project.
        var set = OverlapComparisonSet.ForProject([Card("alone", TaskStates.Progress, Mark)], Project,
            OverlapWindows.InFlight, _ => new TaskParallelism(false, ["docs/a.md"]));
        Assert.True(Assert.Single(set.Running).Parallelism.Exclusive);
    }

    [Fact]
    public void Remote_claim_refuses_another_card_of_the_project_while_a_marked_card_runs_and_claims_another_project()
    {
        var cards = new[]
        {
            Card("alone", TaskStates.Progress, Mark),
            Card("same-project", TaskStates.Ready),
            Card("other-project", TaskStates.Ready, project: "elsewhere"),
        };

        foreach (var window in new[] { OverlapWindows.Off, OverlapWindows.Running, OverlapWindows.InFlight })
        {
            var refused = CapacityClaimability.Overlap(cards[1], Settings(window), cards, NoIntegration);
            Assert.NotNull(refused);
            Assert.Equal("admission", refused.Class);
            Assert.Equal("exclusive task 'alone' is running", refused.Reason);

            Assert.Null(CapacityClaimability.Overlap(cards[2], Settings(window), cards, NoIntegration));
        }
    }

    [Fact]
    public void Remote_claim_holds_a_marked_ready_card_while_another_card_runs_and_claims_it_once_none_runs()
    {
        var marked = Card("marked", TaskStates.Ready, Mark);
        var busy = new[] { Card("running", TaskStates.Progress), marked };

        var waits = CapacityClaimability.Overlap(marked, Settings(), busy, NoIntegration);
        Assert.NotNull(waits);
        Assert.Equal("exclusive: waits for 1 running task(s) to drain", waits.Reason);

        // A running card of another project never holds it.
        var elsewhere = new[] { Card("running", TaskStates.Progress, project: "elsewhere"), marked };
        Assert.Null(CapacityClaimability.Overlap(marked, Settings(), elsewhere, NoIntegration));

        var idle = new[] { Card("running", TaskStates.Completed), marked };
        Assert.Null(CapacityClaimability.Overlap(marked, Settings(), idle, NoIntegration));

        // Without the mark the same card runs beside the other one.
        var unmarked = marked with { Exclusive = null };
        Assert.Null(CapacityClaimability.Overlap(unmarked, Settings(), [busy[0], unmarked], NoIntegration));
    }

    [Fact]
    public void An_in_flight_marked_card_holds_nothing_once_its_run_ended()
    {
        var review = Card("alone", TaskStates.AutoReview, Mark);
        var set = OverlapComparisonSet.ForProject([review], Project, OverlapWindows.InFlight, TaskScopePrediction.Predict);
        Assert.Empty(set.Running);
        Assert.All(set.InFlight, item => Assert.False(item.Parallelism.Exclusive));
        Assert.Null(CapacityClaimability.Overlap(Card("next", TaskStates.Ready), Settings(OverlapWindows.InFlight),
            [review], NoIntegration));
    }

    [Fact]
    public void The_operator_catalogue_lists_the_exclusive_route_at_the_tier_of_the_card_route_change()
    {
        var rule = OperatorOperationCatalog.ResolveWrite("PUT", "/api/tasks/{}/exclusive");
        Assert.NotNull(rule);
        Assert.Equal(OperatorOperationIds.CardExclusive, rule.OperationId);
        var exclusive = OperatorOperationCatalog.Find(OperatorOperationIds.CardExclusive);
        var route = OperatorOperationCatalog.Find(OperatorOperationIds.CardRoute);
        Assert.NotNull(exclusive);
        Assert.NotNull(route);
        Assert.Equal(route.Tier, exclusive.Tier);
        Assert.Equal(OperatorScopeKinds.Project, exclusive.ScopeKind);
    }
}
