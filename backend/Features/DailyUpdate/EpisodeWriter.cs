using AgentStudio.MorningRound;
using AgentStudio.Operator;

namespace AgentStudio.DailyUpdate;

/// <summary>Writes the scripts of a day from facts, without a model, so the same facts give the same words. Pure.</summary>
internal sealed class EpisodeWriter(EpisodeFacts facts, EpisodeWords words)
{
    internal const int MostChapters = 4;
    internal const int MostWords = 400;
    internal const int MostQuestions = 5;
    private const int MostSteps = 3;
    private const int MostChoices = 6;
    private const int LabelLimit = 80;
    /// <summary>A date further away than this is not urgent enough to be said.</summary>
    private const int DueDays = 6;

    /// <summary>Who asks the questions of the second episode, in turns.</summary>
    private static readonly string[] Askers = [RoundTeam.ReviewLead, RoundTeam.QualityLead, RoundTeam.ChiefOfStaff];

    /// <summary>The checked episodes of the day. Without an open question there is only the update.</summary>
    internal static IReadOnlyList<Episode> Write(EpisodeFacts facts, EpisodeWords words)
    {
        var writer = new EpisodeWriter(facts, words);
        return new[] { writer.Update(), writer.Decisions() }
            .Select(episode => Shortened(EpisodeNumbers.Checked(episode, chapter => words.PlainTitle(chapter.Kind))))
            .Where(episode => episode.Chapters.Count > 0).ToArray();
    }

    /// <summary>
    /// The episode with at most <see cref="MostWords"/> words: the longest sentence it can do without goes first,
    /// then the last question.
    /// </summary>
    internal static Episode Shortened(Episode episode)
    {
        while (episode.Chapters.Sum(chapter => Words(chapter.Text)) > MostWords)
        {
            var spare = episode.Chapters.SelectMany(chapter => chapter.Sentences).Where(sentence => sentence.Optional)
                .MaxBy(sentence => Words(sentence.Text));
            var question = episode.Chapters.LastOrDefault(chapter => chapter.Kind == ChapterKinds.Question);
            if (spare is null && question is null) break;
            episode = episode with
            {
                Chapters = spare is null ? episode.Chapters.Where(chapter => chapter != question).ToArray()
                    : episode.Chapters.Select(chapter => chapter with { Sentences = chapter.Sentences.Where(sentence => !ReferenceEquals(sentence, spare)).ToArray() }).ToArray(),
            };
        }
        return episode;
    }

    internal static int Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    private Episode Update()
    {
        var news = News();
        var fixedChapters = news is null ? 2 : 3;
        var questions = facts.Decisions.Take(MostChapters - fixedChapters)
            .Select((item, index) => Question(item, index == 0, RoundTeam.ReviewLead));
        return new(EpisodeKinds.Update, [Situation(news is null), .. news is null ? [] : new[] { news }, .. questions, Running()]);
    }

    private Episode Decisions() => new(EpisodeKinds.Decisions, facts.Decisions.Take(MostQuestions)
        .Select((item, index) => Question(item, index == 0, Askers[index % Askers.Length])).ToArray());

    private EpisodeChapter Situation(bool quiet)
    {
        var held = new EpisodeFigure("decisions.held-cards", facts.Decisions.Sum(item => item.HeldCards));
        var open = new EpisodeFigure("decisions.open", facts.Decisions.Count);
        var sentences = new List<EpisodeSentence>
        {
            Say(words.Opening(facts.Local(facts.NowUtc).DayOfWeek)),
            Say(words.Health(facts.Health)),
            Say(words.FinishedYesterday(facts.FinishedYesterday?.Value), facts.FinishedYesterday?.Source),
            Say(words.OpenDecisions(open.Value), open.Source),
        };
        if (held.Value > 0) sentences.Add(Say(words.WaitingCards(held.Value), held.Source));
        if (facts.DecisionsIncomplete) sentences.Add(Say(words.DecisionsIncomplete));
        if (quiet) sentences.Add(Say(words.NothingNew));
        return Chapter(ChapterKinds.Situation, words.PlainTitle(ChapterKinds.Situation), RoundTeam.ChiefOfStaff, sentences);
    }

    private EpisodeChapter? News()
    {
        var sentences = new List<EpisodeSentence>();
        if (facts.Version is { } version)
        {
            var since = facts.Local(version.Since);
            sentences.Add(Say(words.VersionSince(version.Name.Text, DaysUntil(since) * -1, since.DayOfWeek), version.Name.Source));
            if (version.Healthy == false) sentences.Add(Say(words.VersionProblem));
        }
        foreach (var (step, goal) in facts.Steps.Take(MostSteps))
            sentences.Add(Say(words.StepFinished(goal.Text, step.Text), step.Source, goal.Source) with { Optional = true });
        if (facts.Steps.Count > MostSteps)
        {
            var more = new EpisodeFigure("goals.more-steps", facts.Steps.Count - MostSteps);
            sentences.Add(Say(words.MoreSteps(more.Value), more.Source));
        }
        if (facts.Night is { Decisions.Value: > 0 } night)
        {
            sentences.Add(Say(words.NightDecisions(night.Decisions.Value), night.Decisions.Source));
            if (night.Applied is { } applied) sentences.Add(Say(words.NightApplied(applied.Text), applied.Source) with { Optional = true });
        }
        return sentences.Count == 0 ? null : Chapter(ChapterKinds.News,
            facts.Version is { } live ? words.VersionLive(live.Name.Text) : words.PlainTitle(ChapterKinds.News), RoundTeam.ReleaseManager, sentences);
    }

    private EpisodeChapter Question(DecisionBriefItem item, bool first, string role)
    {
        var labels = (item.ChoiceLabels.Count > 0 ? item.ChoiceLabels
                : item.Group == DecisionBriefGroups.Accept ? words.AcceptChoices
                : item.Choices == words.ApproveChoices.Count ? words.ApproveChoices : [])
            .Select(label => DecisionShortText.Cut(DecisionShortText.Plain(label), LabelLimit)).Where(label => label.Length > 0).ToArray();
        // The words of a question are their own source: Studio reads them out and adds nothing.
        var source = new EpisodeSource(EpisodeSource.Question, item.OccurrenceId, string.Join('\n', [item.Title, item.ShortText, item.Recommended ?? "", .. labels]));
        var sentences = new List<EpisodeSentence> { Say(first ? words.AskFirst(item.Group, item.Title) : words.AskNext(item.Group, item.Title), source) };
        if (item.ShortText.Length > 0 && item.ShortText != item.Title) sentences.Add(Say(item.ShortText, source) with { Optional = true });
        if (item.HeldCards > 0)
        {
            var held = new EpisodeFigure("decisions.held-cards." + item.OccurrenceId, item.HeldCards);
            sentences.Add(Say(words.HeldCards(held.Value), held.Source));
        }
        if (EpisodeOrder.Deadline(item, facts.Zone) is { } due && DaysUntil(facts.Local(due)) is <= DueDays and var days)
            sentences.Add(Say(words.Due(days, facts.Local(due).DayOfWeek)));
        if (labels.Length is > 1 and <= MostChoices) sentences.Add(Say(words.Choices(labels), source));
        if (item.Recommended is { Length: > 0 } advised) sentences.Add(Say(words.Recommended(advised), source) with { Optional = true });
        sentences.Add(Say(words.YourChoice));
        return Chapter(ChapterKinds.Question, item.Title, role, sentences) with { Question = new(item.OccurrenceId) };
    }

    private EpisodeChapter Running()
    {
        var sentences = new List<EpisodeSentence> { Say(words.RunningCards(facts.Running?.Value), facts.Running?.Source) };
        if (facts.RunningCards.Count > 0)
            sentences.Add(Say(words.RunningTitles(facts.RunningCards.Select(card => card.Text).ToArray()),
                facts.RunningCards.Select(card => card.Source).ToArray()) with { Optional = true });
        if (facts is { Goals: { Value: > 0 } goals, GoalsOnTrack: { } onTrack })
            sentences.Add(Say(words.GoalsOnTrack(onTrack.Value, goals.Value), onTrack.Source, goals.Source));
        sentences.Add(Say(words.Closing));
        return Chapter(ChapterKinds.Running, words.PlainTitle(ChapterKinds.Running), RoundTeam.DeploymentHosting, sentences);
    }

    private EpisodeChapter Chapter(string kind, string title, string role, IReadOnlyList<EpisodeSentence> sentences)
        => new(kind, title, role, facts.Names.GetValueOrDefault(role), sentences);

    /// <summary>Whole local days from the day of the update; negative for an earlier day.</summary>
    private int DaysUntil(DateTime local) => (local.Date - facts.Local(facts.NowUtc).Date).Days;

    private static EpisodeSentence Say(string text, params EpisodeSource?[] sources) => new(text, sources.OfType<EpisodeSource>().ToArray());
}
