using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentStudio.Docs;

/// <summary>
/// One card an option starts. The descriptor stores only the key; the document
/// detail adds title and lane, which stay null for a key without a card.
/// </summary>
public sealed record DocumentOptionCard(
    string Key,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Lane = null);

/// <summary>
/// The optional <c>optionCards</c> map of a decision entry (AGT-5556): an
/// option id of the entry to the keys of the cards that option starts.
/// </summary>
internal static partial class DocumentOptionCards
{
    internal const string Property = "optionCards";
    internal const int MaxCardsPerOption = 20;

    /// <summary>The map with upper-case keys and no repeats; null without a map. A malformed map throws.</summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<DocumentOptionCard>>? Read(
        JsonObject entry, string entryId, IReadOnlyDictionary<string, string> options)
    {
        if (entry[Property] is not { } node) return null;
        if (node is not JsonObject map) throw Malformed(entryId, "must map option ids to card keys");
        var result = new Dictionary<string, IReadOnlyList<DocumentOptionCard>>(StringComparer.Ordinal);
        foreach (var (option, value) in map)
        {
            if (!options.ContainsKey(option)) throw Malformed(entryId, $"names the unknown option '{option}'");
            if (value is not JsonArray list) throw Malformed(entryId, $"needs a list of card keys for option '{option}'");
            if (list.Count > MaxCardsPerOption)
                throw Malformed(entryId, $"names more than {MaxCardsPerOption} cards for option '{option}'");
            result[option] = list.Select(item => Key(item)
                    ?? throw Malformed(entryId, $"has a malformed card key for option '{option}'"))
                .Distinct(StringComparer.Ordinal).Select(key => new DocumentOptionCard(key)).ToArray();
        }
        return result.Count == 0 ? null : result;
    }

    /// <summary>The keys of the cards that the given options start, each once.</summary>
    internal static IReadOnlyList<string> Keys(DocumentDecisionEntry? entry, IEnumerable<string> optionIds) =>
        entry?.OptionCards is not { } map ? []
            : optionIds.SelectMany(option => map.GetValueOrDefault(option) ?? []).Select(card => card.Key)
                .Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>The first option of the stored map that <paramref name="options"/> no longer lists.</summary>
    internal static string? MissingOption(JsonObject entry, IReadOnlyDictionary<string, string> options) =>
        (entry[Property] as JsonObject)?.Select(pair => pair.Key).FirstOrDefault(option => !options.ContainsKey(option));

    private static string? Key(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && CardKey().IsMatch(text)
            ? text.ToUpperInvariant() : null;

    private static InvalidDataException Malformed(string entryId, string problem) =>
        new($"{Property} of decision '{entryId}' {problem}.");

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9]{1,5}-[0-9]{1,9}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CardKey();
}
