using System.Text.Json.Nodes;

namespace AgentStudio.WorkApps;

/// <summary>
/// AGT-5177: maps the German field names of the owner's local work apps to the English
/// schema (<c>docs/app/schemas/work-app.schema.json</c>). The mapping is the one table of
/// <c>docs/guides/work-apps.md#german-field-names</c>; English names pass unchanged.
/// </summary>
internal static class WorkAppFieldNames
{
    internal static readonly IReadOnlyDictionary<string, string> TopLevel = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["titel"] = "title",
        ["frage"] = "question",
        ["stand"] = "updatedAt",
        ["naechsterSchritt"] = "nextStep",
        ["studio"] = "studioUrl",
        ["kennzahlen"] = "metrics",
        ["karten"] = "cards",
        ["checkliste"] = "checklist",
        ["entscheidungen"] = "decisions",
        ["pruefen"] = "checks",
        ["verlauf"] = "log",
    };

    /// <summary>Item field names per English list name.</summary>
    internal static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Items =
        new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
        {
            ["metrics"] = Map(("wert", "value"), ("hinweis", "hint"), ("ton", "tone")),
            ["cards"] = Map(("titel", "title"), ("notiz", "note")),
            ["checklist"] = Map(("was", "what"), ("notiz", "note")),
            ["decisions"] = Map(("frage", "question"), ("wahl", "choice"), ("optionen", "options")),
            ["prompts"] = Map(("titel", "title")),
            ["log"] = Map(("zeit", "at"), ("was", "what")),
        };

    internal static readonly IReadOnlyDictionary<string, string> StatusValues = Map(
        ("entwurf", "draft"), ("laeuft", "running"), ("wartet", "waiting"), ("fertig", "done"));

    internal static readonly IReadOnlyDictionary<string, string> ChecklistStatusValues = Map(
        ("offen", "open"), ("erledigt", "done"), ("blockiert", "blocked"));

    internal static readonly IReadOnlyDictionary<string, string> ToneValues = Map(
        ("gut", "good"), ("warnung", "warn"), ("schlecht", "bad"));

    /// <summary>
    /// Returns a copy of <paramref name="state"/> with English names and values. A field
    /// present under both its German and its English name is an error, never a silent pick.
    /// </summary>
    internal static JsonObject ToEnglish(JsonObject state, List<string> errors)
    {
        var result = Rename(state, TopLevel, "$", errors);
        if (result["status"] is JsonValue status && status.TryGetValue<string>(out var statusText)
            && StatusValues.TryGetValue(statusText, out var englishStatus))
            result["status"] = englishStatus;

        foreach (var (list, names) in Items)
        {
            if (result[list] is not JsonArray items) continue;
            for (var index = 0; index < items.Count; index++)
            {
                if (items[index] is not JsonObject item) continue;
                var renamed = Rename(item, names, $"$.{list}[{index}]", errors);
                if (list == "checklist") MapValue(renamed, "status", ChecklistStatusValues);
                if (list == "metrics") MapValue(renamed, "tone", ToneValues);
                items[index] = renamed;
            }
        }
        return result;
    }

    private static JsonObject Rename(JsonObject source, IReadOnlyDictionary<string, string> names, string path,
        List<string> errors)
    {
        var target = new JsonObject();
        foreach (var (name, value) in source)
        {
            var english = names.TryGetValue(name, out var mapped) ? mapped : name;
            if (target.ContainsKey(english))
            {
                errors.Add($"{path}: '{name}' and '{english}' name the same field; keep one.");
                continue;
            }
            target[english] = value?.DeepClone();
        }
        return target;
    }

    private static void MapValue(JsonObject item, string field, IReadOnlyDictionary<string, string> values)
    {
        if (item[field] is JsonValue value && value.TryGetValue<string>(out var text)
            && values.TryGetValue(text, out var english))
            item[field] = english;
    }

    private static IReadOnlyDictionary<string, string> Map(params (string German, string English)[] pairs) =>
        pairs.ToDictionary(pair => pair.German, pair => pair.English, StringComparer.Ordinal);
}
