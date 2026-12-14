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
    [DisallowNull] [property: DisallowNull] string? GeneratedFrom = null);

public sealed record SkillTriggersV1(IReadOnlyList<SkillPathSelectorV1> AnyOf, IReadOnlyList<string> Modes);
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
        if (sidecar.SchemaVersion != 1) errors.Add("schemaVersion must be 1.");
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

        ValidateTriggers(sidecar.Triggers, errors);
        return errors;
    }

    private static void ValidateTriggers(SkillTriggersV1? triggers, List<string> errors)
    {
        if (triggers?.Modes is not { Count: > 0 } modes || !AreDistinct(modes)
            || modes.Any(mode => mode is not ("coding" or "planning" or "research" or "concept")))
            errors.Add("triggers.modes must list at least one distinct supported mode.");
        if (triggers?.AnyOf is not { Count: > 0 } selectors)
        {
            errors.Add("triggers.anyOf must contain at least one path selector.");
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
