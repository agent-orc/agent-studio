using AgentStudio.DecisionRecords;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: every evaluation receives its own "now"; the dates never meet the wall clock.

/// <summary>AGT-4978: before and after figures of a change over fixture runs, and the outcome they give.</summary>
public sealed class ChangeEffectCalculatorTests
{
    private static readonly DateTime Changed = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly StudioEffectArea Member = new("member", StudioVersionKinds.TeamMember, "prs_effect", [], ["prs_effect"]);

    [Fact]
    public void A_model_change_whose_cost_per_run_falls_beyond_its_weekly_variation_is_better()
    {
        // Before: two weeks at 1.00 and 1.05 USD per run, so the week-to-week variation is 0.05.
        var runs = Runs(-14, 10, 1.00).Concat(Runs(-7, 10, 1.05)).Concat(Runs(0, 20, 0.60, hours: 12)).ToArray();
        var decisions = Decisions(-14, 6).Concat(Decisions(-7, 6)).Concat(Decisions(0, 6)).ToArray();

        var effect = Evaluate(runs, decisions, Changed.AddDays(15));

        Assert.Equal(StudioChangeEffectStates.Closed, effect.State);
        Assert.Equal(StudioChangeOutcomes.Better, effect.Outcome);
        // The window closes after 14 days, once the 20th affected run happened earlier.
        Assert.Equal(Changed.AddDays(14), effect.After.EndUtc);
        Assert.Equal((Changed.AddDays(-14), 20, 20), (effect.Before.StartUtc, effect.Before.Runs, effect.After.Runs));
        var cost = Figure(effect, MemberFigures.CostPerRun);
        Assert.Equal<(double?, double?, double?, string)>((1.025, 0.6, 0.05, StudioEffectMovements.Better),
            (cost.Before, cost.After, cost.Variation, cost.Movement));
        Assert.Equal(new double?[] { 1.0, 1.05 }, cost.BeforeWeeks);
        // Acceptance stays at 100 percent; overrides and later errors stay at zero.
        var acceptance = Figure(effect, MemberFigures.Acceptance);
        Assert.Equal<(double?, double?, string)>((100.0, 100.0, StudioEffectMovements.WithinVariation),
            (acceptance.Before, acceptance.After, acceptance.Movement));
        Assert.Equal(StudioEffectMovements.WithinVariation, Figure(effect, MemberFigures.Overrides).Movement);
        Assert.Equal(StudioEffectMovements.WithinVariation, Figure(effect, MemberFigures.LaterErrors).Movement);
        Assert.Equal(StudioEffectMovements.Unknown, Figure(effect, MemberFigures.RoundsPerCard).Movement);
    }

    [Fact]
    public void A_cost_drop_with_more_owner_overrides_has_no_visible_effect_and_overrides_alone_are_worse()
    {
        var runs = Runs(-14, 10, 1.00).Concat(Runs(-7, 10, 1.05)).Concat(Runs(0, 20, 0.60, hours: 12)).ToArray();
        var before = Decisions(-14, 6).Concat(Decisions(-7, 6)).ToArray();
        var overridden = Decisions(0, 6, overridden: 3).ToArray();

        var mixed = Evaluate(runs, [.. before, .. overridden], Changed.AddDays(15));
        Assert.Equal(StudioChangeOutcomes.NoVisibleEffect, mixed.Outcome);
        Assert.Equal(StudioEffectMovements.Worse, Figure(mixed, MemberFigures.Overrides).Movement);
        Assert.Contains("both ways", mixed.Reason, StringComparison.Ordinal);

        var steady = Runs(-14, 10, 1.00).Concat(Runs(-7, 10, 1.05)).Concat(Runs(0, 20, 1.02, hours: 12)).ToArray();
        var worse = Evaluate(steady, [.. before, .. overridden], Changed.AddDays(15));
        Assert.Equal(StudioChangeOutcomes.Worse, worse.Outcome);
        Assert.Equal(StudioEffectMovements.WithinVariation, Figure(worse, MemberFigures.CostPerRun).Movement);
    }

    [Fact]
    public void Another_change_in_the_same_area_decides_not_attributable_before_the_figures()
    {
        var runs = Runs(-14, 10, 1.00).Concat(Runs(-7, 10, 1.05)).Concat(Runs(0, 20, 0.60, hours: 12)).ToArray();
        EffectEvent[] events =
        [
            new("change", Changed.AddDays(3), "Change team member settings prs_effect", "DEC-INST-9", true),
            new("change", Changed.AddDays(4), "Change prompt elsewhere", "DEC-INST-10", false),
            new("platform", Changed.AddDays(5), "Platform deploy aaa to bbb", null, false),
            // Outside the windows: listed nowhere.
            new("change", Changed.AddDays(-40), "Change long before", "DEC-INST-3", true),
        ];

        var effect = Evaluate(runs, Decisions(-14, 6).ToArray(), Changed.AddDays(15), events);

        Assert.Equal(StudioChangeOutcomes.NotAttributable, effect.Outcome);
        Assert.Equal(new string?[] { "DEC-INST-9", "DEC-INST-10", null }, effect.Overlaps.Select(overlap => overlap.DecisionId));
        Assert.Equal([true, false, false], effect.Overlaps.Select(overlap => overlap.SameArea));
    }

    [Fact]
    public void A_window_waits_for_both_14_days_and_20_runs_and_is_still_measuring_after_60_days()
    {
        var runs = Runs(0, 8, 0.5, hours: 24).ToArray();

        var open = Evaluate(runs, [], Changed.AddDays(15));
        Assert.Equal<(string, string?, int)>((StudioChangeEffectStates.Measuring, null, 8), (open.State, open.Outcome, open.After.Runs));
        Assert.Equal("Measuring until 20 affected runs (8 so far).", open.Reason);
        // While open, the before-window grows with the after-window.
        Assert.Equal(Changed.AddDays(-15), open.Before.StartUtc);

        var late = Evaluate(runs, [], Changed.AddDays(61));
        Assert.Equal<(string, string?)>((StudioChangeEffectStates.StillMeasuring, null), (late.State, late.Outcome));
        Assert.Equal(Changed.AddDays(61), late.After.EndUtc);

        // Twenty runs in three days still wait for the 14th day.
        var early = Evaluate(Runs(0, 20, 0.5, hours: 3).ToArray(), [], Changed.AddDays(5));
        Assert.Equal(StudioChangeEffectStates.Measuring, early.State);
        Assert.Equal("Measuring until 14 days on 2026-12-15.", early.Reason);
    }

    [Fact]
    public void Instruction_figures_count_only_runs_that_used_the_new_version_after_the_change()
    {
        MemberRunFacts[] runs =
        [
            new("old-1", Changed.AddDays(-10), false, 2.0, []),
            new("old-2", Changed.AddDays(-3), false, 2.2, []),
            // Pinned to the old version after the change: neither window counts it.
            new("old-3", Changed.AddDays(1), false, 9.0, []),
            new("new-1", Changed.AddDays(2), true, 1.0, []),
        ];

        var before = MemberFigures.Measure(runs, [])(Changed.AddDays(-14), Changed, false);
        var after = MemberFigures.Measure(runs, [])(Changed, Changed.AddDays(14), true);

        Assert.Equal<(double?, int)>((2.1, 2), (Value(before, MemberFigures.CostPerRun), Basis(before, MemberFigures.CostPerRun)));
        Assert.Equal<(double?, int)>((1.0, 1), (Value(after, MemberFigures.CostPerRun), Basis(after, MemberFigures.CostPerRun)));
    }

    [Fact]
    public void Variation_is_the_largest_change_between_consecutive_weeks_with_a_value()
    {
        Assert.Null(ChangeEffectCalculator.Variation([1.0, null]));
        Assert.Equal(0.3, ChangeEffectCalculator.Variation([1.0, null, 1.2, 0.9]));
    }

    private static StudioChangeEffect Evaluate(MemberRunFacts[] runs, MemberDecisionFacts[] decisions, DateTime now,
        IReadOnlyList<EffectEvent>? events = null) =>
        ChangeEffectCalculator.Evaluate(new("DEC-INST-1", Changed, Member, MemberFigures.All,
            runs.Select(run => new EffectRun(run.Run, run.AtUtc, run.UsedAfterVersion)).ToArray(), events ?? [],
            MemberFigures.Measure(runs, decisions)), now);

    /// <summary>Runs of one team member, one every <paramref name="hours"/> hours from a day relative to the change.</summary>
    private static IEnumerable<MemberRunFacts> Runs(int day, int count, double cost, int hours = 6) =>
        Enumerable.Range(0, count).Select(index => new MemberRunFacts($"team-member:ws:{day}:{index}",
            Changed.AddDays(day).AddHours(index * hours + 1), null, cost, []));

    private static IEnumerable<MemberDecisionFacts> Decisions(int day, int count, int overridden = 0) =>
        Enumerable.Range(0, count).Select(index => new MemberDecisionFacts($"DEC-{day}-{index}",
            Changed.AddDays(day).AddHours(index * 12 + 2), null, true, index < overridden, 0));

    private static StudioEffectFigure Figure(StudioChangeEffect effect, string id) =>
        effect.Figures.Single(figure => figure.Figure == id);

    private static double? Value(IReadOnlyList<TeamFigureValue> values, string id) => values.Single(value => value.Figure == id).Value;

    private static int Basis(IReadOnlyList<TeamFigureValue> values, string id) => values.Single(value => value.Figure == id).Basis;
}
