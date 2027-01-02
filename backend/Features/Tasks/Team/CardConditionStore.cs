using System.Globalization;
using AgentStudio.Review;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>
/// The acceptance conditions of a card and their later checks (AGT-5870). The answers stay in the
/// review report; a check is one more row in the timeline of the card, bound to the attempt that
/// gave the answer, so a new answer starts without it.
/// </summary>
public sealed class CardConditionStore(TimelineLog timeline)
{
    private const string AttemptKey = "attemptId", NumberKey = "number", ConditionKey = "condition", ByKey = "by";

    internal CardConditions Read(TaskInfo card) => Read(card, CardReviewVerdicts.Read(card));

    internal CardConditions Read(TaskInfo card, IReadOnlyList<CardReviewVerdicts> rounds)
    {
        var brief = ShortBrief.ReadBrief(card);
        var texts = brief is null ? [] : ShortBriefReader.Conditions(brief);
        if (Answer(rounds, texts) is not var (round, answers))
            return new(false, null, null, null, texts.Select((text, index) =>
                new CardCondition(index + 1, text, null, null, null, null, null, null)).ToArray());

        var chain = Chain(rounds, round);
        var checks = timeline.ReadHistory(card.FolderPath, row => row.Kind == TimelineEventKinds.ConditionChecked
            && row.Details is { } details && chain.Contains(details.GetValueOrDefault(AttemptKey) ?? "")).ToArray();
        return new(true, round.AttemptId, round.Number, round.FinishedAt, answers.Select(answer =>
        {
            var check = checks.LastOrDefault(row => Is(row, answer.Number, answer.Text!));
            return new CardCondition(answer.Number, answer.Text!, answer.State, answer.Proof, answer.Kind, answer.Reference, answer.Reason,
                check is null ? null : new(check.Details!.GetValueOrDefault(ByKey) ?? check.Actor,
                    new DateTimeOffset(DateTime.SpecifyKind(check.Ts, DateTimeKind.Utc)), check.Summary));
        }).ToArray());
    }

    /// <summary>Stores who answered the objection, when and why. True when the check is stored, also when it was before.</summary>
    internal bool Check(TaskInfo card, string attemptId, CardCondition condition, string actor, string by, string reason, DateTimeOffset at)
        => timeline.Append(card.FolderPath, new TimelineEvent
        {
            Ts = at.UtcDateTime, Kind = TimelineEventKinds.ConditionChecked, Actor = actor, Summary = reason,
            Details = new()
            {
                [AttemptKey] = attemptId, [NumberKey] = condition.Number.ToString(CultureInfo.InvariantCulture),
                [ConditionKey] = condition.Text, [ByKey] = by,
            },
        }, row => row.Kind == TimelineEventKinds.ConditionChecked
            && row.Details?.GetValueOrDefault(AttemptKey) == attemptId && Is(row, condition.Number, condition.Text));

    private static bool Is(TimelineEvent row, int number, string text)
        => row.Details?.GetValueOrDefault(NumberKey) == number.ToString(CultureInfo.InvariantCulture)
            && row.Details.GetValueOrDefault(ConditionKey) == text;

    /// <summary>
    /// The answers that hold for the latest reviewed delivery. A round that skipped the aspect keeps the
    /// answers of an earlier round for the same commit; an answer to another brief never counts.
    /// </summary>
    internal static (CardReviewVerdicts Round, IReadOnlyList<ReviewConditionDto> Answers)? Answer(
        IReadOnlyList<CardReviewVerdicts> rounds, IReadOnlyList<string> texts)
    {
        var commit = rounds.LastOrDefault()?.Commit;
        foreach (var round in rounds.Reverse())
        {
            if (!string.Equals(round.Commit, commit, StringComparison.OrdinalIgnoreCase)) return null;
            if (round.Of(ReviewConditionPolicy.Aspect) is not { } verdict) continue;
            return verdict.Conditions is { } answers && answers.Select(answer => answer.Text).SequenceEqual(texts)
                ? (round, answers) : null;
        }
        return null;
    }

    /// <summary>The attempt with the answers and those it carried them over from.</summary>
    private static HashSet<string> Chain(IReadOnlyList<CardReviewVerdicts> rounds, CardReviewVerdicts round)
    {
        var chain = new HashSet<string>(StringComparer.Ordinal);
        for (var id = round.AttemptId; id is not null && chain.Add(id);)
            id = rounds.FirstOrDefault(item => item.AttemptId == id)?.Of(ReviewConditionPolicy.Aspect)?.CarriedOverFrom;
        return chain;
    }
}
