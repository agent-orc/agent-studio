using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentStudio.Shared;

/// <summary>
/// AGT-5236: reads descriptor <c>implementationTasks</c> entries so that one
/// malformed <c>acceptanceScope</c> does not invalidate the whole Dossier.
/// An object that deserializes is used as before. Any other shape leaves
/// <see cref="ConceptImplementationTask.AcceptanceScope"/> null and records
/// <see cref="ConceptImplementationTask.AcceptanceScopeFinding"/> on that
/// entry, which the concept review reports and promotion refuses on.
/// Every other field keeps its strict reading.
/// </summary>
public static class ConceptImplementationTaskReader
{
    public const string AcceptanceScopeFixHint =
        "acceptanceScope must be an object {\"deliveryMode\": \"bounded-slice\", \"slice\": \"...\", \"criteria\": [\"...\"]}";

    /// <summary>Reads one object entry at <paramref name="index"/> of <c>implementationTasks</c>.</summary>
    public static ConceptImplementationTask Read(JsonElement entry, int index, JsonSerializerOptions options)
    {
        var scopeProperties = entry.EnumerateObject()
            .Where(property => string.Equals(property.Name, "acceptanceScope",
                options.PropertyNameCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            .ToArray();
        // System.Text.Json applies the last duplicate, so that one decides.
        if (scopeProperties.Length == 0 || IsReadable(scopeProperties[^1].Value, options))
            return JsonSerializer.Deserialize<ConceptImplementationTask>(entry.GetRawText(), options)!;

        var rest = JsonObject.Create(entry)!;
        foreach (var property in scopeProperties)
            rest.Remove(property.Name);
        return JsonSerializer.Deserialize<ConceptImplementationTask>(rest, options)! with
        {
            AcceptanceScope = null,
            AcceptanceScopeFinding = $"implementationTasks[{index}].acceptanceScope has an unsupported " +
                $"{Describe(scopeProperties[^1].Value)} shape; {AcceptanceScopeFixHint}.",
        };
    }

    /// <summary>
    /// Reads a whole descriptor. When <c>implementationTasks</c> is an array its
    /// object entries go through <see cref="Read"/>; any other entry or shape
    /// deserializes as before, so its errors still surface as exceptions.
    /// </summary>
    public static ConceptWorkbenchDescriptor? ReadDescriptor(string json, JsonSerializerOptions options)
    {
        if (JsonNode.Parse(json) is not JsonObject root)
            return JsonSerializer.Deserialize<ConceptWorkbenchDescriptor>(json, options);
        var tasksName = root.Select(property => property.Key)
            .LastOrDefault(name => string.Equals(name, "implementationTasks",
                options.PropertyNameCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        if (tasksName == null || root[tasksName] is not JsonArray)
            return JsonSerializer.Deserialize<ConceptWorkbenchDescriptor>(json, options);

        using var document = JsonDocument.Parse(json);
        var tasks = document.RootElement.GetProperty(tasksName).EnumerateArray()
            .Select((entry, index) => entry.ValueKind == JsonValueKind.Object
                ? Read(entry, index, options)
                : JsonSerializer.Deserialize<ConceptImplementationTask>(entry.GetRawText(), options)!)
            .ToList();
        root.Remove(tasksName);
        var descriptor = root.Deserialize<ConceptWorkbenchDescriptor>(options);
        return descriptor == null ? null : descriptor with { ImplementationTasks = tasks };
    }

    private static bool IsReadable(JsonElement scope, JsonSerializerOptions options)
    {
        if (scope.ValueKind == JsonValueKind.Null) return true;
        if (scope.ValueKind != JsonValueKind.Object) return false;
        try
        {
            _ = scope.Deserialize<TaskAcceptanceScope>(options);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Describe(JsonElement scope) => scope.ValueKind switch
    {
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.Array => "array",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => "object",
    };
}
