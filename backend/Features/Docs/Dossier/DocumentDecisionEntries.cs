using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentStudio.Docs;

public sealed record DocumentDecisionEntry(
    string Id, string? DecisionId, string Title, string? Question, IReadOnlyDictionary<string, string> Options,
    string? OptionNotes, string? Recommended, string? Recommendation, string? Rationale, string Status,
    string? AssumedOption, string? SelectedOption, string? ConfirmedBy, string? Supersedes,
    string? SupersededBy, string? Resolution, JsonArray? History)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal string[] GoalCriteria { get; init; } = [];

    /// <summary>The cards each option starts (AGT-5556); absent for an entry without the map.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, IReadOnlyList<DocumentOptionCard>>? OptionCards { get; init; }

    /// <summary>How far the cards of the answer are (AGT-5557); only in the document detail and only for a confirmed decision.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DecisionProgress? Progress { get; init; }

    /// <summary>When the register confirmed the entry, as the descriptor stores it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? ConfirmedAt { get; init; }
}

public sealed record DocumentDecisionChange
{
    public string Action { get; init; } = "";
    public string? ExpectedRevision { get; init; }
    public string? DecisionId { get; init; }
    public string[]? DecisionIds { get; init; }
    public bool All { get; init; }
    public string? Option { get; init; }
    public string? Reason { get; init; }
    public string? Title { get; init; }
    public string? Question { get; init; }
    public Dictionary<string, string>? Options { get; init; }
    public string? Rationale { get; init; }
    public string? ReplacementId { get; init; }
}

/// <summary>Embedded document decisions, independent of the document's own lifecycle.</summary>
public static class DocumentDecisionEntries
{
    private static readonly string[] Editable = ["title", "question", "options", "rationale"];
    private sealed record Entry(string Id, JsonObject Data, string Status, bool Explicit);

    internal static IReadOnlyList<DocumentDecisionEntry>? Read(JsonElement descriptor)
    {
        if (!descriptor.TryGetProperty("openDecisions", out var open)
            && !descriptor.TryGetProperty("decisions", out _)) return null;
        var entries = new JsonObject
        {
            ["openDecisions"] = open.ValueKind == JsonValueKind.Array ? JsonNode.Parse(open.GetRawText()) : null,
            ["decisions"] = descriptor.TryGetProperty("decisions", out var closed)
                && closed.ValueKind == JsonValueKind.Array ? JsonNode.Parse(closed.GetRawText()) : null,
        };
        return Read(entries);
    }

    internal static IReadOnlyList<DocumentDecisionEntry> Read(JsonObject descriptor) =>
        [.. Entries(descriptor).Select(Project)];

    private static List<Entry> Entries(JsonObject descriptor)
    {
        var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        ReadArray("openDecisions", "open");
        ReadArray("decisions", "decided");
        return [.. entries.Values];

        void ReadArray(string property, string fallback)
        {
            if (descriptor[property] is not JsonArray list) return;
            foreach (var item in list.OfType<JsonObject>())
            {
                var id = Text(item["id"]) ?? Text(item["decisionId"]);
                if (id is null) continue;
                var status = Text(item["status"])?.ToLowerInvariant();
                var normalized = status switch
                {
                    "open" or "assumed" or "decided" or "superseded" => status,
                    "resolved" => "decided",
                    _ => null,
                };
                if (normalized is null && entries.TryGetValue(id, out var previous) && previous.Explicit)
                    continue;
                var legacy = Text(item["superseded"]) is not null ? "superseded" : fallback;
                entries[id] = new(id, item, normalized ?? legacy, normalized is not null);
            }
        }
    }

    private static DocumentDecisionEntry Project(Entry entry)
    {
        var data = entry.Data;
        var options = Options(data);
        return new(entry.Id, Text(data["decisionId"]), Text(data["title"]) ?? entry.Id,
            Text(data["question"]), options, Text(data["options"]), Text(data["recommended"]),
            Text(data["recommendation"]), Text(data["rationale"]), entry.Status, Text(data["assumedOption"]),
            Text(data["selectedOption"]), Text(data["confirmedBy"]) ?? Text(data["decidedBy"]),
            Text(data["supersedes"]), Text(data["supersededBy"]),
            Text(data["superseded"]) ?? Text(data["resolved"]), data["history"] as JsonArray)
        {
            GoalCriteria = data["goalCriteria"] is JsonArray criteria
                ? criteria.Select(Text).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [],
            OptionCards = DocumentOptionCards.Read(data, entry.Id, options),
            ConfirmedAt = Text(data["confirmedAt"]) ?? Text(data["decidedAt"]),
        };
    }

    private static Dictionary<string, string> Options(JsonObject data) =>
        data["options"] is JsonObject options
            ? options.Where(pair => Text(pair.Value) is not null)
                .ToDictionary(pair => pair.Key, pair => Text(pair.Value)!, StringComparer.Ordinal)
            : new(StringComparer.Ordinal);

    internal static bool CanAssume(IReadOnlyList<DocumentDecisionEntry>? entries, string decisionId) =>
        Find(entries, decisionId) is { Status: "open", Recommended: not null };

    /// <summary>The entry with this id, else the only entry with it as <c>decisionId</c>.</summary>
    internal static DocumentDecisionEntry? Find(IReadOnlyList<DocumentDecisionEntry>? entries, string? id)
    {
        if (entries is null) return null;
        if (entries.FirstOrDefault(entry => Same(entry.Id, id)) is { } exact) return exact;
        var aliases = entries.Where(entry => Same(entry.DecisionId, id)).Take(2).ToArray();
        return aliases.Length == 1 ? aliases[0] : null;
    }

    internal static bool Assume(JsonObject descriptor, string decisionId, string card,
        string actor, DateTime acceptedAtUtc, string at)
    {
        var entry = Find(Entries(descriptor), decisionId);
        if (entry is not { Status: "open" } || Text(entry.Data["recommended"]) is not { } option) return false;
        // A replay of an old acceptance must not undo the Owner's reopening.
        if (entry.Data["history"] is JsonArray history && history.OfType<JsonObject>().Any(record =>
            Text(record["state"]) == "reopened" && DateTimeOffset.TryParse(Text(record["editedAt"]), out var reopened)
            && reopened.UtcDateTime >= acceptedAtUtc)) return false;
        entry.Data["status"] = "assumed";
        entry.Data["assumedOption"] = option;
        Append(entry.Data, "assumed", actor, at, "Accepted linked card.", new() { ["assumedOption"] = option },
            card);
        return true;
    }

    internal static (string Code, string Message)? Apply(JsonObject descriptor, DocumentDecisionChange change,
        string actor, string at)
    {
        var entries = Entries(descriptor);
        if (change.Action == "confirm-assumed")
        {
            if (change.All == (change.DecisionIds is { Length: > 0 }))
                return ("validation", "Send selected decision ids or choose all assumed decisions.");
            var selected = change.All
                ? entries.Where(entry => entry.Status == "assumed").ToArray()
                : change.DecisionIds!.Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(id => Find(entries, id)).ToArray();
            if (selected.Any(entry => entry is not { Status: "assumed" }
                || Text(entry.Data["assumedOption"]) is null))
                return ("decision-changed", "One or more selected decisions are no longer ready to confirm.");
            foreach (var entry in selected)
                Decide(entry!.Data, Text(entry.Data["assumedOption"])!, actor, at, change.Reason);
            return null;
        }

        var target = Find(entries, change.DecisionId);
        if (target is null) return ("not-found", "No decision with this id in the document.");
        if (target.Status == "superseded")
            return ("decision-changed", "This decision has been superseded.");
        var data = target.Data;
        switch (change.Action)
        {
            case "edit":
                if (change.Options?.Any(pair => string.IsNullOrWhiteSpace(pair.Key)
                    || string.IsNullOrWhiteSpace(pair.Value)) == true)
                    return ("validation", "Each option needs an id and label.");
                if (change.Options is not null && DocumentOptionCards.MissingOption(data, change.Options) is { } named)
                    return ("validation", $"Option '{named}' starts cards. Remove it from optionCards before you remove the option.");
                var values = new JsonNode?[] { change.Title, change.Question,
                    JsonSerializer.SerializeToNode(change.Options), change.Rationale };
                var edits = new JsonObject();
                foreach (var (field, value) in Editable.Zip(values))
                {
                    if (value is null || JsonNode.DeepEquals(data[field], value)) continue;
                    edits[field] = Difference(data[field], value);
                    data[field] = value;
                }
                if (target.Status == "decided" && edits.Count > 0)
                    Append(data, "edited", actor, at, change.Reason, edits);
                return null;

            case "decide":
                var option = change.Option?.Trim() ?? Text(data["assumedOption"]) ?? Text(data["recommended"]);
                if (string.IsNullOrEmpty(option))
                    return ("validation", "Select an option for this decision.");
                if (target.Status == "decided")
                    return Text(data["selectedOption"]) == option ? null
                        : ("decision-changed", "Reopen or supersede this decision to choose a different option.");
                if (option != Text(data["assumedOption"]) && option != Text(data["recommended"])
                    && !Options(data).ContainsKey(option))
                    return ("validation", "Select an option listed on the decision.");
                Decide(data, option, actor, at, change.Reason);
                return null;

            case "reopen":
                if (target.Status != "decided") return ("decision-changed", "Only a decided decision can be reopened.");
                var former = data["selectedOption"]?.DeepClone();
                ClearChoice(data);
                data["status"] = "open";
                Append(data, "reopened", actor, at, change.Reason, new()
                {
                    ["status"] = Difference("decided", "open"), ["selectedOption"] = Difference(former, null),
                });
                return null;

            case "supersede":
                if (target.Status != "decided") return ("decision-changed", "Only a decided decision can be superseded.");
                var replacementId = change.ReplacementId?.Trim();
                if (string.IsNullOrWhiteSpace(replacementId) || replacementId.Length > 120
                    || replacementId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.')
                    || Find(entries, replacementId) is not null)
                    return ("validation", "Enter a new decision id using letters, digits, hyphens, underscores or dots.");
                var replacement = (JsonObject)data.DeepClone();
                ClearChoice(replacement);
                replacement.Remove("decisionId");
                replacement.Remove("history");
                replacement.Remove("supersededBy");
                replacement["id"] = replacementId;
                replacement["supersedes"] = target.Id;
                replacement["status"] = "open";
                ((JsonArray)data.Parent!).Add(replacement);
                data["status"] = "superseded";
                data["supersededBy"] = replacementId;
                Append(data, "superseded", actor, at, change.Reason, new() { ["supersededBy"] = replacementId });
                Append(replacement, "opened", actor, at, change.Reason, new() { ["supersedes"] = target.Id });
                return null;

            default:
                return ("validation", "Choose edit, decide, confirm-assumed, reopen or supersede.");
        }
    }

    private static Entry? Find(List<Entry> entries, string? id)
    {
        if (entries.FirstOrDefault(entry => Same(entry.Id, id)) is { } exact) return exact;
        var aliases = entries.Where(entry => Same(Text(entry.Data["decisionId"]), id)).Take(2).ToArray();
        return aliases.Length == 1 ? aliases[0] : null;
    }

    private static bool Same(string? left, string? right) => left is not null && right is not null
        && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static void Decide(JsonObject data, string option, string actor, string at, string? reason)
    {
        data["status"] = "decided";
        data["selectedOption"] = option;
        data["confirmedBy"] = actor;
        data["confirmedAt"] = at;
        Append(data, "decided", actor, at, reason, new() { ["selectedOption"] = option });
    }

    private static void ClearChoice(JsonObject data)
    {
        foreach (var field in new[] { "assumedOption", "selectedOption", "confirmedBy", "confirmedAt",
            "decidedBy", "decidedAt", "decisionNote", "resolved" })
            data.Remove(field);
    }

    private static JsonObject Difference(JsonNode? from, JsonNode? to) =>
        new() { ["from"] = from?.DeepClone(), ["to"] = to?.DeepClone() };

    private static void Append(JsonObject data, string action, string actor, string at, string? reason,
        JsonObject changes, string? card = null)
    {
        if (data["history"] is not JsonArray history)
        {
            history = [];
            data["history"] = history;
        }
        var entry = DecisionRecordService.HistoryEntry(action, actor, at, string.IsNullOrWhiteSpace(reason) ? null : reason.Trim());
        entry["changes"] = changes;
        if (card is not null) entry["card"] = card;
        history.Add(entry);
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
            ? text.Trim() : null;
}
