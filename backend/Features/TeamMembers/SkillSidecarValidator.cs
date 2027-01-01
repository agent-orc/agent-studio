using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentStudio.TeamMembers;

public sealed record SkillSidecarV1(
    int SchemaVersion,
    string Id,
    string Version,
    string Kind,
    string OwnerRoleId,
    IReadOnlyList<string> Roles,
    SkillTriggersV1 Triggers,
    IReadOnlyList<string> DeliveryFiles,
    [DisallowNull] [property: DisallowNull] string? GeneratedFrom = null,
    [DisallowNull] [property: DisallowNull] IReadOnlyList<SkillRequirementV1>? Requires = null,
    [DisallowNull] [property: DisallowNull] IReadOnlyList<string>? ConflictsWith = null,
    [DisallowNull] [property: DisallowNull] string? Replaces = null)
{
    /// <summary>The declared requirements. An absent field declares none.</summary>
    [JsonIgnore] public IReadOnlyList<SkillRequirementV1> RequiredSkills => Requires ?? [];

    /// <summary>The ids this package declares as conflicting. An absent field declares none.</summary>
    [JsonIgnore] public IReadOnlyList<string> ConflictingSkills => ConflictsWith ?? [];
}

/// <summary>A skill this package requires, with a version range in the role declaration grammar.</summary>
public sealed record SkillRequirementV1(string Id, string Version);

public sealed record SkillTriggersV1(IReadOnlyList<SkillPathSelectorV1> AnyOf, IReadOnlyList<string> Modes,
    [DisallowNull] [property: DisallowNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Sessions = null);
public sealed record SkillPathSelectorV1(IReadOnlyList<string> Paths);

public static class SkillSidecarValidator
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static SkillSidecarV1 Parse(string json)
    {
        var sidecar = JsonSerializer.Deserialize<SkillSidecarV1>(json, Options)
            ?? throw new JsonException("A skill sidecar is a JSON object.");
        var errors = Validate(sidecar);
        if (errors.Count > 0) throw new JsonException(string.Join(" ", errors));
        return sidecar;
    }

    public static IReadOnlyList<string> Validate(SkillSidecarV1 sidecar)
    {
        var errors = new List<string>();
        if (sidecar.SchemaVersion is not (1 or 2)) errors.Add("schemaVersion must be 1 or 2.");
        if (!RoleSkillValidator.IsId(sidecar.Id)) errors.Add("id must be a lowercase namespace/name.");
        if (!RoleSkillValidator.IsVersion(sidecar.Version)) errors.Add("version must be a semantic version.");
        if (!RoleSkillValidator.IsKind(sidecar.Kind)) errors.Add("kind is not a supported skill kind.");
        if (!RoleSkillValidator.IsRoleId(sidecar.OwnerRoleId)) errors.Add("ownerRoleId must be a lowercase role id.");
        if (sidecar.Roles is not { Count: > 0 } || !sidecar.Roles.All(RoleSkillValidator.IsRoleId) || !AreDistinct(sidecar.Roles))
            errors.Add("roles must contain distinct lowercase role ids.");
        if (sidecar.GeneratedFrom is { } source && !IsRelativePath(source, glob: false))
            errors.Add("generatedFrom must be a repository-relative file path.");
        if (sidecar.DeliveryFiles is null || !sidecar.DeliveryFiles.All(path => IsRelativePath(path, glob: false))
            || !AreDistinct(sidecar.DeliveryFiles))
            errors.Add("deliveryFiles must contain distinct package-relative file paths.");

        ValidateTriggers(sidecar.Triggers, sidecar.SchemaVersion, errors);
        ValidateRelations(sidecar, errors);
        return errors;
    }

    private static void ValidateRelations(SkillSidecarV1 sidecar, List<string> errors)
    {
        var required = new HashSet<string>(StringComparer.Ordinal);
        var requires = sidecar.Requires ?? [];
        for (var index = 0; index < requires.Count; index++)
        {
            var requirement = requires[index];
            if (requirement is null || !RoleSkillValidator.IsId(requirement.Id))
                errors.Add($"requires[{index}].id must be a lowercase namespace/name.");
            else if (requirement.Id == sidecar.Id || !required.Add(requirement.Id))
                errors.Add($"requires[{index}].id must name another skill at most once.");
            if (requirement is not null && !RoleSkillValidator.IsRange(requirement.Version))
                errors.Add($"requires[{index}].version must be a semantic version range.");
        }

        var conflicts = sidecar.ConflictsWith ?? [];
        if (!conflicts.All(RoleSkillValidator.IsId) || !AreDistinct(conflicts))
            errors.Add("conflictsWith must contain distinct lowercase namespace/name ids.");
        else if (conflicts.Any(id => id == sidecar.Id || required.Contains(id)))
            errors.Add("conflictsWith must not name the skill itself or a required skill.");

        if (sidecar.Replaces is { } replaced && (!RoleSkillValidator.IsId(replaced) || replaced == sidecar.Id
            || conflicts.Contains(replaced, StringComparer.Ordinal)))
            errors.Add("replaces must name another qualified skill id that the package does not conflict with.");
    }

    private static void ValidateTriggers(SkillTriggersV1? triggers, int schemaVersion, List<string> errors)
    {
        var sessions = triggers?.Sessions;
        if (sessions is not null && schemaVersion != 2)
            errors.Add("triggers.sessions requires schemaVersion 2.");
        if (sessions is not null && (!AreDistinct(sessions)
            || sessions.Any(kind => kind is not ("report" or "investigation" or "alarm" or "trigger" or "manual"))))
            errors.Add("triggers.sessions must list distinct supported session kinds.");

        var hasSessions = schemaVersion == 2 && sessions is { Count: > 0 };
        if (triggers?.Modes is not { } modes || (!hasSessions && modes.Count == 0) || !AreDistinct(modes)
            || modes.Any(mode => mode is not ("coding" or "planning" or "research" or "concept")))
            errors.Add("triggers.modes must list distinct supported modes and may be empty only with session triggers.");
        if (triggers?.AnyOf is not { } selectors || (!hasSessions && selectors.Count == 0))
        {
            errors.Add("triggers.anyOf must contain path selectors and may be empty only with session triggers.");
            return;
        }

        for (var index = 0; index < selectors.Count; index++)
        {
            if (selectors[index]?.Paths is not { Count: > 0 } paths)
                errors.Add($"triggers.anyOf[{index}].paths must contain at least one glob.");
            else if (paths.Any(path => !IsRelativePath(path, glob: true)))
                errors.Add($"triggers.anyOf[{index}].paths contains an invalid repository-relative glob.");
        }
    }

    private static bool AreDistinct(IReadOnlyList<string> values) =>
        values.Distinct(StringComparer.Ordinal).Count() == values.Count;

    /// <summary>A contained package-relative file path: no root, drive, backslash, empty, <c>.</c> or <c>..</c> segment.</summary>
    internal static bool IsPackagePath(string? path) => IsRelativePath(path, glob: false);

    private static bool IsRelativePath(string? path, bool glob)
    {
        if (string.IsNullOrWhiteSpace(path) || path != path.Trim() || path.Any(char.IsControl)
            || path.IndexOfAny(['\\', ':', '"', '<', '>', '|']) >= 0)
            return false;

        if (!glob && path.IndexOfAny(['*', '?']) >= 0) return false;
        if (glob && (path.StartsWith('!') || path.IndexOfAny(['[', ']', '{', '}']) >= 0)) return false;

        return path.Split('/').All(segment => segment is not ("" or "." or "..")
            && (!glob || segment == "**" || !segment.Contains("**", StringComparison.Ordinal)));
    }
}
