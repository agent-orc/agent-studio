using AgentStudio.Goals;
using AgentStudio.Shared;
using Xunit;

// clock-independent: the pure collector reads only the fixed Now passed in its facts, never the wall clock.

namespace AgentStudio.Tests;

/// <summary>
/// The problems of a goal (AGT-5283, owner's model of 21 December 2026): each of the six
/// kinds with <c>since</c> from its source, who is on it, and the sort by <c>since</c>.
/// </summary>
public sealed class GoalProblemsTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Earlier = new(2026, 12, 19, 8, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void A_goal_without_problems_returns_an_empty_list()
    {
        var problems = GoalProblems.Collect(Facts(
            cards: [Card("AGT-1", TaskStates.Progress), Card("AGT-2", TaskStates.Completed)],
            guardrails: [Guardrail("AGT-G2", "healthy")],
            milestones: [Milestone("M1", "2026-12-24"), Milestone("M2", "2026-12-01", state: "reached")]));

        Assert.Empty(problems);
    }

    [Fact]
    public void An_escalated_goal_card_is_a_problem_since_it_entered_the_lane()
    {
        var problem = Assert.Single(GoalProblems.Collect(Facts(
            cards: [Card("AGT-1", TaskStates.Escalated, title: "Serve Stage") with { EnteredLaneAt = Earlier }],
            teamLead: "@lead")));

        Assert.Equal(new GoalProblem(GoalProblemKinds.Escalated, "AGT-1", "Serve Stage", Earlier, "@lead"), problem);
    }

    [Fact]
    public void Parked_cards_are_problems_since_the_park_and_name_the_parked_by_actor()
    {
        var operatorPark = Earlier.AddHours(1);
        var blockerPark = Earlier.AddHours(2);
        var problems = GoalProblems.Collect(Facts(cards:
        [
            Card("AGT-1", TaskStates.Ready) with { OperatorPark = new OperatorPark { ParkedAt = operatorPark, ParkedBy = "anna", Reason = "Wait" } },
            Card("AGT-2", TaskStates.CodeNotComplete) with { EnteredLaneAt = Earlier },
            Card("AGT-3", TaskStates.HumanReview) with { ParkedBlocker = Blocker(blockerPark) },
        ]));

        Assert.Equal(
        [
            new GoalProblem(GoalProblemKinds.Parked, "AGT-2", "AGT-2", Earlier, null),
            new GoalProblem(GoalProblemKinds.Parked, "AGT-1", "AGT-1", operatorPark, "anna"),
            new GoalProblem(GoalProblemKinds.Parked, "AGT-3", "AGT-3", blockerPark, null),
        ], problems);
    }

    [Fact]
    public void The_parked_blocker_of_an_escalated_card_is_not_counted_twice()
    {
        var problems = GoalProblems.Collect(Facts(cards:
            [Card("AGT-1", TaskStates.Escalated) with { EnteredLaneAt = Earlier, ParkedBlocker = Blocker(Earlier) }]));

        Assert.Equal(GoalProblemKinds.Escalated, Assert.Single(problems).Kind);
    }

    [Fact]
    public void A_goal_card_held_by_a_red_pre_check_is_a_problem_since_its_phase_start()
    {
        var laneEntry = Earlier;
        var phase = Earlier.AddHours(3);
        var problems = GoalProblems.Collect(Facts(
            cards:
            [
                Card("AGT-1", TaskStates.AutoReview) with { EnteredLaneAt = laneEntry, PhaseEnteredAt = phase },
                Card("AGT-2", TaskStates.AutoReview) with { EnteredLaneAt = laneEntry },
                Card("AGT-3", TaskStates.AutoReview) with { EnteredLaneAt = laneEntry },
            ],
            redPreChecks:
            [
                new("AGT-1", laneEntry.AddHours(4)),
                new("AGT-2", laneEntry.AddHours(5)),
                // From a delivery before the card re-entered its lane: no longer holding it.
                new("AGT-3", laneEntry.AddHours(-1)),
            ]));

        Assert.Equal(
        [
            new GoalProblem(GoalProblemKinds.RedGate, "AGT-1", "AGT-1", phase, null),
            new GoalProblem(GoalProblemKinds.RedGate, "AGT-2", "AGT-2", laneEntry.AddHours(5), null),
        ], problems);
    }

    [Fact]
    public void Quota_stops_read_the_phase_start_the_quota_wait_marker_and_the_quota_refusal()
    {
        var phase = Earlier;
        var marker = Earlier.AddHours(1);
        var refusal = Earlier.AddHours(2);
        var problems = GoalProblems.Collect(Facts(cards:
        [
            Card("AGT-1", TaskStates.Progress) with { Agent = "codex", Phase = LifecyclePhases.QuotaWaiting, PhaseEnteredAt = phase },
            Card("AGT-2", TaskStates.Progress) with { Agent = "claude", QuotaWait = new("claude", marker, marker.AddHours(5), 60, "5h window") },
            Card("AGT-3", TaskStates.Ready) with
            {
                RemoteDispatchRejection = new RemoteDispatchRejection
                {
                    Code = RemoteDispatchRejection.QuotaAdmissionCode, RejectedAtUtc = refusal, QuotaCliType = "codex",
                },
            },
        ], teamLead: "@lead"));

        Assert.Equal(
        [
            new GoalProblem(GoalProblemKinds.QuotaStop, "AGT-1", "AGT-1", phase, "codex"),
            new GoalProblem(GoalProblemKinds.QuotaStop, "AGT-2", "AGT-2", marker, "claude"),
            new GoalProblem(GoalProblemKinds.QuotaStop, "AGT-3", "AGT-3", refusal, "@lead"),
        ], problems);
    }

    [Fact]
    public void A_breached_guardrail_of_the_project_is_a_problem_since_the_breach_and_names_its_owner()
    {
        var problems = GoalProblems.Collect(Facts(guardrails:
        [
            Guardrail("AGT-G2", "breached", owner: "@security-lead",
                ("2026-12-10T09:00:00Z", "healthy", "at-risk"), ("2026-12-18T07:15:00Z", "at-risk", "breached")),
            Guardrail("AGT-G3", "at-risk", owner: "@ops", ("2026-12-17T07:15:00Z", "healthy", "at-risk")),
        ]));

        Assert.Equal(new GoalProblem(GoalProblemKinds.GuardrailBreached, "AGT-G2", "Guardrail AGT-G2",
            new DateTime(2026, 12, 18, 7, 15, 0, DateTimeKind.Utc), "@security-lead"), Assert.Single(problems));
    }

    [Fact]
    public void An_overdue_milestone_is_a_problem_since_its_due_date()
    {
        var problems = GoalProblems.Collect(Facts(
            milestones: [Milestone("M1", "2026-12-20"), Milestone("M2", "2026-12-21"), Milestone("M3", "2026-12-01", state: "missed")],
            teamLead: "@lead"));

        Assert.Equal(new GoalProblem(GoalProblemKinds.MilestoneOverdue, "M1", "Milestone M1",
            new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc), "@lead"), Assert.Single(problems));
    }

    [Fact]
    public void Problems_are_sorted_by_since_and_skip_accepted_and_archived_cards()
    {
        var problems = GoalProblems.Collect(Facts(
            cards:
            [
                Card("AGT-1", TaskStates.Escalated) with { EnteredLaneAt = Earlier },
                Card("AGT-2", TaskStates.Archive) with { OperatorPark = new OperatorPark { ParkedAt = Earlier, ParkedBy = "anna" } },
            ],
            guardrails: [Guardrail("AGT-G2", "breached", owner: "@ops", ("2026-12-19T09:00:00Z", "at-risk", "breached"))],
            milestones: [Milestone("M1", "2026-12-10")]));

        Assert.Equal([GoalProblemKinds.MilestoneOverdue, GoalProblemKinds.Escalated, GoalProblemKinds.GuardrailBreached],
            problems.Select(problem => problem.Kind));
    }

    private static GoalProblemFacts Facts(TaskInfo[]? cards = null, GoalRedPreCheck[]? redPreChecks = null,
        GoalView[]? guardrails = null, GoalMilestone[]? milestones = null, string? teamLead = null) =>
        new(new GoalView
            {
                Key = "AGT-G1", Type = GoalContracts.Outcome, Title = "Stage serves MemoWikis", State = "active",
                Owner = "product-manager", TeamLeadInstance = teamLead, Milestones = milestones ?? [],
            },
            cards ?? [], redPreChecks ?? [], guardrails ?? [], Now);

    private static TaskInfo Card(string key, string lane, string title = "") => new()
    {
        Id = key.ToLowerInvariant(), Key = key, Title = title, State = lane, ProjectName = "Project",
        Goal = new TaskGoalLink("AGT-G1"), EnteredLaneAt = Now.AddDays(-1),
    };

    private static ParkedBlockerStatus Blocker(DateTime parkedAt) =>
        new("decision", "operator-answer", "Waits for an answer", parkedAt, 0, "needs input", "waiting", null, "");

    private static GoalView Guardrail(string key, string state, string owner = "@ops",
        params (string At, string From, string To)[] moves)
    {
        var history = moves.Select(move => new GoalHistoryEntry(move.At, "Operator", "Check", move.From, move.To)).ToArray();
        return new GoalView
        {
            Key = key, Type = GoalContracts.Guardrail, Title = $"Guardrail {key}", State = state, Owner = owner,
            History = history, LastStateChange = history.LastOrDefault(),
        };
    }

    private static GoalMilestone Milestone(string id, string due, string state = "planned") =>
        new(id, $"Milestone {id}", due, [], state, []);
}
