using AgentStudio.Goals;

namespace AgentStudio.MorningRound;

/// <summary>Chief of staff: the open questions, the release that waits and the goals.</summary>
internal static class ChiefOfStaffBoard
{
    internal static RoundRoleBoard Build(RoundBoardInput input)
    {
        var (questions, goals) = (input.Facts.Questions, input.Facts.Goals);
        var due = questions.Facts is { } asked ? Due(asked, input.Clock) : null;
        var state = goals.Facts is { } known ? Goals(known) : null;
        return new(
        [
            RoundRoleBoard.Figure(questions, "open questions", facts => OpenQuestions(facts, input.Clock)),
            RoundRoleBoard.Figure(questions, "answers due today", _ => DueToday(due!)),
            RoundRoleBoard.Figure(goals, "goals on course", _ => new(Text(state!.OnCourse), state.OnCourse == 1 ? "goal on course" : "goals on course",
                state.Watch == 0 ? "none to watch" : $"{state.Watch} to watch", state.Watch == 0 ? RoundJudgements.Good : RoundJudgements.Watch)),
        ],
        RoundRoleBoard.ByDay(
            input.Stored("Open questions", RoundFigureKeys.OpenQuestions, questions.Facts?.Items.Count, RoundWords.Number, RoundRoleBoard.Less),
            input.Stored("Answers due that day", RoundFigureKeys.DueToday, due?.Today.Count, RoundWords.Number, null),
            input.Stored("Goals on course", RoundFigureKeys.GoalsOnCourse, state?.OnCourse, RoundWords.Number, RoundRoleBoard.More),
            input.Stored("Goals to watch", RoundFigureKeys.GoalsOnWatch, state?.Watch, RoundWords.Number, RoundRoleBoard.Less)),
        [
            RoundRoleBoard.Widget(input, "decision-clock", questions, _ => DecisionClock(due!, input.Clock)),
            RoundRoleBoard.Widget(input, "release-check", input.Facts.Release, ReleaseCheck),
            RoundRoleBoard.Widget(input, "goals-state", goals, _ => GoalsState(state!)),
        ]);
    }

    /// <summary>The figure of the round page, <c>questionsFigure</c>.</summary>
    internal static RoundHeadline OpenQuestions(QuestionFacts facts, RoundClock clock)
    {
        var count = facts.Items.Count;
        var oldest = count == 0 ? TimeSpan.Zero : clock.NowUtc - facts.Items.Min(item => item.WaitingSinceUtc);
        return new(Text(count), count == 1 ? "open question" : "open questions",
            facts.Unread > 0 ? $"{RoundWords.Counted(facts.Unread, "source", "sources")} could not be read"
                : count > 0 ? $"oldest {RoundWords.Wait(oldest)}" : "nothing waits",
            facts.Unread > 0 || oldest > TimeSpan.FromDays(1) ? RoundJudgements.Watch
                : count == 0 ? RoundJudgements.Good : RoundJudgements.Same);
    }

    /// <summary>The values of today that only the snapshot of the board keeps.</summary>
    internal static void Collect(RoundBoardFacts facts, RoundClock clock, IDictionary<string, double> values)
    {
        // A list with unread sources is too short, so it is no value to compare with later.
        if (facts.Questions.Facts is { Unread: 0 } questions)
        {
            values[RoundFigureKeys.OpenQuestions] = questions.Items.Count;
            values[RoundFigureKeys.DueToday] = Due(questions, clock).Today.Count;
        }
        if (facts.Goals.Facts is { } goals)
        {
            var state = Goals(goals);
            values[RoundFigureKeys.GoalsOnCourse] = state.OnCourse;
            values[RoundFigureKeys.GoalsOnWatch] = state.Watch;
        }
    }

    private sealed record DueAnswers(IReadOnlyList<WaitingQuestion> Today, int Overdue, int Tomorrow);

    private static DueAnswers Due(QuestionFacts facts, RoundClock clock)
    {
        int On(int days) => facts.Items.Count(item => item.DueUtc is { } at && clock.Day(at) == clock.Today.AddDays(days));
        return new([.. facts.Items.Where(item => item.DueUtc is { } at && clock.Day(at) == clock.Today).OrderBy(item => item.DueUtc)],
            facts.Items.Count(item => item.DueUtc is { } at && clock.Day(at) < clock.Today), On(1));
    }

    private static RoundHeadline DueToday(DueAnswers due) => new(Text(due.Today.Count),
        due.Today.Count == 1 ? "answer due today" : "answers due today", due.Overdue == 0 ? "none overdue" : $"{due.Overdue} overdue",
        due.Overdue > 0 ? RoundJudgements.Worse : due.Today.Count > 0 ? RoundJudgements.Watch : RoundJudgements.Good);

    private static RoundFinding DecisionClock(DueAnswers due, RoundClock clock) => new(DueToday(due),
        new RoundDeadlinesChart(clock.Utc(clock.Today), clock.Utc(clock.Today.AddDays(1)),
            [.. due.Today.Select(item => new RoundDeadline(item.DueUtc!.Value, item.Label, item.Title))])
        {
            After = due.Tomorrow == 0 ? "No answer is due tomorrow"
                : $"{RoundWords.Counted(due.Tomorrow, "answer is", "answers are")} due tomorrow",
        });

    private static RoundFinding ReleaseCheck(ReleaseFacts facts)
    {
        if (facts.Release is not { } release)
            return new(new("None", "no release waits", "", RoundJudgements.Same), new RoundListChart([]));
        RoundListRow[] rows =
        [
            Point("Checks", release.ChecksGreen, "Green", "Red"),
            Point("Way back", release.WayBackReady, release.WayBack ?? "Ready", release.WayBack ?? "No earlier release to go back to"),
            Point("Data format", release.DataCompatible, "Works with the running version", "Does not work with the running version"),
            // No service checks the sign-in of a release before it runs.
            Point("Sign-in", null, "", ""),
        ];
        var good = rows.Count(row => row.Tone == RoundJudgements.Good);
        var open = rows.Where(row => row.Tone == RoundJudgements.Watch).Select(row => row.Label.ToLowerInvariant()).ToArray();
        return new(new($"{good} of {rows.Length}", $"points in order for {release.Name}", $"not measured: {string.Join(", ", open)}",
            rows.Any(row => row.Tone == RoundJudgements.Worse) ? RoundJudgements.Worse : RoundJudgements.Watch), new RoundListChart(rows));
    }

    private static RoundListRow Point(string label, bool? good, string yes, string no) => good switch
    {
        true => new(label, yes, RoundJudgements.Good),
        false => new(label, no, RoundJudgements.Worse),
        null => new(label, RoundRoleBoard.NotMeasuredWords, RoundJudgements.Watch),
    };

    private sealed record GoalCounts(int Reached, int OnCourse, int Watch);

    /// <summary>
    /// The stored states of <c>GoalContracts</c> and the computed ones of <see cref="GoalSteeringStates"/>.
    /// Drafts, paused goals and dropped ones are on none of the three sides.
    /// </summary>
    private static GoalCounts Goals(GoalFacts facts) => new(
        facts.States.Count(state => state == "achieved"),
        facts.States.Count(state => state is "active" or GoalSteeringStates.Running or "healthy"),
        facts.States.Count(state => state is GoalSteeringStates.WaitingForOwner or GoalSteeringStates.Stalled
            or GoalSteeringStates.AtRisk or "breached"));

    private static RoundFinding GoalsState(GoalCounts state)
    {
        var all = state.Reached + state.OnCourse + state.Watch;
        if (all == 0) return RoundFinding.NotMeasured("The project has no goal in work and none it reached.");
        return new(new($"{state.OnCourse} of {all}", "goals on course", state.Watch == 0 ? "none to watch" : $"{state.Watch} to watch",
                state.Watch == 0 ? RoundJudgements.Good : RoundJudgements.Watch),
            new RoundPartsChart(
            [
                new("Reached", state.Reached, RoundTones.Good), new("On course", state.OnCourse, RoundTones.Data),
                new("Watch", state.Watch, RoundTones.Watch),
            ]));
    }

    private static string Text(int count) => RoundWords.Number(count);
}
