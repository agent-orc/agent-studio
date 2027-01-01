using System.Text.RegularExpressions;

namespace AgentStudio.Operator;

internal static class BriefStages
{
    internal const string Build = "build";
    internal const string Release = "release";
    internal const string Run = "run";
    internal const string Use = "use";
    internal const string Learn = "learn";
    internal static readonly IReadOnlyList<string> All = [Build, Release, Run, Use, Learn];
    /// <summary>The stages that have a source. AGT-5596 plans one for Use and Learn.</summary>
    internal static readonly IReadOnlyList<string> Measured = [Build, Release, Run];
}

internal static class BriefStates
{
    internal const string Ok = "ok";
    internal const string Warning = "warning";
    /// <summary>Nobody measures it. Never a warning.</summary>
    internal const string None = "none";
}

/// <summary>What a number is called and how it reads. The texts are short because every project repeats them.</summary>
internal sealed record BriefNumberDefinition(string Id, string Stage, string Name, string Unit, bool HigherIsBetter,
    string Means, string How)
{
    internal string Better => HigherIsBetter ? "higher" : "lower";
}

/// <summary>The numbers a project can have. The ids are stable: a project stores one as its measure of success.</summary>
internal static partial class BriefNumbers
{
    internal const string FinishedCards = "finished-cards";
    internal const string StartToFinish = "start-to-finish";
    internal const string FirstRound = "first-round";
    internal const string WaitingCards = "waiting-cards";
    internal const string Versions = "versions";
    internal const string TakenBack = "versions-taken-back";
    internal const string VersionCheck = "version-check";
    internal const string Answers = "answers";
    internal const string AnswerTime = "answer-time";
    /// <summary>Followed by the id of the production environment.</summary>
    internal const string LastIncidentPrefix = "last-incident.";
    internal const string Percent = "percent";

    private static readonly BriefNumberDefinition[] Fixed =
    [
        new(FinishedCards, BriefStages.Build, "Finished cards", "cards", true,
            "Cards finished in seven days.", "Counts completed cards."),
        new(StartToFinish, BriefStages.Build, "Start to finish", "hours", false,
            "Half of the cards were faster.", "Median of the cards finished in seven days."),
        new(FirstRound, BriefStages.Build, "Done in one round", Percent, true,
            "Finished cards that no review sent back.", "Share of the cards finished in seven days."),
        new(WaitingCards, BriefStages.Build, "Waiting cards", "cards", false,
            "Cards that wait for a decision.", "Counts the attention list."),
        new(Versions, BriefStages.Release, "Versions", "versions", true,
            "Versions that went live in seven days.", "Counts successful deployments."),
        new(TakenBack, BriefStages.Release, "Taken back", "versions", false,
            "Versions taken back in seven days.", "Counts rollbacks."),
        new(VersionCheck, BriefStages.Release, "Check time", "minutes", false,
            "How long the check of a version takes.", "Median of the checks in seven days."),
        new(Answers, BriefStages.Run, "Answers", Percent, true,
            "Share of requests answered in seven days.", "Health checks, weakest environment."),
        new(AnswerTime, BriefStages.Run, "Time to answer", "ms", false,
            "Half of the answers were faster.", "Health checks of 24 hours, slowest environment."),
    ];

    /// <summary>The definition of an id, or null for an id no project can have.</summary>
    internal static BriefNumberDefinition? Find(string? id, string? environment = null)
        => id is null ? null
            : Fixed.FirstOrDefault(item => item.Id == id)
                ?? (EnvironmentId().Match(id) is { Success: true } match
                    ? new(id, BriefStages.Run, $"Last incident: {environment ?? match.Groups[1].Value}", "days", true,
                        "Days without an incident.", "Since the last incident or the first check.")
                    : null);

    [GeneratedRegex(@"\Alast-incident\.([A-Za-z0-9][A-Za-z0-9._-]{0,63})\z")]
    private static partial Regex EnvironmentId();
}
