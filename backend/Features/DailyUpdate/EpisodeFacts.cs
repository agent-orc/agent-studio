using System.Globalization;
using AgentStudio.Operator;

namespace AgentStudio.DailyUpdate;

/// <summary>A count with the place it was read from.</summary>
internal sealed record EpisodeFigure(string Ref, int Value)
{
    internal EpisodeSource Source => new(EpisodeSource.Figure, Ref, Value.ToString(CultureInfo.InvariantCulture));
}

/// <summary>A title or name in plain words with its source.</summary>
internal sealed record EpisodeText(string Text, EpisodeSource Source);

/// <summary>A new version since the last update.</summary>
internal sealed record EpisodeVersion(EpisodeText Name, DateTime Since, bool? Healthy);

/// <summary>A finished step of a goal, by their titles.</summary>
internal sealed record EpisodeStep(EpisodeText Step, EpisodeText Goal);

/// <summary>
/// The last brief of the fleet operator. The source of <paramref name="Applied"/> is what was recorded before and
/// after that decision, not its title: the title is written by an agent.
/// </summary>
internal sealed record EpisodeNight(EpisodeFigure Decisions, EpisodeText? Applied);

/// <summary>Everything a script may say. A value that could not be read is null, never zero.</summary>
internal sealed record EpisodeFacts(DateTime NowUtc, TimeZoneInfo Zone)
{
    /// <summary>A state of <see cref="NowHealthStates"/>.</summary>
    internal string? Health { get; init; }
    internal EpisodeFigure? FinishedYesterday { get; init; }
    internal EpisodeFigure? Running { get; init; }
    internal IReadOnlyList<EpisodeText> RunningCards { get; init; } = [];
    internal EpisodeVersion? Version { get; init; }
    internal IReadOnlyList<EpisodeStep> Steps { get; init; } = [];
    internal EpisodeFigure? GoalsOnTrack { get; init; }
    internal EpisodeFigure? Goals { get; init; }
    internal EpisodeNight? Night { get; init; }
    /// <summary>The open decisions, the most important first.</summary>
    internal IReadOnlyList<DecisionBriefItem> Decisions { get; init; } = [];
    /// <summary>Some documents could not be read, so a question may be missing.</summary>
    internal bool DecisionsIncomplete { get; init; }
    /// <summary>The name of the member that holds a role.</summary>
    internal IReadOnlyDictionary<string, string> Names { get; init; } = new Dictionary<string, string>();

    internal DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);
}
