using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5408: reads the JSON answer of a team member session. A refused answer names the path of the
/// wrong field and the expected type, so the session can correct it.
/// </summary>
internal static class TeamMemberAnswerFormat
{
    internal const string Refused = "response-schema-invalid";
    internal const int MaxDetailChars = 300;

    internal static (T? Answer, string? Detail) Read<T>(string text, JsonSerializerOptions options) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(text, options) is { } answer ? (answer, null) : (null, "$: object expected");
        }
        catch (JsonException ex) { return (null, Bound(Describe(text, ex.Path ?? "$", options.GetTypeInfo(typeof(T))))); }
    }

    private static string Describe(string text, string path, JsonTypeInfo type)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return DescribeField(document.RootElement, path, type);
        }
        catch (JsonException ex)
        {
            return $"{path}: valid JSON expected at line {ex.LineNumber + 1}, position {ex.BytePositionInLine + 1}";
        }
    }

    private static string DescribeField(JsonElement value, string path, JsonTypeInfo type)
    {
        var at = "$";
        while (at != path)
        {
            if (type.Kind == JsonTypeInfoKind.Enumerable && value.ValueKind == JsonValueKind.Array && type.ElementType is { } element)
            {
                var index = Enumerable.Range(0, value.GetArrayLength()).FirstOrDefault(n => Leads(path, $"{at}[{n}]"), -1);
                if (index < 0) break;
                (at, value, type) = ($"{at}[{index}]", value[index], type.Options.GetTypeInfo(element));
                continue;
            }
            if (type.Kind != JsonTypeInfoKind.Object || value.ValueKind != JsonValueKind.Object) break;
            var field = value.EnumerateObject().Select(row => (Path: Child(at, row.Name), row.Name, row.Value))
                .FirstOrDefault(row => Leads(path, row.Path));
            if (field.Path is null) break;
            if (Find(type, field.Name) is not { } property) return $"{field.Path}: unknown field";
            (at, value, type) = (field.Path, field.Value, type.Options.GetTypeInfo(property.PropertyType));
        }
        if (at == path && type.Kind == JsonTypeInfoKind.Object && value.ValueKind == JsonValueKind.Object)
        {
            var missing = type.Properties.Where(property => property.IsRequired
                    && !value.EnumerateObject().Any(row => Find(type, row.Name) == property))
                .Select(property => $"{Child(at, property.Name)}: {Expected(type.Options.GetTypeInfo(property.PropertyType))} expected, field is missing")
                .ToArray();
            if (missing.Length > 0) return string.Join("; ", missing);
        }
        return at == path ? $"{path}: {Expected(type)} expected" : $"{path}: valid value expected";
    }

    // The serializer writes a name in brackets when it holds one of these characters.
    private static string Child(string parent, string name) =>
        name.AsSpan().IndexOfAny(". '/\"[]()\t\n\r\f\b\\\u0085\u2028\u2029") >= 0 ? $"{parent}['{name}']" : $"{parent}.{name}";

    private static bool Leads(string path, string prefix) => path.StartsWith(prefix, StringComparison.Ordinal)
        && (path.Length == prefix.Length || path[prefix.Length] is '.' or '[');

    private static JsonPropertyInfo? Find(JsonTypeInfo type, string name) => type.Properties.FirstOrDefault(property =>
        property.Name.Equals(name, type.Options.PropertyNameCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

    private static string Expected(JsonTypeInfo type)
    {
        var target = Nullable.GetUnderlyingType(type.Type) ?? type.Type;
        if (target.IsEnum) return "known name";
        return Type.GetTypeCode(target) switch
        {
            TypeCode.String or TypeCode.Char => "text",
            TypeCode.Boolean => "true or false",
            TypeCode.DateTime => "ISO 8601 time",
            TypeCode.Double or TypeCode.Single or TypeCode.Decimal => "number",
            >= TypeCode.SByte and <= TypeCode.UInt64 => "whole number",
            _ when target == typeof(DateTimeOffset) => "ISO 8601 time",
            _ when type.Kind == JsonTypeInfoKind.Enumerable => "list",
            _ when type.Kind is JsonTypeInfoKind.Object or JsonTypeInfoKind.Dictionary => "object",
            _ => "valid value",
        };
    }

    private static string Bound(string detail)
    {
        // A field name comes from the model, so it may hold line breaks.
        var line = string.Concat(detail.Select(c => char.IsControl(c) ? ' ' : c));
        if (line.Length <= MaxDetailChars) return line;
        return line[..(char.IsHighSurrogate(line[MaxDetailChars - 1]) ? MaxDetailChars - 1 : MaxDetailChars)];
    }
}
