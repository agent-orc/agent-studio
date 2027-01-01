namespace AgentStudio.TeamMembers;

public sealed record TeamMemberCatalogueEntry(TeamMemberDescriptorV1 Descriptor, string Digest);

/// <summary>
/// The built-in Agent role catalogue (PT-D1, PT-D12): the descriptors shipped as
/// <c>backend/Policies/team-members/&lt;id&gt;.team-member.json</c> and embedded in the
/// assembly. The catalogue is read-only product content; a workspace changes
/// how a team member runs through its activation, or forks it into a custom
/// Agent role, and never edits these files.
/// </summary>
public sealed class TeamMemberCatalogue
{
    public const string ResourcePrefix = "Policies.team-members.";
    public const string ResourceSuffix = ".team-member.json";

    private readonly IReadOnlyDictionary<string, TeamMemberCatalogueEntry> _entries;

    public TeamMemberCatalogue() : this(LoadEmbedded(), fromPolicy: true) { }

    /// <summary>Builds a catalogue from descriptors; refuses an invalid descriptor or a duplicate id.</summary>
    public TeamMemberCatalogue(IEnumerable<TeamMemberDescriptorV1> descriptors) : this(descriptors, fromPolicy: false) { }

    internal TeamMemberCatalogue(IEnumerable<TeamMemberDescriptorV1> descriptors, bool fromPolicy)
    {
        var entries = new Dictionary<string, TeamMemberCatalogueEntry>(StringComparer.Ordinal);
        foreach (var descriptor in descriptors)
        {
            var errors = TeamMemberDescriptorValidator.Validate(descriptor, fromPolicy);
            if (errors.Count > 0)
                throw new InvalidOperationException($"Team member descriptor '{descriptor.Id}' is invalid: {string.Join(" ", errors)}");
            if (!entries.TryAdd(descriptor.Id, new TeamMemberCatalogueEntry(descriptor, TeamMemberDescriptorDigest.Compute(descriptor))))
                throw new InvalidOperationException($"Team member descriptor '{descriptor.Id}' is defined twice.");
        }
        _entries = entries;
    }

    public IReadOnlyList<TeamMemberCatalogueEntry> Entries
        => _entries.Values.OrderBy(entry => entry.Descriptor.Id, StringComparer.Ordinal).ToList();

    public TeamMemberCatalogueEntry? Find(string id) => _entries.GetValueOrDefault(id);

    private static IEnumerable<TeamMemberDescriptorV1> LoadEmbedded()
    {
        var assembly = typeof(TeamMemberCatalogue).Assembly;
        foreach (var name in assembly.GetManifestResourceNames()
                     .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal)
                                    && name.EndsWith(ResourceSuffix, StringComparison.Ordinal))
                     .Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            var descriptor = TeamMemberDescriptorJson.Parse(reader.ReadToEnd());
            var stem = name[ResourcePrefix.Length..^ResourceSuffix.Length];
            if (descriptor.Id != stem)
                throw new InvalidOperationException($"Team member descriptor '{descriptor.Id}' must live in '{descriptor.Id}{ResourceSuffix}', not '{stem}{ResourceSuffix}'.");
            yield return descriptor;
        }
    }
}
