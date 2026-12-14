using AgentStudio.DecisionRecords;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the figures are computed from the fixture timeline alone and never read "now".

/// <summary>AGT-4965: the fixed figures of a team version from decision records, without a host.</summary>
public sealed class TeamFiguresTests
{
    private static readonly DateTime Start = new(2026, 11, 10, 10, 0, 0, DateTimeKind.Utc);

    private static StudioDecisionDecider Decider(string identity, string verdict, DateTime at, string kind = "operator") =>
        new(kind, identity, verdict, at);

    private static StudioDecisionRecord Record(string id, params StudioDecisionStep[] steps) =>
        new(id, "alpha", id, [], new(), [new(StudioVersionKinds.Team, "ws:alpha", "v1"), new(StudioVersionKinds.Team, "ws:alpha", "v2")], steps);

    [Fact]
    public void Facts_and_figures_follow_the_decision_timeline()
    {
        var toOwner = Record("DEC-1",
            new("team-member-recommendation", Start, StudioDecisionStatuses.Open, null, null, [Decider("quality", "track", Start)]),
            new("item-decision", Start.AddHours(2), StudioDecisionStatuses.Decided, "track", null,
                [Decider("human:owner", "track", Start.AddHours(2), "owner")]));
        var overridden = Record("DEC-2",
            new("review", Start, StudioDecisionStatuses.Decided, "ship", null, [Decider("quality", "ship", Start)]),
            new("owner-override", Start.AddDays(1), StudioDecisionStatuses.Overridden, "hold", null,
                [Decider("human:owner", "hold", Start.AddDays(1), "owner")]));
        var upward = Record("DEC-3",
            new("team-member-recommendation", Start, StudioDecisionStatuses.Open, null, null, [Decider("quality", "ship", Start)]),
            new("brief-check-shadow-unavailable", Start.AddHours(1), StudioDecisionStatuses.Open, null, null, []),
            new("item-decision", Start.AddHours(4), StudioDecisionStatuses.Decided, "hold", null,
                [Decider("chief-of-staff", "hold", Start.AddHours(4))]));

        var facts = new[]
        {
            TeamFigures.Facts(toOwner, TeamFigures.TeamVersions(toOwner, "ws:alpha"), 0.1m, 0m, 0, 0),
            TeamFigures.Facts(overridden, ["v1"], 0.1m, 0.05m, 1, 0),
            TeamFigures.Facts(upward, ["v1"], null, 0.05m, 0, 0),
        };
        // A decision with two team versions counts for each of them.
        Assert.Equal(["v1", "v2"], facts[0].TeamVersions);
        Assert.Equal((2.0, false, true), (facts[0].EffectHours!.Value, facts[0].EscalatedUpward, facts[0].EscalatedToOwner));
        Assert.Equal((0.0, true, 2), (facts[1].EffectHours!.Value, facts[1].Overridden, facts[1].LaterErrors));
        Assert.Null(facts[1].SecondOpinionDisagrees);
        Assert.Equal((4.0, true, true, 1), (facts[2].EffectHours!.Value, facts[2].SecondOpinionDisagrees!.Value,
            facts[2].EscalatedUpward, facts[2].SkippedChecks));

        var values = TeamFigures.Compute(facts, [new("dept", Start, "good"), new("dept", Start.AddDays(2), "watch")])
            .ToDictionary(value => value.Figure);
        Assert.Equal(TeamFigures.All.Select(figure => figure.Id), values.Keys);
        Assert.Equal((2.0, 3.6), (values[TeamFigures.EffectP50].Value!.Value, values[TeamFigures.EffectP90].Value!.Value));
        Assert.Equal(33.3, values[TeamFigures.Overrides].Value);
        Assert.Equal((100.0, 1), (values[TeamFigures.Disagreement].Value!.Value, values[TeamFigures.Disagreement].Basis));
        Assert.Equal((0.1, 2), (values[TeamFigures.Cost].Value!.Value, values[TeamFigures.Cost].Basis));
        Assert.Equal(0.0333, values[TeamFigures.FollowUpCost].Value);
        Assert.Equal(66.7, values[TeamFigures.LaterErrors].Value);
        Assert.Equal(33.3, values[TeamFigures.SkippedChecks].Value);
        Assert.Equal(1, values[TeamFigures.DepartmentStatus].Value);

        var empty = TeamFigures.Compute([], []);
        Assert.All(empty, value => Assert.Null(value.Value));
    }

    [Fact]
    public void Change_records_and_owner_decisions_are_not_team_decisions()
    {
        Assert.False(TeamFigures.IsTeamDecision(Record("DEC-4",
            new StudioDecisionStep(StudioChanges.Kind, Start, StudioDecisionStatuses.Decided, "apply", null, [Decider("commit:Owner", "apply", Start, "outside-studio")]))));
        Assert.False(TeamFigures.IsTeamDecision(Record("DEC-5",
            new StudioDecisionStep("choice-recorded", Start, StudioDecisionStatuses.Decided, "a", null, [Decider("human:owner", "a", Start, "owner")]))));
        Assert.True(TeamFigures.IsTeamDecision(Record("DEC-6",
            new StudioDecisionStep("requested", Start, StudioDecisionStatuses.Open, null, null, []))));
    }

    [Fact]
    public void Direction_weeks_and_template_rows()
    {
        Assert.Equal("better", TeamFigures.Direction(TeamFigures.Overrides, 10, 20));
        Assert.Equal("worse", TeamFigures.Direction(TeamFigures.DepartmentStatus, 1, 2));
        Assert.Equal("same", TeamFigures.Direction(TeamFigures.Cost, 0.1, 0.1));
        Assert.Null(TeamFigures.Direction(TeamFigures.Cost, null, 0.1));
        Assert.Equal(new DateOnly(2026, 11, 9), TeamFigures.Week(new DateTime(2026, 11, 15, 23, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(new DateOnly(2026, 11, 16), TeamFigures.Week(new DateTime(2026, 11, 16, 0, 0, 0, DateTimeKind.Utc)));

        var combined = TeamFigures.Combine(
        [
            [new(TeamFigures.Overrides, 10, 1), new(TeamFigures.DepartmentStatus, 2, 1)],
            [new(TeamFigures.Overrides, 40, 3), new(TeamFigures.DepartmentStatus, 1, 2)],
        ]).ToDictionary(value => value.Figure);
        Assert.Equal((32.5, 4), (combined[TeamFigures.Overrides].Value!.Value, combined[TeamFigures.Overrides].Basis));
        Assert.Equal(1, combined[TeamFigures.DepartmentStatus].Value);
        Assert.Null(combined[TeamFigures.Cost].Value);
    }
}
