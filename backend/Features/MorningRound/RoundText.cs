using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentStudio.MorningRound;

/// <summary>How certain a sentence is. Only <see cref="Unknown"/> needs no source.</summary>
public static class RoundMarks
{
    public const string Proven = "proven";
    public const string Derived = "derived";
    public const string Unknown = "unknown";

    public static bool IsKnown(string? mark) => mark is Proven or Derived or Unknown;
}

public static class RoundSourceKinds
{
    public const string Card = "card";
    public const string Goal = "goal";
    public const string Deploy = "deploy";
    public const string Report = "report";
    public const string Figure = "figure";

    public static bool IsKnown(string? kind) => kind is Card or Goal or Deploy or Report or Figure;
}

/// <summary>What the value of a fact is. A member may write out a date, a time or a version; every other value needs a placeholder.</summary>
public static class RoundFactForms
{
    public const string Text = "text";
    public const string Number = "number";
    /// <summary>A local calendar day, <c>yyyy-MM-dd</c>.</summary>
    public const string Date = "date";
    /// <summary>A local time of day, <c>HH:mm</c>.</summary>
    public const string Time = "time";
    public const string Version = "version";
}

/// <summary>
/// One fact a session was given. <paramref name="Kind"/> and <paramref name="Ref"/> are the source a text may name;
/// a card's reference is its key. A card fact has no value: the page reads title and lane live.
/// </summary>
public sealed record RoundFact(string Id, string Kind, string Ref, string Value = "", string Form = RoundFactForms.Text)
{
    /// <summary>The digest of a session's facts; their order does not matter.</summary>
    internal static string Digest(IReadOnlyList<RoundFact> facts) => "sha256:" + Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(facts.OrderBy(fact => fact.Id, StringComparer.Ordinal))));
}

/// <summary>Where a sentence comes from: a kind of <see cref="RoundSourceKinds"/> and its reference, never a title or a lane.</summary>
public sealed record RoundSource(string Kind, string Ref);

/// <summary>A prepared question with its answer.</summary>
public sealed record RoundQuestion(string Question, string Answer, string Mark)
{
    public IReadOnlyList<RoundSource> Sources { get; init => field = value ?? []; } = [];
}

/// <summary>What an option of an open decision leads to, in the words of the member.</summary>
public sealed record RoundDecisionNote(string SubjectKey, string OptionId, string Consequence);

/// <summary>An objection to the text of a colleague (AGT-5547).</summary>
public sealed record RoundObjection(string ToInstanceId, string Text)
{
    public IReadOnlyList<RoundSource> Sources { get; init => field = value ?? []; } = [];
    /// <summary>
    /// The facts the objection uses, set by Studio. It is written after the text, so a figure can have another value here.
    /// </summary>
    public IReadOnlyList<RoundFact> Facts { get; init => field = value ?? []; } = [];
}

/// <summary>The written report behind the main sentence (AGT-5544).</summary>
public sealed record RoundReport(string Title, RoundReportParts Parts);

/// <summary>What happened, why, what the member does next, and what it does not know.</summary>
public sealed record RoundReportParts(string Happened, string Reason, string Next, string Unknown);

/// <summary>
/// What one team member writes for one morning round (AGT-5543). Numbers in the texts are placeholders
/// <c>{f:&lt;fact id&gt;}</c>. A missing field reads as empty, so that <see cref="RoundTextValidator"/> names it.
/// <see cref="MorningRoundStore"/> sets <see cref="WrittenAtUtc"/>, <see cref="FactsDigest"/> and <see cref="Facts"/>.
/// </summary>
public sealed record RoundTextV1
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string InstanceId { get; init; } = "";
    public string RoleId { get; init; } = "";
    /// <summary>The day of the round in the time zone of the workspace.</summary>
    public DateOnly Date { get; init; }
    public DateTime WrittenAtUtc { get; init; }
    public string FactsDigest { get; init; } = "";
    /// <summary>The session that wrote the text.</summary>
    public string OccurrenceKey { get; init; } = "";
    public string Greeting { get; init; } = "";
    public string Bubble { get; init; } = "";
    /// <summary>The main sentence.</summary>
    public string Say { get; init; } = "";
    /// <summary>The mark of the main sentence and its details, backed by <see cref="Sources"/>.</summary>
    public string Mark { get; init; } = "";
    public IReadOnlyList<string> Details { get; init => field = value ?? []; } = [];
    public IReadOnlyList<RoundSource> Sources { get; init => field = value ?? []; } = [];
    public IReadOnlyList<RoundQuestion> Questions { get; init => field = value ?? []; } = [];
    public IReadOnlyList<RoundDecisionNote> DecisionNotes { get; init => field = value ?? []; } = [];
    public RoundObjection? Objection { get; init; }
    /// <summary>Null in a text from before AGT-5544.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoundReport? Report { get; init; }
    /// <summary>One to four texts for the voice, the main one first; null in a text from before AGT-5544.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Spoken { get; init; }
    /// <summary>The facts the texts use, with their values at the time of writing.</summary>
    public IReadOnlyList<RoundFact> Facts { get; init => field = value ?? []; } = [];
}
