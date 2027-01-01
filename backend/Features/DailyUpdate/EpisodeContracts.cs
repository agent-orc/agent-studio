using System.Text.Json.Serialization;

namespace AgentStudio.DailyUpdate;

internal static class EpisodeKinds
{
    /// <summary>What happened, the most important question and what runs without the person.</summary>
    internal const string Update = "update";
    /// <summary>The five most important questions with their choices.</summary>
    internal const string Decisions = "decisions";
}

internal static class ChapterKinds
{
    internal const string Situation = "situation";
    internal const string News = "news";
    internal const string Question = "question";
    internal const string Running = "running";
}

/// <summary>Where a number of a sentence comes from, with the value as Studio read it.</summary>
internal sealed record EpisodeSource(string Kind, string Ref, string Value)
{
    internal const string Figure = "figure";
    internal const string Question = "question";
    internal const string Version = "version";
    internal const string Goal = "goal";
    internal const string OperatorBrief = "operator-brief";
    internal const string Card = "card";
}

internal sealed record EpisodeSentence(string Text, IReadOnlyList<EpisodeSource> Sources)
{
    /// <summary>The sentence goes first when an episode is too long. Only the writer needs it.</summary>
    [JsonIgnore] internal bool Optional { get; init; }
}

/// <summary>The question a chapter ends with; its occurrence opens it on Decide.</summary>
internal sealed record EpisodeQuestion(string OccurrenceId);

/// <param name="Name">The member that speaks; null while nobody holds the role.</param>
internal sealed record EpisodeChapter(string Kind, string Title, string RoleId, string? Name,
    IReadOnlyList<EpisodeSentence> Sentences, EpisodeQuestion? Question = null)
{
    [JsonIgnore] internal string Text => string.Join(' ', Sentences.Select(sentence => sentence.Text));
}

internal sealed record Episode(string Kind, IReadOnlyList<EpisodeChapter> Chapters);

/// <summary>
/// The episodes of one local day, written once. <paramref name="Projects"/> are the ids of every project the
/// texts draw from: only a person who may read all of them gets the episodes.
/// </summary>
internal sealed record EpisodeDay(int SchemaVersion, DateOnly Date, DateTime WrittenAtUtc, string Language,
    IReadOnlyList<string> Projects, IReadOnlyList<Episode> Episodes)
{
    internal const int CurrentSchemaVersion = 1;
}

// ---- Answers of the routes --------------------------------------------------

internal sealed record EpisodeSpeaker(string Role, string? Name);

/// <param name="Seconds">The measured length; null while a chapter has no sound.</param>
/// <param name="Sound">A state of <see cref="AgentStudio.MorningRound.RoundSpeechState"/>: whether there is sound, or why there is none.</param>
internal sealed record EpisodeSummary(string Id, string Kind, DateOnly Date, DateTime WrittenAt, double? Seconds, int Questions,
    IReadOnlyList<string> Chapters, IReadOnlyList<EpisodeSpeaker> Speakers, string Sound);

internal sealed record EpisodeListResponse(IReadOnlyList<EpisodeSummary> Episodes, DateTime Next);

/// <param name="SoundUrl">Null for a chapter without sound; its text is still there.</param>
internal sealed record EpisodeChapterResponse(string Kind, string Title, EpisodeSpeaker Speaker, string Text, double? Seconds,
    string? SoundUrl, string? OccurrenceId);

internal sealed record EpisodeResponse(EpisodeSummary Episode, IReadOnlyList<EpisodeChapterResponse> Chapters);
