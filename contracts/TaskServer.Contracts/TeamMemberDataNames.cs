using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>Transitional names for records shared with installations on earlier versions.</summary>
public static class TeamMemberDataNames
{
    public const string LegacyKind = "persona";
    public const string LegacyCollection = "personas";
    public const string LegacyIdPrefix = "persona:";

    private static readonly Regex CurrentTokenPattern = new(@"(?<![a-z])team-members?(?![a-z])", RegexOptions.CultureInvariant);
    private static readonly Regex LegacyTokenPattern = new(@"(?<![a-z])personas?(?![a-z])", RegexOptions.CultureInvariant);

    public static string LegacyProperty(string name) =>
        name.Replace("TeamMember", "Persona", StringComparison.Ordinal)
            .Replace("teamMember", "persona", StringComparison.Ordinal);

    public static string LegacyToken(string value) =>
        CurrentTokenPattern.Replace(value, match => match.Value.EndsWith('s') ? LegacyCollection : LegacyKind);

    public static string CurrentToken(string value) =>
        LegacyTokenPattern.Replace(value, match => match.Value == LegacyCollection ? "team-members" : "team-member");

    // Each replacement is a single pass so the plural is never processed as a singular.
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(path))]
    public static string? ReadPath(string? path)
    {
        if (path is null || File.Exists(path)) return path;
        var directory = Path.GetDirectoryName(path);
        if (directory is null) return path;
        var folder = Path.GetFileName(directory);
        return folder == LegacyCollection || folder.StartsWith(LegacyKind + "-", StringComparison.Ordinal)
            ? Path.Combine(Path.GetDirectoryName(directory)!, CurrentToken(folder), Path.GetFileName(path))
            : path;
    }

    public static IJsonTypeInfoResolver StorageResolver { get; } = new DefaultJsonTypeInfoResolver
    {
        Modifiers = { UseStorageProperties },
    };

    public static IJsonTypeInfoResolver ApiResolver { get; } = new DefaultJsonTypeInfoResolver
    {
        Modifiers = { type => AddAliases(type, false) },
    };

    public static void UseStorageProperties(JsonTypeInfo type) => AddAliases(type, true);

    private static void AddAliases(JsonTypeInfo type, bool legacyWriter)
    {
        if (type.Kind != JsonTypeInfoKind.Object) return;

        foreach (var property in type.Properties.ToArray())
        {
            var current = property.Name;
            if (property.CustomConverter is null)
            {
                var field = current.ToLowerInvariant();
                if (property.PropertyType == typeof(string)
                    && field is "kind" or "reason" or "operation" or "operationid" or "consumer")
                    property.CustomConverter = new TokenConverter(legacyWriter);
                else if (property.PropertyType == typeof(IReadOnlyList<string>)
                    && field is "operations" or "areas" or "triggers" or "triggerkinds")
                    property.CustomConverter = new TokensConverter(legacyWriter);
                else if (property.PropertyType == typeof(IReadOnlyDictionary<string, int>) && field == "focus")
                    property.CustomConverter = new FocusConverter(legacyWriter);
            }

            var legacy = LegacyProperty(current);
            if (legacy == current) continue;
            if (legacyWriter) property.Name = legacy;

            // Match the alternate JSON name independently of constructor
            // binding. A different metadata type prevents a positional record
            // parameter from binding to both names.
            if (property.Set is not { } setter) continue;
            var alias = type.CreateJsonPropertyInfo(typeof(JsonElement), legacyWriter ? current : legacy);
            alias.Set = (instance, value) =>
                setter(instance, ((JsonElement)value!).Deserialize(property.PropertyType, type.Options));
            type.Properties.Add(alias);
        }
    }

    private sealed class TokenConverter(bool legacyWriter) : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => ToCurrent(reader.GetString()!);

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            => writer.WriteStringValue(legacyWriter ? ToLegacy(value) : ToCurrent(value));
    }

    private sealed class TokensConverter(bool legacyWriter) : JsonConverter<IReadOnlyList<string>>
    {
        public override IReadOnlyList<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => JsonSerializer.Deserialize<string[]>(ref reader, options)!.Select(ToCurrent).ToArray();

        public override void Write(Utf8JsonWriter writer, IReadOnlyList<string> value, JsonSerializerOptions options)
            => JsonSerializer.Serialize(writer, value.Select(token => legacyWriter ? ToLegacy(token) : ToCurrent(token)), options);
    }

    private sealed class FocusConverter(bool legacyWriter) : JsonConverter<IReadOnlyDictionary<string, int>>
    {
        public override IReadOnlyDictionary<string, int> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => JsonSerializer.Deserialize<Dictionary<string, int>>(ref reader, options)!
                .ToDictionary(pair => ToCurrent(pair.Key), pair => pair.Value, StringComparer.Ordinal);

        public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, int> value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            foreach (var (key, weight) in value)
                writer.WriteNumber(legacyWriter ? ToLegacy(key) : ToCurrent(key), weight);
            writer.WriteEndObject();
        }
    }

    private static string ToCurrent(string token) => token switch
    {
        "Persona" => "TeamMember",
        _ when token.Any(char.IsWhiteSpace) => token,
        _ => CurrentToken(token),
    };

    private static string ToLegacy(string token) => token switch
    {
        "TeamMember" => "Persona",
        _ when token.Any(char.IsWhiteSpace) => token,
        _ => LegacyToken(token),
    };
}
