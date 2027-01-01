namespace AgentStudio.TeamMembers;

/// <summary>Immutable template versions supplied by Studio releases.</summary>
internal static class ShippedTeamTemplates
{
    private const string ResourcePrefix = "Policies.team-templates.";
    private static readonly Lazy<IReadOnlyDictionary<TeamTemplateRef, TeamTemplate>> Library = new(Load);

    internal static IEnumerable<TeamTemplate> Versions => Library.Value.Values;

    internal static TeamTemplate? Find(TeamTemplateRef reference) => Library.Value.GetValueOrDefault(reference);

    private static IReadOnlyDictionary<TeamTemplateRef, TeamTemplate> Load()
    {
        var assembly = typeof(ShippedTeamTemplates).Assembly;
        var templates = new Dictionary<TeamTemplateRef, TeamTemplate>();
        foreach (var resource in assembly.GetManifestResourceNames()
                     .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            var template = TeamTemplate.Parse(reader.ReadToEnd());
            if (template.SchemaVersion != 1 || template.Version < 1 || template.SaveId != Guid.Empty
                || !template.Id.StartsWith("shipped-", StringComparison.Ordinal) || !RoleSkillValidator.IsRoleId(template.Id)
                || resource != FormattableString.Invariant($"{ResourcePrefix}{template.Id}.v{template.Version}.json")
                || !TeamTemplateValidator.ValidName(template.Name) || string.IsNullOrWhiteSpace(template.Purpose))
                throw new InvalidOperationException($"Invalid shipped template identity or metadata in '{resource}'.");
            if (TeamTemplateValidator.ShapeError(template.Shape) is { } error)
                throw new InvalidOperationException($"Invalid shipped template '{resource}'. {error}");
            templates.Add(template.Reference, template);
        }
        return templates;
    }
}
