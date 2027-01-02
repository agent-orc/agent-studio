namespace AgentStudio.MorningRound;

/// <summary>Release manager: what went live, how long the switch took and what waits.</summary>
internal static class ReleaseManagerBoard
{
    private const int Shown = 7;
    /// <summary>A deploy should switch within this many minutes.</summary>
    private const double GoalMinutes = 5;
    private const string NoDeploy = "No finished deploy is stored.";

    internal static RoundRoleBoard Build(RoundBoardInput input)
    {
        var deploys = input.Facts.Deploys;
        // The last deploys are those of Production where the project has one; Staging runs the same cards before.
        var runs = deploys.Facts is not { } facts ? []
            : facts.Runs.Any(run => run.Production) ? facts.Runs.Where(run => run.Production).ToArray() : facts.Runs;
        var succeeded = runs.Where(run => run.Succeeded).ToArray();
        return new(
        [
            RoundRoleBoard.Figure(deploys, "deploys in 7 days", all => DeploysOfAWeek(all, input.Clock)),
            RoundRoleBoard.Figure(deploys, "cards in the last deploy", _ => CardsHeadline(succeeded)
                ?? RoundRoleBoard.NoFigure("cards in the last deploy", NoDeploy)),
            RoundRoleBoard.Figure(deploys, "to switch in the last deploy", _ => SwitchHeadline(succeeded)
                ?? RoundRoleBoard.NoFigure("to switch in the last deploy", NoDeploy)),
        ],
        Compare(runs, input.Clock),
        [
            RoundRoleBoard.Widget(input, "cards-per-deploy", deploys, _ => CardsPerDeploy(succeeded, input.Clock)),
            RoundRoleBoard.Widget(input, "switch-time", deploys, _ => SwitchTime(succeeded, input.Clock)),
            RoundRoleBoard.Widget(input, "next-release", input.Facts.NextRelease, NextRelease),
        ]);
    }

    /// <summary>The figure of the round page, <c>deploysFigure</c>: the finished runs of all environments.</summary>
    internal static RoundHeadline DeploysOfAWeek(DeployFacts facts, RoundClock clock)
    {
        var week = facts.Runs.Where(run => run.CreatedAtUtc >= clock.NowUtc.AddDays(-7)).ToArray();
        var failed = week.Count(run => !run.Succeeded);
        return new(RoundWords.Number(week.Length), week.Length == 1 ? "deploy in 7 days" : "deploys in 7 days",
            failed > 0 ? $"{failed} failed" : week.Length > 0 ? "none failed" : "no deploy finished",
            failed > 0 ? RoundJudgements.Watch : week.Length > 0 ? RoundJudgements.Good : RoundJudgements.Same);
    }

    private static RoundHeadline? CardsHeadline(IReadOnlyList<DeployRun> runs)
    {
        var known = runs.Where(run => run.Cards is not null).Take(Shown).Select(run => run.Cards!.Value).ToArray();
        return known.Length == 0 ? null : new(RoundWords.Number(known[0]), known[0] == 1 ? "card in the last deploy" : "cards in the last deploy",
            known.Length == 1 ? "the only deploy stored" : $"on average {RoundWords.Number(known.Skip(1).Average())} before", RoundJudgements.Same);
    }

    private static RoundHeadline? SwitchHeadline(IReadOnlyList<DeployRun> runs)
        => runs.FirstOrDefault(run => run.Minutes is not null)?.Minutes is not { } minutes ? null
            : new($"{RoundWords.Number(minutes)} min", "to switch in the last deploy", $"goal {RoundWords.Number(GoalMinutes)} min",
                minutes <= GoalMinutes ? RoundJudgements.Good : RoundJudgements.Watch);

    private static RoundFinding CardsPerDeploy(IReadOnlyList<DeployRun> runs, RoundClock clock)
    {
        if (CardsHeadline(runs) is not { } headline) return RoundFinding.NotMeasured(NoDeploy);
        return new(headline, new RoundColumnsChart("cards", Columns(runs, run => run.Cards, clock)));
    }

    private static RoundFinding SwitchTime(IReadOnlyList<DeployRun> runs, RoundClock clock)
    {
        if (SwitchHeadline(runs) is not { } headline) return RoundFinding.NotMeasured(NoDeploy);
        return new(headline, new RoundColumnsChart("min", Columns(runs, run => run.Minutes, clock)) { Goal = new("Goal", GoalMinutes) });
    }

    /// <summary>The newest runs with a value, oldest first, the last one highlighted.</summary>
    private static RoundPoint[] Columns(IReadOnlyList<DeployRun> runs, Func<DeployRun, double?> value, RoundClock clock)
        => [.. runs.Where(run => value(run) is not null).Take(Shown).Select((run, index) =>
            new RoundPoint(Moment(run, clock), RoundWords.OneDecimal(value(run)!.Value)) { Highlighted = index == 0 ? true : null }).Reverse()];

    private static string Moment(DeployRun run, RoundClock clock) => RoundWords.DayTime(clock.Local(run.FinishedAtUtc ?? run.CreatedAtUtc));

    private static RoundComparison Compare(IReadOnlyList<DeployRun> runs, RoundClock clock)
    {
        var last = Enumerable.Range(0, 3).Select(index => index < runs.Count ? runs[index] : null).ToArray();
        double?[] Of(Func<DeployRun, double?> value) => [.. last.Select(run => run is null ? null : value(run))];
        return new([.. last.Select(run => run is null ? RoundWords.Missing : Moment(run, clock))],
        [
            RoundRoleBoard.Row("Cards", Of(run => run.Cards), RoundWords.Number, null),
            RoundRoleBoard.Row("Minutes to switch", Of(run => run.Minutes), RoundWords.Number, RoundRoleBoard.Less),
            RoundRoleBoard.Row("Result", Of(run => run.Succeeded ? 1 : 0), value => value > 0 ? "Succeeded" : "Failed", RoundRoleBoard.More),
        ]);
    }

    private static RoundFinding NextRelease(NextReleaseFacts facts)
    {
        // A change that needs care counts there even when the card is marked as quick.
        var parts = facts.Cards.GroupBy(card => Careful.FirstOrDefault(name => card.Flags?.Contains(name) == true)
                ?? (card.Quick ? Quick : card.Flags is null ? NotClassified : card.Flags.Contains(InterfaceOnly) ? InterfaceOnly : OtherChange))
            .ToDictionary(group => group.Key, group => group.Count());
        var careful = Careful.Sum(name => parts.GetValueOrDefault(name));
        return new(new(RoundWords.Number(facts.Cards.Count), facts.Cards.Count == 1 ? "card waits for the next deploy" : "cards wait for the next deploy",
                careful == 0 ? "" : $"{RoundWords.Counted(careful, "card needs", "cards need")} care",
                careful == 0 ? RoundJudgements.Same : RoundJudgements.Watch),
            new RoundPartsChart([.. Classes.Where(row => parts.ContainsKey(row.Label)).Select(row => new RoundPart(row.Label, parts[row.Label], row.Tone))]));
    }

    private const string Quick = "Quick change";
    private const string InterfaceOnly = "Interface only";
    private const string OtherChange = "Other change";
    private const string NotClassified = "Not classified";
    /// <summary>The flags of <c>WaitingDelivery.PathFlags</c> that need care, the most far-reaching first.</summary>
    private static readonly string[] Careful = ["Changes stored data", "Changes the runner contract", "Changes start-up"];
    private static readonly (string Label, string Tone)[] Classes =
    [
        (Quick, RoundTones.Good), (InterfaceOnly, RoundTones.Good), (OtherChange, RoundTones.Data),
        .. Careful.Select(name => (name, RoundTones.Watch)), (NotClassified, RoundTones.Quiet),
    ];
}
