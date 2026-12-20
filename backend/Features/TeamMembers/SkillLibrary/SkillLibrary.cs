using System.Text.Json;
using AgentStudio.DecisionRecords;

namespace AgentStudio.TeamMembers;

/// <summary>One skill package the installation delivers: its folder and the text of its <c>skill.json</c>, null when absent.</summary>
internal sealed record SkillPackageSource(string Package, string? Sidecar);

/// <summary>
/// AGT-5076: one row of the Skill library. A valid sidecar fills every field and leaves
/// <c>Error</c> null; an invalid or missing sidecar keeps the package name and carries the
/// validator message in <c>Error</c>, so it shows as an error row instead of disappearing.
/// </summary>
public sealed record SkillLibraryEntry(string Package, string? Id, string? Kind, string? Version, string? OwnerRoleId,
    IReadOnlyList<string> Roles, IReadOnlyList<string> Paths, IReadOnlyList<string> Modes, string? Error);

/// <summary>A card whose runs recorded the skill in their version set (AGT-5052).</summary>
public sealed record SkillUsageCard(string ProjectId, string ProjectName, string CardKey, string? Title, string? State,
    DateTime LastUsedUtc, int Runs, IReadOnlyList<string> Versions);

public sealed record SkillLibraryDetail(SkillLibraryEntry Skill, IReadOnlyList<SkillUsageCard> Usage);

/// <summary>A run that recorded a skill, reduced to the card it ran for.</summary>
internal sealed record SkillCardRun(string Project, string Job, DateTime AtUtc, string? Version);

/// <summary>Pure rules of the Skill library: sidecar rows and the card a run belongs to.</summary>
internal static class SkillLibrary
{
    internal static IReadOnlyList<SkillLibraryEntry> Entries(IEnumerable<SkillPackageSource> packages) =>
        packages.Select(Entry).OrderBy(entry => entry.Error is null ? 0 : 1)
            .ThenBy(entry => entry.Id ?? entry.Package, StringComparer.Ordinal).ToArray();

    internal static SkillLibraryEntry Entry(SkillPackageSource package)
    {
        if (string.IsNullOrWhiteSpace(package.Sidecar))
            return Invalid(package.Package, "skill.json is missing.");
        try
        {
            var sidecar = SkillSidecarValidator.Parse(package.Sidecar);
            return new(package.Package, sidecar.Id, sidecar.Kind, sidecar.Version, sidecar.OwnerRoleId, sidecar.Roles,
                sidecar.Triggers.AnyOf.SelectMany(selector => selector.Paths).Distinct(StringComparer.Ordinal).ToArray(),
                sidecar.Triggers.Modes, null);
        }
        catch (JsonException ex)
        {
            return Invalid(package.Package, ex.Message);
        }
    }

    private static SkillLibraryEntry Invalid(string package, string error) =>
        new(package, null, null, null, null, [], [], [], error);

    /// <summary>
    /// The card of a coding or review run (<see cref="StudioRunIds"/>) with the semantic
    /// version it recorded for the skill. Team member, engine and brief check runs have no card.
    /// </summary>
    internal static SkillCardRun? CardRun(StudioObjectRead read, string skillId)
    {
        if (read.Run.Split(':') is not ["coding" or "review", var project, var job, ..]
            || project.Length == 0 || job.Length == 0)
            return null;
        var entry = read.Versions.FirstOrDefault(version => version.Kind == StudioVersionKinds.Skill && version.Id == skillId);
        return new(project, job, read.AtUtc, entry?.Number);
    }
}
