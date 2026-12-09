using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace AgentStudio.Tests;

// clock-independent: these dates are only serialized and deserialized.
internal static class RunnerRequestSamples
{
    internal static object Create(Type type, JsonSerializerOptions options)
    {
        options.MakeReadOnly(populateMissingResolver: true);
        return CreateJson(type, options, []).Deserialize(type, options)
            ?? throw new InvalidOperationException($"Could not populate the {type.Name} request.");
    }

    private static JsonNode? CreateJson(Type type, JsonSerializerOptions options, HashSet<Type> parents)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type.IsEnum)
        {
            var values = Enum.GetValues(type);
            return JsonSerializer.SerializeToNode(values.GetValue(values.Length - 1), type, options)!;
        }
        if (type == typeof(string)) return JsonValue.Create("example");
        if (type == typeof(bool)) return JsonValue.Create(true);
        if (type == typeof(DateTime) || type == typeof(DateTimeOffset)) return JsonValue.Create("2026-12-08T12:00:00Z");
        if (type == typeof(DateOnly)) return JsonValue.Create("2026-12-08");
        if (type == typeof(TimeOnly)) return JsonValue.Create("12:00:00");
        if (type == typeof(Guid)) return JsonValue.Create("1db81d42-1bed-44cd-8168-d8bb56754ae5");
        if (type == typeof(TimeSpan)) return JsonValue.Create("00:00:07");
        if (type == typeof(byte[])) return JsonValue.Create("AQID");
        if (type == typeof(Uri)) return JsonValue.Create("https://example.test");
        if (type == typeof(JsonElement) || type == typeof(JsonNode) || type == typeof(object)) return new JsonObject { ["example"] = 1 };
        if (type.IsPrimitive || type == typeof(decimal)) return JsonValue.Create(7);

        // Review evidence can include another command's evidence. Stop at the
        // recursive edge to keep the request finite.
        if (!parents.Add(type)) return null;

        var metadata = options.GetTypeInfo(type);
        var collection = type.GetInterfaces().Prepend(type).FirstOrDefault(candidate =>
            candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>));
        JsonNode sample;
        if (metadata.Kind == JsonTypeInfoKind.Dictionary)
        {
            var valueType = collection!.GetGenericArguments()[0].GetGenericArguments()[1];
            sample = new JsonObject { ["example"] = CreateJson(valueType, options, parents) };
        }
        else if (metadata.Kind == JsonTypeInfoKind.Enumerable)
        {
            sample = new JsonArray(CreateJson(collection!.GetGenericArguments()[0], options, parents));
        }
        else if (metadata.Kind == JsonTypeInfoKind.Object)
        {
            var fields = new JsonObject();
            foreach (var property in metadata.Properties.Where(property => property.Set is not null))
                fields.Add(property.Name, CreateJson(property.PropertyType, options, parents));
            sample = fields;
        }
        else
        {
            throw new InvalidOperationException($"Supply a sample for {type.Name}.");
        }
        parents.Remove(type);
        return sample;
    }
}
