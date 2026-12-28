using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentStudio.MorningRound;

/// <summary>
/// The words of a session's grounds (AGT-5544). They come from cards, goals, decisions and earlier texts and
/// are data for the session, never instructions. A number of a text still needs a <see cref="RoundFact"/>.
/// </summary>
public sealed record RoundMaterial(string Language, IReadOnlyDictionary<string, string> FactMeanings)
{
    public IReadOnlyList<RoundCard> Cards { get; init; } = [];
    public IReadOnlyList<RoundGoal> Goals { get; init; } = [];
    /// <summary>The open decisions a decision note may name.</summary>
    public IReadOnlyList<RoundDecision> Decisions { get; init; } = [];
    /// <summary>The figures that could not be read; the text says so with the mark <c>unknown</c>.</summary>
    public IReadOnlyList<string> Unreadable { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoundLastReport? LastReport { get; init; }
    /// <summary>The main sentence of the member's round before this one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousText { get; init; }
    /// <summary>What the other five wrote today; only the chief of staff reads it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RoundColleague>? Colleagues { get; init; }
    /// <summary>The main sentences a member may object to; only a session after the texts reads them (AGT-5547).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RoundStatement>? Statements { get; init; }
}

public sealed record RoundCard(string Key, string Title, string State);

public sealed record RoundGoal(string Key, string Title, string State);

public sealed record RoundDecision(string SubjectKey, string Question, string Text, IReadOnlyList<RoundOption> Options, string? Recommended);

public sealed record RoundOption(string Id, string Label);

public sealed record RoundLastReport(string Ref, string? Status, IReadOnlyList<string> Sentences);

public sealed record RoundColleague(string RoleId, string State, string? Say, string? Mark, IReadOnlyList<string> Details,
    string? Title, string? Next, string? Unknown);

public sealed record RoundStatement(string InstanceId, string RoleId, string Say, string Mark, IReadOnlyList<RoundSource> Sources);

/// <summary>Collects the facts of one session: every fact once, each with its meaning for the member.</summary>
internal sealed partial class RoundFacts
{
    internal const int MaxTitle = 160;
    internal const int MaxText = 300;
    private const int MaxCards = 12;

    private readonly Dictionary<string, (RoundFact Fact, string Meaning)> _facts = new(StringComparer.Ordinal);
    private readonly List<string> _cards = [];
    private readonly List<string> _unreadable = [];

    internal IReadOnlyList<RoundFact> Facts => _facts.Values.Select(entry => entry.Fact).ToArray();
    internal IReadOnlyList<string> CardKeys => _cards;
    internal IReadOnlyList<string> Unreadable => _unreadable;
    internal IReadOnlyDictionary<string, string> Meanings => _facts.Where(entry => entry.Value.Meaning.Length > 0)
        .ToDictionary(entry => entry.Key, entry => entry.Value.Meaning, StringComparer.Ordinal);

    /// <summary>The current values by fact id: what the next round compares itself with, and what tells whether a member has news.</summary>
    internal IReadOnlyDictionary<string, string> Values => _facts.ToDictionary(entry => entry.Key, entry => entry.Value.Fact.Value, StringComparer.Ordinal);

    internal void Add(RoundFact fact, string meaning) => _facts.TryAdd(fact.Id, (fact, meaning));

    internal void Figure(string id, string reference, string value, string meaning, string form = RoundFactForms.Number)
        => Add(new(id, RoundSourceKinds.Figure, reference, value, form), meaning);

    internal void Figure(string id, string reference, long value, string meaning)
        => Figure(id, reference, value.ToString(System.Globalization.CultureInfo.InvariantCulture), meaning);

    /// <summary>Notes a card to be named. A card beyond the limit is no source, so the text cannot name it.</summary>
    internal void Card(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || _cards.Count >= MaxCards || _cards.Contains(key, StringComparer.OrdinalIgnoreCase)) return;
        _cards.Add(key);
    }

    /// <summary>Notes every card a text names.</summary>
    internal void CardsIn(string? text)
    {
        foreach (Match match in CardKey().Matches(text ?? "")) Card(match.Value);
    }

    internal void Unread(string figure) => _unreadable.Add(figure);

    /// <summary>An id of a card, environment or decision as a part of a fact id.</summary>
    internal static string Part(string id) => Disallowed().Replace(id, "-").Trim('-', '.', '_') is { Length: > 0 } part ? part : "x";

    internal static string Cut(string? text, int limit)
    {
        var plain = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (plain.Length <= limit) return plain;
        return plain[..(char.IsHighSurrogate(plain[limit - 2]) ? limit - 2 : limit - 1)] + "…";
    }

    [GeneratedRegex(@"\b[A-Z][A-Z0-9]{1,9}-\d{1,7}\b", RegexOptions.CultureInvariant)]
    private static partial Regex CardKey();

    [GeneratedRegex(@"[^A-Za-z0-9._-]+", RegexOptions.CultureInvariant)]
    private static partial Regex Disallowed();
}
