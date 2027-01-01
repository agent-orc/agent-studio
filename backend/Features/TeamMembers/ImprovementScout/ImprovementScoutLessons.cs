using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Improvements;

namespace AgentStudio.TeamMembers;

/// <summary>The lesson a proposal of the scout writes to <see cref="Card"/> once the team accepts it (AGT-5598).</summary>
public sealed record ImprovementLessonProposal(string? Card = null, string? Decision = null, string? Reason = null,
    string? StandardText = null, string? DocumentPath = null, string? FollowUpCard = null)
{
    internal SetImprovementLessonRequest Request(string? promotedCard = null)
        => new(Decision, Reason, StandardText, DocumentPath, promotedCard ?? FollowUpCard);
}

/// <summary>
/// The scout's side of the lessons (AGT-5598): the lessons it reads, the rules of the lessons it proposes, and
/// when a draft repeats an improvement that was taken back. Every rule takes plain facts and reads nothing itself.
/// </summary>
internal static class ImprovementScoutLessons
{
    internal const string SourceKind = "improvement-lesson";
    internal const string Invalid = "improvement-lesson-invalid";
    internal const string NotOpen = "improvement-lesson-not-open";
    internal const string AlreadyRejected = "improvement-already-rejected";
    internal const int MaxSourceBytes = 1_500;
    private const int Days = 90;
    private const int MaxEvidence = 10;
    private const int MaxBody = 1_200;

    internal const string Prompt = "Propose one lesson for each improvement-card source that says No lesson yet. Use a proposal with " +
        "lesson: {\"card\":\"AGT-1\",\"decision\":\"standard|taken-back|try-other\",\"reason\":\"at most 200 characters\"," +
        "\"standardText\":\"at most 120 characters, for standard only\",\"documentPath\":null,\"followUpCard\":null}, and cite that source. " +
        "standard keeps the change, taken-back removes it, try-other means that another change is needed. " +
        "Only a taken-back lesson has draftCard true: its draft card removes the change and follows all rules of draft cards. " +
        "Leave dossierKey and dossierSection out of the other lessons, and lesson out of every other item. " +
        "The improvement-lesson sources are earlier decisions, newest first. Read them before you propose a change. " +
        "When a draft card repeats or adapts the change of an earlier improvement card, set modelCard to the key of that card. " +
        "A draft with a model that was taken back needs new evidence: a watcher-case or another closed check, observed after that decision.\n";

    /// <summary>The lessons of the last 90 days, newest first, together at most <see cref="MaxSourceBytes"/> as a JSON array.</summary>
    internal static IReadOnlyList<TeamMemberGroundsSourceV1> Sources(TeamMemberActivationV1 activation,
        IReadOnlyList<ImprovementScoutProject> projects, DateTime now, JsonSerializerOptions json, List<string> omitted)
    {
        var lessons = TeamMemberGroundsPolicy.Filter(activation, projects
            .SelectMany(project => project.Cards.Where(card => card.Lesson is { } lesson && lesson.AtUtc >= now.AddDays(-Days))
                .Select(card => (project, card)))
            .OrderByDescending(row => row.card.Lesson!.AtUtc)
            .Select(row => Source(row.project, row.card)));
        var selected = new List<TeamMemberGroundsSourceV1>();
        var bytes = 1; // The brackets, without the comma the first source does not have.
        foreach (var source in lessons)
        {
            var cost = JsonSerializer.SerializeToUtf8Bytes(source, json).Length + 1;
            if (bytes + cost > MaxSourceBytes)
            {
                omitted.Add(source.Ref);
                continue;
            }
            selected.Add(source);
            bytes += cost;
        }
        return selected;
    }

    /// <summary>
    /// Checks a proposed lesson and gives it one identity per card. A card has at most one waiting lesson.
    /// Title and body name what an acceptance stores. Exactly one side is set.
    /// </summary>
    internal static (TeamMemberItemDraftV1? Item, string? Reason, string? Detail) Prepare(TeamMemberItemDraftV1 item,
        TeamMemberGroundsV1 grounds, IReadOnlyList<TeamMemberItemV1> existing, IReadOnlyList<ImprovementCard> cards)
    {
        var key = item.Lesson!.Card?.Trim() ?? "";
        var reference = ImprovementScoutRole.ClosedRef(key);
        var source = grounds.Sources.FirstOrDefault(source => source.Ref == reference
            && string.Equals(source.Project, item.Project, StringComparison.OrdinalIgnoreCase));
        if (source is null || !cards.Any(card => card.Key == key && card is { State: ImprovementStates.Closed, Lesson: null }))
            return (null, NotOpen, $"'{ImprovementScoutRole.Cut(key, 60)}' has no closed check without a lesson in this session.");
        if (Waits(existing, item.Project, key)) return (null, NotOpen, $"A lesson for {key} already waits for a decision.");
        var decided = ImprovementLessonPolicy.Decide(item.Lesson.Request());
        if (decided.Lesson is not { } lesson) return (null, Invalid, decided.Error);
        if (item.DraftCard != (lesson.Decision == ImprovementLessonDecisions.TakenBack))
            return (null, Invalid, "A lesson has a draft card when it takes the change back, and only then.");

        var evidence = item.Evidence.Where(entry => entry.Ref != reference).Take(MaxEvidence - 1).ToList();
        if (Rejected(existing, item.Project, key)
            .Any(rejected => evidence.All(entry => rejected.Evidence.Any(known => known.Ref == entry.Ref))))
            return (null, NotOpen, $"A lesson for {key} was rejected, and this one has no new evidence.");
        string[] facts =
        [
            $"{Label(lesson.Decision)}: {lesson.Reason}",
            .. lesson.StandardText is { } text ? [$"Standard: {text}"] : Array.Empty<string>(),
            .. lesson.DocumentPath is { } path ? [$"Document: {path}"] : Array.Empty<string>(),
            .. lesson.FollowUpCard is { } card ? [$"Follow-up card: {card}"] : Array.Empty<string>(),
        ];
        return (item with
        {
            Title = $"Lesson for {key}: {Label(lesson.Decision).ToLowerInvariant()}",
            Body = ImprovementScoutRole.Cut(string.Join("\n", facts) + "\n\n" + item.Body, MaxBody),
            FingerprintKey = $"{SourceKind}:{key}",
            Evidence = [new(reference, source.Measured), .. evidence],
            Lesson = new(key, lesson.Decision, lesson.Reason, lesson.StandardText, lesson.DocumentPath, lesson.FollowUpCard),
        }, null, null);
    }

    /// <summary>Why a draft with this model repeats an improvement that was taken back, or null.</summary>
    /// <param name="model">The card the draft names as its model, or null when the scout's projects have none with this key.</param>
    internal static string? RepeatsTakenBack(TeamMemberItemDraftV1 item, TeamMemberGroundsV1 grounds, ImprovementCard? model)
    {
        if (model?.Lesson is not { Decision: ImprovementLessonDecisions.TakenBack } lesson) return null;
        var fresh = grounds.Sources.Any(source => source.ObservedAtUtc > lesson.AtUtc
            && source.Kind is "watcher-case" or ImprovementScoutRole.CardSourceKind
            && source.Ref != ImprovementScoutRole.ClosedRef(model.Key) && item.Evidence.Any(entry => entry.Ref == source.Ref));
        return fresh ? null : $"{model.Key} was taken back: {lesson.Reason} The draft cites no evidence observed since then.";
    }

    /// <summary>What the grounds say about the lesson of a closed check, so that the scout proposes each one once.</summary>
    internal static string State(ImprovementCard card, string project, IReadOnlyList<TeamMemberItemV1> items)
        => card.Lesson is { } lesson ? $" {Label(lesson.Decision)}."
            : Waits(items, project, card.Key) ? " Lesson waits for a decision."
            : Rejected(items, project, card.Key).Any() ? " Proposed lesson was rejected."
            : " No lesson yet.";

    private static bool Waits(IReadOnlyList<TeamMemberItemV1> items, string? project, string card)
        => items.Any(item => IsFor(item, project, card) && TeamMemberItemStates.IsDecidable(item.State));

    private static IEnumerable<TeamMemberItemV1> Rejected(IReadOnlyList<TeamMemberItemV1> items, string? project, string card)
        => items.Where(item => IsFor(item, project, card) && item.State == TeamMemberProposalLifecycle.Rejected);

    private static bool IsFor(TeamMemberItemV1 item, string? project, string card)
        => item.Lesson?.Card == card && string.Equals(item.Project, project, StringComparison.OrdinalIgnoreCase);

    private static string Label(string decision) => decision switch
    {
        ImprovementLessonDecisions.Standard => "Keep as the standard",
        ImprovementLessonDecisions.TakenBack => "Take back",
        _ => "Try something else",
    };

    private static TeamMemberGroundsSourceV1 Source(ImprovementScoutProject project, ImprovementCard card)
    {
        var lesson = card.Lesson!;
        var standard = lesson.StandardText is { } text ? $" Standard: {text}" : "";
        return new($"{SourceKind}:{card.Key}", SourceKind, project.Name, ImprovementScoutRole.TopWeight,
            $"{card.Key} {ImprovementScoutRole.Cut(card.Title, 60)}; {card.LossKey}: {lesson.Decision}. {lesson.Reason}{standard}",
            false, ObservedAtUtc: lesson.AtUtc) { Area = ImprovementScoutRole.Area(card.LossKey) };
    }
}
