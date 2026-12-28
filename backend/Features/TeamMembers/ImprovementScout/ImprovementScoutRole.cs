using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Improvements;

namespace AgentStudio.TeamMembers;

/// <summary>The stored figures of one project the scout may read. <see cref="Newest"/> is null without a list.</summary>
internal sealed record ImprovementScoutProject(string Id, string Name, ImprovementLossList? Newest,
    IReadOnlyList<ImprovementCard> Cards);

/// <summary>A draft card of the scout that was not stored; the rest of its answer was.</summary>
internal sealed record ImprovementRefusedDraft(string Title, string Reason, string Detail);

/// <summary>
/// The Improvement scout's measured side (AGT-5424): which losses and improvement
/// cards open its grounds, which of its draft cards are refused, and the first
/// line of its report. Every rule takes plain facts and reads nothing itself.
/// </summary>
internal static class ImprovementScoutRole
{
    internal const string Id = "improvement-scout";
    internal const string LossSourceKind = "improvement-loss";
    internal const string CardSourceKind = "improvement-card";
    internal const string LossUnknown = "improvement-loss-unknown";
    internal const string AlreadyOpen = "improvement-already-open";
    internal const string TargetMissing = "improvement-target-missing";
    internal const int MaxLosses = 8;
    internal const int MaxSourceBytes = 3_500;
    internal const string ReportLineKey = "improvement-report-lead";

    private const int ClosedCardDays = 30;
    internal const int TopWeight = 100;
    private const string ClosedSuffix = ":closed";

    internal const string Prompt = "The improvement-loss sources are the measured losses, largest first, and the improvement-card sources are " +
        "earlier improvement cards. Every proposal with draftCard true also needs improvement: " +
        "{\"lossKey\":\"coding.build\",\"targetMinutesPerCard\":20}. lossKey is the last part of an improvement-loss ref " +
        "of the same project, and the target is smaller than the measured minutes per card. Leave improvement out of every other item. " +
        "The platform refuses a draft card for a loss that is not in these grounds or already has an open card or draft. " +
        "It writes the first report line with the largest loss and the checks that closed.\n" + ImprovementScoutLessons.Prompt;

    /// <summary>The source reference of the closed check of a card.</summary>
    internal static string ClosedRef(string card) => $"{CardSourceKind}:{card}{ClosedSuffix}";

    internal static bool Is(TeamMemberActivationV1 activation) => (activation.RoleId ?? activation.Descriptor.Id) == Id;

    /// <summary>The area of a loss key, or null for a key without one.</summary>
    internal static string? Area(string lossKey) => lossKey switch
    {
        "wait.coding-slot" => "improvement.capacity-economics",
        "wait.review-slot" or "rework.findings" => "improvement.review-quality",
        "wait.integration-lane" or "wait.system-hold" or "rework.conflict" or "rework.no-delivery"
            => "improvement.delivery-integrity",
        _ when lossKey.StartsWith("coding.", StringComparison.Ordinal) => "improvement.capacity-economics",
        _ when lossKey.StartsWith("review.", StringComparison.Ordinal) => "improvement.review-quality",
        _ => null,
    };

    /// <summary>
    /// The sources that lead the grounds, at most <see cref="MaxSourceBytes"/>. Losses come first. Of the cards,
    /// checks that no report has shown yet or that have no lesson precede the open cards, and older results come last.
    /// </summary>
    /// <param name="items">The items of the workspace; they tell which lessons wait or were rejected.</param>
    internal static IReadOnlyList<TeamMemberGroundsSourceV1> Sources(TeamMemberActivationV1 activation,
        IReadOnlyList<ImprovementScoutProject> projects, IReadOnlySet<string> reportedRefs, IReadOnlyList<TeamMemberItemV1> items, DateOnly today,
        JsonSerializerOptions json, List<string> omitted)
    {
        var losses = TeamMemberGroundsPolicy.Filter(activation, projects
            .SelectMany(project => (project.Newest?.Losses ?? []).Select(loss => (project, loss)))
            .OrderByDescending(row => row.loss.Hours)
            .Select(row => LossSource(row.project, row.loss)));
        var cards = TeamMemberGroundsPolicy.Filter(activation, projects
            .SelectMany(project => project.Cards.Where(card => card.State != ImprovementStates.Closed || card.Lesson is null
                    || ClosedSince(card, today.AddDays(-ClosedCardDays)))
                .Select(card => (card, source: CardSource(project, card, items))))
            .OrderBy(row => row.card.State != ImprovementStates.Closed ? 1
                : row.card.Lesson is null || !reportedRefs.Contains(row.source.Ref) ? 0 : 2)
            .Select(row => row.source));

        var selected = new List<TeamMemberGroundsSourceV1>();
        var bytes = 0;
        var full = false;
        foreach (var source in losses.Take(MaxLosses).Concat(cards))
        {
            var cost = JsonSerializer.SerializeToUtf8Bytes(source, json).Length + 1;
            full |= bytes + cost > MaxSourceBytes;
            if (full)
            {
                omitted.Add(source.Ref);
                continue;
            }
            selected.Add(source);
            bytes += cost;
        }
        omitted.AddRange(losses.Skip(MaxLosses).Select(source => source.Ref));
        return selected;
    }

    /// <summary>
    /// Takes the draft cards out of an answer that break a rule of improvement cards, with one reason each.
    /// Everything else stays as it is and is validated afterwards.
    /// </summary>
    /// <param name="cardsOf">The improvement cards of a project, by its display name.</param>
    /// <param name="targetError">Why the target cannot be stored, or null.</param>
    internal static (TeamMemberOccurrenceResponseV1 Response, IReadOnlyList<ImprovementRefusedDraft> Refused) ReviewDrafts(
        TeamMemberOccurrenceResponseV1 response, TeamMemberGroundsV1 grounds, IReadOnlyList<TeamMemberItemV1> existing,
        Func<string, IReadOnlyList<ImprovementCard>> cardsOf, Func<string, SetImprovementRequest, string?> targetError)
    {
        var kept = new List<TeamMemberItemDraftV1>(response.Items.Count);
        var refused = new List<ImprovementRefusedDraft>();
        var taken = new HashSet<(string Project, string LossKey)>();
        var lessons = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in response.Items)
        {
            // The validator refuses these shapes for every role.
            if (item is not { Kind: TeamMemberItemKinds.Proposal } || !item.DraftCard && item.Lesson is null || item.Evidence.Any(evidence => evidence is null))
            {
                kept.Add(item!);
                continue;
            }
            var draft = item;
            if (item.Lesson is not null)
            {
                var (prepared, reason, detail) = ImprovementScoutLessons.Prepare(item, grounds, existing,
                    item.Project is { } project ? cardsOf(project) : []);
                if (prepared is null || !lessons.Add(prepared.FingerprintKey))
                {
                    refused.Add(Refuse(item, reason ?? ImprovementScoutLessons.NotOpen, detail ?? "The answer has another lesson for this card."));
                    continue;
                }
                draft = prepared;
            }
            if (!draft.DraftCard)
            {
                kept.Add(draft);
                continue;
            }
            if (Refusal(draft, out var improvement) is { } refusal)
            {
                refused.Add(refusal);
                continue;
            }
            taken.Add((draft.Project!.ToUpperInvariant(), improvement!.LossKey!));
            kept.Add(draft with { Improvement = improvement });
        }
        return (response with { Items = kept }, refused);

        ImprovementRefusedDraft? Refusal(TeamMemberItemDraftV1 item, out SetImprovementRequest? improvement)
        {
            improvement = item.Improvement;
            var model = item.ModelCard is { } named
                ? grounds.AllowedProjects.SelectMany(cardsOf).FirstOrDefault(card => card.Key.Equals(named.Trim(), StringComparison.OrdinalIgnoreCase)) : null;
            if (ImprovementScoutLessons.RepeatsTakenBack(item, grounds, model) is { } repeats)
                return Refuse(item, ImprovementScoutLessons.AlreadyRejected, repeats);
            if (improvement is null) return Refuse(item, TargetMissing, "The draft names no loss and no target.");
            var key = improvement.LossKey?.Trim() ?? "";
            improvement = improvement with { LossKey = key };
            if (item.Project is not { } project || key.Length == 0 || !grounds.Sources.Any(source => source.Kind == LossSourceKind
                    && string.Equals(source.Project, project, StringComparison.OrdinalIgnoreCase)
                    && source.Ref.EndsWith(":" + key, StringComparison.Ordinal)))
                return Refuse(item, LossUnknown, $"The loss '{Cut(key, 60)}' is not in the grounds of this session.");
            if (cardsOf(project).FirstOrDefault(card => card.LossKey == key && card.State != ImprovementStates.Closed) is { } open)
                return Refuse(item, AlreadyOpen, $"{open.Key} for {key} is {open.State}.");
            var fingerprint = TeamMemberFingerprint.Compute(item, grounds);
            if (taken.Contains((project.ToUpperInvariant(), key)) || existing.Any(other => other.Improvement?.LossKey == key
                    && TeamMemberItemStates.IsDecidable(other.State) && other.Fingerprint != fingerprint
                    && string.Equals(other.Project, project, StringComparison.OrdinalIgnoreCase)))
                return Refuse(item, AlreadyOpen, $"Another draft for {key} waits for a decision.");
            if (improvement.TargetMinutesPerCard is null)
                return Refuse(item, TargetMissing, "The draft names no target.");
            return targetError(project, improvement) is { } error ? Refuse(item, TargetMissing, error) : null;
        }

        static ImprovementRefusedDraft Refuse(TeamMemberItemDraftV1 item, string reason, string detail)
            => new(Cut(item.DraftTitle ?? item.Title, 120), reason, detail);
    }

    /// <summary>
    /// The first line of the report: the largest loss of the grounds, the checks that closed since the last
    /// report, and the refused drafts. Null when there is none of them.
    /// </summary>
    internal static TeamMemberItemDraftV1? ReportLine(TeamMemberGroundsV1 grounds, IReadOnlySet<string> reportedRefs,
        IReadOnlyList<ImprovementRefusedDraft> refused)
    {
        var loss = grounds.Sources.FirstOrDefault(source => source.Kind == LossSourceKind);
        var closed = grounds.Sources.Where(source => source.Kind == CardSourceKind
            && source.Ref.EndsWith(ClosedSuffix, StringComparison.Ordinal) && !reportedRefs.Contains(source.Ref)).ToArray();
        if (loss is null && closed.Length == 0 && refused.Count == 0) return null;
        var sources = loss is null ? closed : [loss, .. closed];
        var projects = sources.Select(source => source.Project).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string[] lines =
        [
            .. loss is null ? Array.Empty<string>() : ["Largest loss: " + loss.Summary],
            .. closed.Select(source => "Closed since the last report: " + source.Summary),
            .. refused.Select(draft => $"{(draft.Reason is ImprovementScoutLessons.Invalid or ImprovementScoutLessons.NotOpen ? "Lesson" : "Draft card")} not stored ({draft.Reason}): {draft.Title}. {draft.Detail}"),
        ];
        return new(TeamMemberItemKinds.ReportLine, "Where the time goes", string.Join("\n", lines),
            projects.Length == 1 ? projects[0] : null,
            sources.Select(source => new TeamMemberEvidenceV1(source.Ref, source.Measured)).ToArray(), 3, 3, 1, ReportLineKey);
    }

    private static TeamMemberGroundsSourceV1 LossSource(ImprovementScoutProject project, ImprovementLoss loss)
    {
        var change = loss.ChangePercent switch
        {
            null => "no comparison with the week before",
            0 => "unchanged from the week before",
            { } percent => $"{(percent < 0 ? "down" : "up")} {ImprovementEffectCalculator.Number(Math.Abs(percent))}% from the week before",
        };
        var examples = loss.Examples.Count == 0 ? "" : "; cards " + string.Join(", ", loss.Examples);
        return new($"{LossSourceKind}:{project.Id}:{loss.Key}", LossSourceKind, project.Name, TopWeight,
            $"{loss.Label}: {ImprovementEffectCalculator.Number(loss.Hours)} h, {ImprovementEffectCalculator.Number(loss.MinutesPerCard)} min per card, {change}{examples}",
            true, ObservedAtUtc: project.Newest!.Day?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)) { Area = Area(loss.Key) };
    }

    // A closed check has its own reference, so it is new evidence and the reports tell whether one has shown it.
    private static TeamMemberGroundsSourceV1 CardSource(ImprovementScoutProject project, ImprovementCard card,
        IReadOnlyList<TeamMemberItemV1> items)
    {
        var closed = card.State == ImprovementStates.Closed;
        var target = ImprovementEffectCalculator.Number(card.TargetMinutesPerCard);
        var result = closed
            ? $"{card.Outcome}, {ImprovementEffectCalculator.Number(card.AfterMinutesPerCard)} min per card, target {target} "
                + $"{(card.TargetReached == true ? "reached" : "not reached")}. {card.Reason}{ImprovementScoutLessons.State(card, project.Name, items)}"
            : $"{card.State}, target {target}";
        return new(closed ? ClosedRef(card.Key) : $"{CardSourceKind}:{card.Key}", CardSourceKind, project.Name, TopWeight,
            $"{card.Key} {Cut(card.Title, 60)}; {card.LossKey}: {result}", closed && card.Outcome != StudioChangeOutcomes.NotAttributable,
            ObservedAtUtc: closed && card.LiveSince is { } live
                ? ImprovementEffectCalculator.ClosingDay(live).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) : null)
        { Area = Area(card.LossKey) };
    }

    internal static string Cut(string text, int length)
        => text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    private static bool ClosedSince(ImprovementCard card, DateOnly day)
        => card.LiveSince is { } live && ImprovementEffectCalculator.ClosingDay(live) >= day;
}
