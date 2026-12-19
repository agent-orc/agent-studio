using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// Stored names of team member records (AGT-4986). Writers use the team member
/// names; readers still accept the earlier names until AGT-4987
/// removes them.
/// </summary>
public static class TeamMemberDataNames
{
    public const string Kind = "team-member";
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
    /// <summary>
    /// The path to read: <paramref name="path"/> when it exists, otherwise the same file in the
    /// folder of the other spelling when that one exists.
    /// </summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(path))]
    public static string? ReadPath(string? path)
    {
        if (path is null || File.Exists(path)) return path;
        var directory = Path.GetDirectoryName(path);
        if (directory is null || AlternateFolder(directory) is not { } alternate) return path;
        var candidate = Path.Combine(alternate, Path.GetFileName(path));
        return File.Exists(candidate) ? candidate : path;
    }

    /// <summary>
    /// Moves every entry of the sibling of <paramref name="directory"/> with the earlier name
    /// into it and removes the emptied folder. When a file exists under both names, the one
    /// written last wins, so a record an earlier build wrote after a rollback is kept; an
    /// older earlier file stays in place unread. A second run finds nothing to move.
    /// </summary>
    public static string MigrateDirectory(string directory)
    {
        var parent = Path.GetDirectoryName(directory);
        var folder = Path.GetFileName(directory);
        var legacyFolder = LegacyToken(folder);
        if (parent is null || legacyFolder == folder) return directory;
        var legacy = Path.Combine(parent, legacyFolder);
        if (!Directory.Exists(legacy)) return directory;
        if (!Directory.Exists(directory))
        {
            Directory.Move(legacy, directory);
            return directory;
        }
        MoveEntries(legacy, directory);
        return directory;
    }

    private static void MoveEntries(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var destination = Path.Combine(target, Path.GetFileName(file));
            if (Directory.Exists(destination)) continue;
            if (!File.Exists(destination)) File.Move(file, destination);
            else if (File.GetLastWriteTimeUtc(file) > File.GetLastWriteTimeUtc(destination))
                File.Move(file, destination, overwrite: true);
        }
        foreach (var child in Directory.EnumerateDirectories(source))
        {
            var destination = Path.Combine(target, Path.GetFileName(child));
            if (!Directory.Exists(destination) && !File.Exists(destination)) Directory.Move(child, destination);
            else if (Directory.Exists(destination)) MoveEntries(child, destination);
        }
        if (!Directory.EnumerateFileSystemEntries(source).Any()) Directory.Delete(source);
    }

    private static string? AlternateFolder(string directory)
    {
        var parent = Path.GetDirectoryName(directory);
        if (parent is null) return null;
        var folder = Path.GetFileName(directory);
        var alternate = LegacyTokenPattern.IsMatch(folder) ? CurrentToken(folder)
            : CurrentTokenPattern.IsMatch(folder) ? LegacyToken(folder) : null;
        return alternate is null || alternate == folder ? null : Path.Combine(parent, alternate);
    }

    /// <summary>Stored records: writes the team member names, reads both spellings.</summary>
    public static IJsonTypeInfoResolver StorageResolver { get; } = new DefaultJsonTypeInfoResolver
    {
        Modifiers = { UseStorageProperties },
    };

    public static IJsonTypeInfoResolver ApiResolver { get; } = new DefaultJsonTypeInfoResolver
    {
        Modifiers = { type => AddAliases(type, false) },
    };

    /// <summary>
    /// The earlier spelling, for hash forms only: a digest an earlier record carries
    /// must be recomputed from the same bytes, so these forms keep the spelling they were
    /// first computed with. Never use it to write a stored record.
    /// </summary>
    public static IJsonTypeInfoResolver HashResolver { get; } = new DefaultJsonTypeInfoResolver
    {
        Modifiers = { type => AddAliases(type, true) },
    };

    public static void UseStorageProperties(JsonTypeInfo type) => AddAliases(type, false);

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
