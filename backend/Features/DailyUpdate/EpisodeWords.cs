using AgentStudio.Operator;

namespace AgentStudio.DailyUpdate;

/// <summary>
/// The fixed sentences of the episodes in one language. They are short because they are heard, and every number
/// in them is a parameter, so <see cref="EpisodeNumbers"/> can compare it with its source.
/// </summary>
internal abstract class EpisodeWords
{
    /// <summary>The words for the language of the installation's readers. Studio has German and English; every other language gets English.</summary>
    internal static EpisodeWords For(string language) => language.Trim().ToLowerInvariant() switch
    {
        "german" or "deutsch" or "de" or "de-de" => new GermanEpisodeWords(),
        _ => new EnglishEpisodeWords(),
    };

    internal abstract string Language { get; }
    internal abstract string PlainTitle(string chapterKind);
    internal abstract string Opening(DayOfWeek day);
    internal abstract string Health(string? state);
    internal abstract string FinishedYesterday(int? cards);
    internal abstract string OpenDecisions(int count);
    internal abstract string WaitingCards(int cards);
    internal abstract string DecisionsIncomplete { get; }
    internal abstract string NothingNew { get; }
    internal abstract string VersionLive(string name);
    internal abstract string VersionSince(string name, int daysAgo, DayOfWeek day);
    internal abstract string VersionProblem { get; }
    internal abstract string StepFinished(string goal, string step);
    internal abstract string MoreSteps(int count);
    internal abstract string NightDecisions(int count);
    internal abstract string NightApplied(string decision);
    internal abstract string AskFirst(string group, string title);
    internal abstract string AskNext(string group, string title);
    internal abstract string HeldCards(int cards);
    internal abstract string Due(int days, DayOfWeek day);
    internal abstract IReadOnlyList<string> AcceptChoices { get; }
    internal abstract IReadOnlyList<string> ApproveChoices { get; }
    internal abstract string Choices(IReadOnlyList<string> labels);
    internal abstract string Recommended(string label);
    internal abstract string YourChoice { get; }
    internal abstract string RunningCards(int? cards);
    internal abstract string RunningTitles(IReadOnlyList<string> titles);
    internal abstract string GoalsOnTrack(int onTrack, int goals);
    internal abstract string Closing { get; }

    /// <summary>“A”, “B” or “C”: every label in quotes, the last one after the word.</summary>
    protected static string List(IReadOnlyList<string> labels, string open, string close, string last)
    {
        var quoted = labels.Select(label => open + label.TrimEnd('.') + close).ToArray();
        return quoted.Length < 2 ? string.Concat(quoted) : string.Join(", ", quoted[..^1]) + $" {last} " + quoted[^1];
    }
}

internal sealed class EnglishEpisodeWords : EpisodeWords
{
    internal const string Code = "en";
    internal override string Language => Code;
    internal override string PlainTitle(string chapterKind) => chapterKind switch
    {
        ChapterKinds.Situation => "The situation",
        ChapterKinds.News => "What is new",
        ChapterKinds.Question => "A question for you",
        _ => "What runs without you",
    };
    internal override string Opening(DayOfWeek day) => $"Hello. This is your update for {day}.";
    internal override string Health(string? state) => state switch
    {
        NowHealthStates.Good => "Everything runs.",
        NowHealthStates.Slow => "The Studio runs, but something is slow. The page Operations says what it is.",
        NowHealthStates.Broken => "Something in the Studio is broken. The page Operations says what it is.",
        _ => "Some checks did not answer, so I cannot say whether everything runs.",
    };
    internal override string FinishedYesterday(int? cards) => cards switch
    {
        null => "How many cards were finished yesterday was not measured.",
        0 => "Yesterday no card was finished.",
        1 => "Yesterday 1 card was finished.",
        _ => $"Yesterday {cards} cards were finished.",
    };
    internal override string OpenDecisions(int count) => count switch
    {
        0 => "Your projects have no open question for you.",
        1 => "In your projects 1 decision waits for you.",
        _ => $"In your projects {count} decisions wait for you.",
    };
    internal override string WaitingCards(int cards) => cards == 1 ? "1 card cannot go on without your answer." : $"{cards} cards cannot go on without your answers.";
    internal override string DecisionsIncomplete => "Some documents could not be read, so a question may be missing.";
    internal override string NothingNew => "There is no other news since the last update.";
    internal override string VersionLive(string name) => $"Version {name} is live";
    internal override string VersionSince(string name, int daysAgo, DayOfWeek day) => daysAgo switch
    {
        0 => $"Version {name} is live since today.",
        1 => $"Version {name} is live since yesterday.",
        _ => $"Version {name} is live since {day}.",
    };
    internal override string VersionProblem => "It has a problem. The page Operations says more.";
    internal override string StepFinished(string goal, string step) => $"A step of the goal “{goal}” is finished: “{step}”.";
    internal override string MoreSteps(int count) => count == 1 ? "1 more step was finished." : $"{count} more steps were finished.";
    internal override string NightDecisions(int count) => count == 1
        ? "The fleet operator recorded 1 decision in the last night brief." : $"The fleet operator recorded {count} decisions in the last night brief.";
    internal override string NightApplied(string decision) => $"The most important one that is done: “{decision}”.";
    internal override string AskFirst(string group, string title) => group switch
    {
        DecisionBriefGroups.Accept => $"This work is finished and waits for you: “{title}”.",
        DecisionBriefGroups.Stuck => $"This work does not go on without you: “{title}”.",
        _ => $"This is the most important question: “{title}”",
    };
    internal override string AskNext(string group, string title) => group switch
    {
        DecisionBriefGroups.Accept => $"This work is also finished and waits for you: “{title}”.",
        DecisionBriefGroups.Stuck => $"This work also does not go on without you: “{title}”.",
        _ => $"This is the next question: “{title}”",
    };
    internal override string HeldCards(int cards) => cards == 1 ? "1 card waits for your answer." : $"{cards} cards wait for your answer.";
    internal override string Due(int days, DayOfWeek day) => days switch
    {
        < 0 => "The answer is overdue.",
        0 => "The answer is due today.",
        1 => "The answer is due tomorrow.",
        _ => $"The answer is due on {day}.",
    };
    internal override IReadOnlyList<string> AcceptChoices => ["Accept", "Send back"];
    internal override IReadOnlyList<string> ApproveChoices => ["Approve", "Reject"];
    internal override string Choices(IReadOnlyList<string> labels) => $"You can choose {List(labels, "“", "”", "or")}.";
    internal override string Recommended(string label) => $"The recommendation is “{label.TrimEnd('.')}”.";
    internal override string YourChoice => "What do you choose?";
    internal override string RunningCards(int? cards) => cards switch
    {
        null => "How many cards are in work was not measured.",
        0 => "At the time of this update no card is in work.",
        1 => "At the time of this update 1 card is in work.",
        _ => $"At the time of this update {cards} cards are in work.",
    };
    internal override string RunningTitles(IReadOnlyList<string> titles) => titles.Count == 1
        ? $"The newest one is {List(titles, "“", "”", "and")}." : $"The newest ones are {List(titles, "“", "”", "and")}.";
    internal override string GoalsOnTrack(int onTrack, int goals) => (onTrack, goals) switch
    {
        (0, 1) => "Your running goal is not on track.",
        (_, 1) => "Your running goal is on track.",
        (0, _) => $"None of your {goals} running goals is on track.",
        _ => $"Of your {goals} running goals, {onTrack} {(onTrack == 1 ? "is" : "are")} on track.",
    };
    internal override string Closing => "That is all for now. You can leave the rest to us.";
}

/// <summary>German for listeners; the wording follows <see cref="EnglishEpisodeWords"/>.</summary>
internal sealed class GermanEpisodeWords : EpisodeWords
{
    private static readonly string[] Days = ["Sonntag", "Montag", "Dienstag", "Mittwoch", "Donnerstag", "Freitag", "Samstag"];

    internal override string Language => "de";
    internal override string PlainTitle(string chapterKind) => chapterKind switch
    {
        ChapterKinds.Situation => "Die Lage",
        ChapterKinds.News => "Was neu ist",
        ChapterKinds.Question => "Eine Frage an dich",
        _ => "Was ohne dich läuft",
    };
    internal override string Opening(DayOfWeek day) => $"Hallo. Das ist dein Update für {Days[(int)day]}.";
    internal override string Health(string? state) => state switch
    {
        NowHealthStates.Good => "Alles läuft.",
        NowHealthStates.Slow => "Das Studio läuft, aber etwas ist langsam. Die Seite Operations sagt, was es ist.",
        NowHealthStates.Broken => "Etwas im Studio ist kaputt. Die Seite Operations sagt, was es ist.",
        _ => "Einige Prüfungen haben nicht geantwortet. Ob alles läuft, kann ich deshalb nicht sagen.",
    };
    internal override string FinishedYesterday(int? cards) => cards switch
    {
        null => "Wie viele Karten gestern fertig wurden, wurde nicht gemessen.",
        0 => "Gestern wurde keine Karte fertig.",
        1 => "Gestern wurde 1 Karte fertig.",
        _ => $"Gestern wurden {cards} Karten fertig.",
    };
    internal override string OpenDecisions(int count) => count switch
    {
        0 => "In deinen Projekten ist keine Frage an dich offen.",
        1 => "In deinen Projekten wartet 1 Entscheidung auf dich.",
        _ => $"In deinen Projekten warten {count} Entscheidungen auf dich.",
    };
    internal override string WaitingCards(int cards) => cards == 1 ? "1 Karte kommt ohne deine Antwort nicht weiter." : $"{cards} Karten kommen ohne deine Antworten nicht weiter.";
    internal override string DecisionsIncomplete => "Einige Dokumente waren nicht lesbar. Vielleicht fehlt deshalb eine Frage.";
    internal override string NothingNew => "Sonst gibt es seit dem letzten Update nichts Neues.";
    internal override string VersionLive(string name) => $"Version {name} ist live";
    internal override string VersionSince(string name, int daysAgo, DayOfWeek day) => daysAgo switch
    {
        0 => $"Version {name} ist seit heute live.",
        1 => $"Version {name} ist seit gestern live.",
        _ => $"Version {name} ist seit {Days[(int)day]} live.",
    };
    internal override string VersionProblem => "Sie hat ein Problem. Die Seite Operations sagt mehr dazu.";
    internal override string StepFinished(string goal, string step) => $"Ein Schritt des Ziels „{goal}“ ist fertig: „{step}“.";
    internal override string MoreSteps(int count) => count == 1 ? "1 weiterer Schritt wurde fertig." : $"{count} weitere Schritte wurden fertig.";
    internal override string NightDecisions(int count) => count == 1
        ? "Der Fleet Operator hat im letzten Nachtbericht 1 Entscheidung festgehalten." : $"Der Fleet Operator hat im letzten Nachtbericht {count} Entscheidungen festgehalten.";
    internal override string NightApplied(string decision) => $"Die wichtigste, die schon umgesetzt ist: „{decision}“.";
    internal override string AskFirst(string group, string title) => group switch
    {
        DecisionBriefGroups.Accept => $"Diese Arbeit ist fertig und wartet auf dich: „{title}“.",
        DecisionBriefGroups.Stuck => $"Diese Arbeit kommt ohne dich nicht weiter: „{title}“.",
        _ => $"Das ist die wichtigste Frage: „{title}“",
    };
    internal override string AskNext(string group, string title) => group switch
    {
        DecisionBriefGroups.Accept => $"Auch diese Arbeit ist fertig und wartet auf dich: „{title}“.",
        DecisionBriefGroups.Stuck => $"Auch diese Arbeit kommt ohne dich nicht weiter: „{title}“.",
        _ => $"Das ist die nächste Frage: „{title}“",
    };
    internal override string HeldCards(int cards) => cards == 1 ? "1 Karte wartet auf deine Antwort." : $"{cards} Karten warten auf deine Antwort.";
    internal override string Due(int days, DayOfWeek day) => days switch
    {
        < 0 => "Die Antwort ist überfällig.",
        0 => "Die Antwort ist heute fällig.",
        1 => "Die Antwort ist morgen fällig.",
        _ => $"Die Antwort ist am {Days[(int)day]} fällig.",
    };
    internal override IReadOnlyList<string> AcceptChoices => ["Annehmen", "Zurückgeben"];
    internal override IReadOnlyList<string> ApproveChoices => ["Erlauben", "Ablehnen"];
    internal override string Choices(IReadOnlyList<string> labels) => $"Zur Wahl stehen {List(labels, "„", "“", "oder")}.";
    internal override string Recommended(string label) => $"Die Empfehlung ist „{label.TrimEnd('.')}“.";
    internal override string YourChoice => "Was wählst du?";
    internal override string RunningCards(int? cards) => cards switch
    {
        null => "Wie viele Karten in Arbeit sind, wurde nicht gemessen.",
        0 => "Zur Zeit dieses Updates ist keine Karte in Arbeit.",
        1 => "Zur Zeit dieses Updates ist 1 Karte in Arbeit.",
        _ => $"Zur Zeit dieses Updates sind {cards} Karten in Arbeit.",
    };
    internal override string RunningTitles(IReadOnlyList<string> titles) => titles.Count == 1
        ? $"Die neueste ist {List(titles, "„", "“", "und")}." : $"Die neuesten sind {List(titles, "„", "“", "und")}.";
    internal override string GoalsOnTrack(int onTrack, int goals) => (onTrack, goals) switch
    {
        (0, 1) => "Dein laufendes Ziel ist nicht im Plan.",
        (_, 1) => "Dein laufendes Ziel ist im Plan.",
        (0, _) => $"Von deinen {goals} laufenden Zielen ist keines im Plan.",
        _ => $"Von deinen {goals} laufenden Zielen {(onTrack == 1 ? "ist" : "sind")} {onTrack} im Plan.",
    };
    internal override string Closing => "Das war alles für jetzt. Den Rest kannst du uns überlassen.";
}
