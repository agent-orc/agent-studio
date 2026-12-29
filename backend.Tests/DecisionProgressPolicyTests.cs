using AgentStudio.Deploy;
using Xunit;

// clock-independent: the policy has no clock.
namespace AgentStudio.Tests;

/// <summary>Every branch of the step, live state and hold of a confirmed answer (AGT-5557), from plain facts.</summary>
public sealed class DecisionProgressPolicyTests
{
    private static readonly DateTime At = new(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>One letter per card: w waits, s started, c completed, l completed and live, r live but in work again, m missing.</summary>
    [Theory]
    [InlineData("", DecisionProgressSteps.Decided)]
    [InlineData("w", DecisionProgressSteps.Decided)]
    [InlineData("m", DecisionProgressSteps.Decided)]
    [InlineData("ws", DecisionProgressSteps.InWork)]
    [InlineData("wc", DecisionProgressSteps.InWork)]
    [InlineData("wl", DecisionProgressSteps.InWork)]
    [InlineData("sl", DecisionProgressSteps.InWork)]
    [InlineData("cm", DecisionProgressSteps.InWork)]
    [InlineData("c", DecisionProgressSteps.Checked)]
    [InlineData("cl", DecisionProgressSteps.Checked)]
    [InlineData("l", DecisionProgressSteps.Live)]
    [InlineData("ll", DecisionProgressSteps.Live)]
    [InlineData("lr", DecisionProgressSteps.Live)]
    public void The_step_follows_the_slowest_card(string cards, string step) =>
        Assert.Equal(step, DecisionProgressPolicy.Of(cards.Select(Fact).ToArray()).Step);

    [Fact]
    public void The_first_hold_counts_and_only_an_answer_without_cards_names_a_planner()
    {
        var first = new DecisionProgressHold("PRJ-2", null, DecisionHoldReasons.Escalated, "One.");
        var held = DecisionProgressPolicy.Of([Fact('w'), Fact('s') with { Hold = first },
            Fact('s') with { Hold = first with { Key = "PRJ-3" } }], "Ada");

        Assert.Same(first, held.HeldBy);
        Assert.Null(held.PlannedBy);
        var empty = DecisionProgressPolicy.Of([], "Ada");
        Assert.Null(empty.HeldBy);
        Assert.Equal("Ada", empty.PlannedBy);
    }

    [Theory]
    [InlineData(false, "production:succeeded", null)]
    [InlineData(true, null, false)]
    [InlineData(true, "staging:succeeded", false)]
    [InlineData(true, "production:succeeded", true)]
    [InlineData(true, "staging:failed,production:succeeded", true)]
    [InlineData(true, "production:succeeded,production:succeeded", true)]
    [InlineData(true, "production:succeeded,production:not-deployed", false)]
    [InlineData(true, "production:running", false)]
    [InlineData(true, "production:failed", false)]
    [InlineData(true, "production:rolled-back", false)]
    [InlineData(true, "production:failed-rolled-back", false)]
    public void Live_needs_every_production_environment(bool hasProduction, string? badges, bool? live)
    {
        var view = badges is null ? null : new CardDeploymentView("PROJ-1", "PRJ-1", badges.Split(',').Select(badge => badge.Split(':'))
            .Select((parts, index) => new CardEnvironmentBadge($"env-{index}", parts[0], parts[0], parts[1], null, null, null)).ToArray());

        Assert.Equal(live, DecisionProgressPolicy.Live(view, hasProduction));
    }

    [Theory]
    [InlineData(TaskStates.Backlog, false)]
    [InlineData(TaskStates.Preparation, false)]
    [InlineData(TaskStates.OrchestratorPrep, false)]
    [InlineData(TaskStates.Ready, false)]
    [InlineData(TaskStates.Progress, true)]
    [InlineData(TaskStates.FailedPickup, true)]
    [InlineData(TaskStates.CodeNotComplete, true)]
    [InlineData(TaskStates.AutoReview, true)]
    [InlineData(TaskStates.HumanReview, true)]
    public void A_lane_behind_a_run_means_started(string lane, bool started) =>
        Assert.Equal(started, DecisionProgressPolicy.Started(new TaskInfo { State = lane }));

    [Fact]
    public void A_card_moved_back_after_a_run_stays_started() =>
        Assert.True(DecisionProgressPolicy.Started(new TaskInfo { State = TaskStates.Ready, Commit = new TaskCommitInfo() }));

    public static TheoryData<string, TaskInfo, string?, string?> Holds()
    {
        var park = new OperatorPark { Reason = "Waits for the new disk" };
        var needsInput = new NeedsInputStatus("Which port?", "Which port?", "run-1", null, "results/needs-input.md");
        var question = new DecisionContent { Question = "Which port?" };
        var refused = new BriefCheckRecord { Status = BriefCheckStatuses.Findings, Hash = "one", Findings = [] };
        const string waits = DecisionHoldReasons.WaitsForPerson;
        return new()
        {
            { "ready", new() { State = TaskStates.Ready }, null, null },
            { "in progress", new() { State = TaskStates.Progress }, null, null },
            { "escalated before parked", new() { State = TaskStates.Escalated, OperatorPark = park }, DecisionHoldReasons.Escalated,
                "The card is escalated and needs a person." },
            { "parked", new() { State = TaskStates.Ready, OperatorPark = park }, waits, "Waits for the new disk." },
            { "parked without a reason", new() { State = TaskStates.Ready, OperatorPark = new OperatorPark { Reason = "" } }, waits,
                "A person parked the card." },
            { "review", new() { State = TaskStates.HumanReview }, waits, "The card waits until a person accepts the work." },
            { "no result", new() { State = TaskStates.CodeNotComplete }, waits, "The run ended without a result. A person decides how it goes on." },
            { "needs input", new() { State = TaskStates.Progress, NeedsInput = needsInput }, waits, "The run asked a question and waits for the answer." },
            { "steer", new() { State = TaskStates.Progress, SteerPendingSince = At }, waits, "The run asked a question and waits for the answer." },
            { "open question", new() { State = TaskStates.Backlog, Decision = question }, waits, "The card asks a question that nobody has answered." },
            { "answered question", new() { State = TaskStates.Backlog, Decision = question with { DecidedAt = At } }, null, null },
            { "refused brief", new() { State = TaskStates.Ready, BriefCheck = refused }, DecisionHoldReasons.BriefRefused, "The brief check refused the brief." },
            { "refused brief that runs", new() { State = TaskStates.Progress, BriefCheck = refused }, null, null },
            { "completed", new() { State = TaskStates.Completed, OperatorPark = park }, null, null },
            { "archived", new() { State = TaskStates.Archive, Decision = question }, null, null },
        };
    }

    [Theory]
    [MemberData(nameof(Holds))]
    public void A_hold_says_why_a_person_must_act(string name, TaskInfo card, string? reason, string? sentence)
    {
        var hold = DecisionProgressPolicy.Hold(card with { Key = "PRJ-1", Title = name });

        Assert.Equal(reason is null ? null : new DecisionProgressHold("PRJ-1", name, reason, sentence!), hold);
    }

    private static DecisionCardProgress Fact(char kind) => new(new DecisionProgressCard("PRJ-1", null, null, kind is 'l' or 'r' ? true : null),
        Started: kind is not ('w' or 'm'), Completed: kind is 'c' or 'l');
}
