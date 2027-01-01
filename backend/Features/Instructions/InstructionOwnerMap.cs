using System.Text.Json;

namespace AgentStudio.Instructions;

/// <summary>
/// The owner team members of skills, agent docs and team member charters, shipped as
/// <c>backend/Policies/instructions/instruction-owners.v1.json</c> and embedded
/// in the assembly (AGT-4787, Owner decision E17). Runtime prompts keep their
/// owner in their own review companion instead, so this map never names one.
/// </summary>
public sealed class InstructionOwnerMap
{
    public const string ResourceName = "Policies.instructions.instruction-owners.v1.json";

    /// <summary>The charter default that means "the team member the charter belongs to".</summary>
    public const string SelfOwner = "self";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private readonly IReadOnlyDictionary<string, string> _defaults;
    private readonly IReadOnlyDictionary<string, string> _owners;

    public InstructionOwnerMap() : this(LoadEmbedded()) { }

    public InstructionOwnerMap(string json)
    {
        var file = JsonSerializer.Deserialize<OwnerMapFile>(json, Json)
            ?? throw new InvalidOperationException("The instruction owner map is empty.");
        if (file.SchemaVersion != 1)
            throw new InvalidOperationException($"Instruction owner map schema {file.SchemaVersion} is not supported.");
        _defaults = new Dictionary<string, string>(file.Defaults ?? [], StringComparer.OrdinalIgnoreCase);
        _owners = new Dictionary<string, string>(file.Owners ?? [], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Every owner value the map names, defaults included, without <see cref="SelfOwner"/>.</summary>
    public IEnumerable<string> NamedOwners => _owners.Values.Concat(_defaults.Values)
        .Where(owner => !string.Equals(owner, SelfOwner, StringComparison.OrdinalIgnoreCase))
        .Distinct(StringComparer.Ordinal);

    /// <summary>The instruction ids that carry an explicit owner.</summary>
    public IEnumerable<string> ExplicitIds => _owners.Keys;

    /// <summary>
    /// Resolves the owner of a skill, agent doc or charter: an explicit entry,
    /// else the default of its type. <paramref name="selfId"/> replaces the
    /// <see cref="SelfOwner"/> default (the team member id of a charter).
    /// </summary>
    public InstructionOwner Resolve(string id, string type, string? selfId = null)
    {
        if (_owners.TryGetValue(id, out var owner) && !string.IsNullOrWhiteSpace(owner))
            return new InstructionOwner(Self(owner, selfId), InstructionOwnerSources.OwnerMap);
        if (_defaults.TryGetValue(type, out var fallback) && !string.IsNullOrWhiteSpace(fallback))
            return new InstructionOwner(Self(fallback, selfId), InstructionOwnerSources.TypeDefault);
        return InstructionOwner.None;
    }

    private static string? Self(string owner, string? selfId) =>
        string.Equals(owner, SelfOwner, StringComparison.OrdinalIgnoreCase) ? selfId : owner;

    private static string LoadEmbedded()
    {
        using var stream = typeof(InstructionOwnerMap).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{ResourceName}' is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed class OwnerMapFile
    {
        public int SchemaVersion { get; set; }
        public Dictionary<string, string>? Defaults { get; set; }
        public Dictionary<string, string>? Owners { get; set; }
    }
}

/// <summary>An owner team member and where it came from; <see cref="TeamMember"/> is null when nobody owns the instruction.</summary>
public sealed record InstructionOwner(string? TeamMember, string? Source)
{
    public static readonly InstructionOwner None = new(null, null);
}

/// <summary>Where an owner was resolved from, as named in the API.</summary>
public static class InstructionOwnerSources
{
    /// <summary>The <c>owner</c> field of a runtime prompt's review companion.</summary>
    public const string PromptCompanion = "prompt-companion";
    /// <summary>An explicit entry of the owner map.</summary>
    public const string OwnerMap = "owner-map";
    /// <summary>The owner map's default for the instruction type.</summary>
    public const string TypeDefault = "type-default";
    /// <summary>The owner recorded with an application-wide prompt override.</summary>
    public const string Override = "override";
    /// <summary>An override without its own owner keeps the owner of the prompt it overrides.</summary>
    public const string Inherited = "inherited";
    /// <summary>The owner role declared in an installed skill package.</summary>
    public const string Package = "package";
}
