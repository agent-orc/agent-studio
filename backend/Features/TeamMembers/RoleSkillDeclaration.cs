using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgentStudio.Shared;

namespace AgentStudio.TeamMembers;

public sealed record RoleSkillDeclaration(string Kind, string Id, string Version,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Required = false);

internal static partial class RoleSkillValidator
{
    private const string Number = @"(?:0|[1-9][0-9]*)";
    private const string PrereleaseId = @"(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)";
    private const string VersionSuffix = @"(?:-" + PrereleaseId + @"(?:\." + PrereleaseId +
        @")*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?";
    private const string FullVersion = Number + @"\." + Number + @"\." + Number + VersionSuffix;
    private const string Wildcard = @"[xX*]";
    private const string PartialVersion = @"(?:" + FullVersion + "|" + Number + @"(?:\." +
        Number + @"(?:\." + Wildcard + @")?|\." + Wildcard + @"(?:\." + Wildcard + @")?)?|" +
        Wildcard + @"(?:\." + Wildcard + @"(?:\." + Wildcard + @")?)?)";
    private const string Comparator = @"(?:(?:[<>]=?|[=~^])[ \t]*)?" + PartialVersion;

    [GeneratedRegex(@"\A[a-z][a-z0-9]*(?:-[a-z0-9]+)*/[a-z][a-z0-9]*(?:-[a-z0-9]+)*\z")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"\A" + FullVersion + @"\z")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"\A(?:" + Comparator + @"(?:[ \t]+" + Comparator + ")*|" +
        PartialVersion + @"[ \t]+-[ \t]+" + PartialVersion + @")\z", RegexOptions.NonBacktracking)]
    private static partial Regex RangeAlternativePattern();

    internal static bool IsId(string? id) => id is not null && IdPattern().IsMatch(id);

    internal static bool IsRoleId(string? id) =>
        id is { Length: <= 64 } && !id.EndsWith('\n') && TeamMemberSlug.Pattern().IsMatch(id);

    internal static bool IsKind(string? kind) =>
        kind is "area-best-practice" or "task-procedure" or "project-knowledge" or "role-knowledge";

    internal static bool IsVersion(string? version) => version is not null && VersionPattern().IsMatch(version);

    internal static bool IsRange(string? range) => range is not null &&
        range.Split("||", StringSplitOptions.TrimEntries).All(RangeAlternativePattern().IsMatch);

    internal static void Validate(IReadOnlyList<RoleSkillDeclaration>? skills, List<string> errors,
        bool fromPolicy = false)
    {
        if (skills is null) return;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < skills.Count; index++)
        {
            var skill = skills[index];
            var field = $"skills[{index}]";
            if (skill is null)
            {
                errors.Add($"{field} must be a skill declaration.");
                continue;
            }

            if (!IsId(skill.Id)) errors.Add($"{field}.id must be a lowercase namespace/name.");
            else if (!ids.Add(skill.Id)) errors.Add($"{field}.id duplicates skill id '{skill.Id}'.");

            if (!IsKind(skill.Kind)) errors.Add($"{field}.kind is not a supported skill kind.");
            if (!IsRange(skill.Version)) errors.Add($"{field}.version must be a semantic version range.");
            if (skill.Required && !fromPolicy)
                errors.Add($"{field}.required may be true only in a shipped role policy.");
        }
    }
}
