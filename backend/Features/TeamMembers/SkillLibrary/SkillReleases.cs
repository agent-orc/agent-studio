using AgentStudio.Runner;

namespace AgentStudio.TeamMembers;

public sealed record SetSkillStatusRequest(string? Status, string? Reason, bool Override = false);

/// <summary>Choose one retained package per id before checking catalogue relations.</summary>
internal static class SkillReleases
{
    private static readonly IComparer<string> Precedence = Comparer<string>.Create(SkillVersionRange.CompareVersions);

    private static InstalledSkillPackage Select(IEnumerable<InstalledSkillPackage> versions, bool library)
    {
        var ordered = versions.OrderByDescending(package => package.Sidecar!.Version, Precedence).ToArray();
        // The library shows the publication awaiting a decision. A run can use an
        // earlier release. With no release, keep only the receipt source.
        if (library) return ordered[0];
        return ordered.FirstOrDefault(package => package.ReleaseStatus == "released")
            ?? ordered.FirstOrDefault(package => package.ReleaseStatus == "paused")
            ?? ordered[0];
    }

    // A dependent cannot carry its own instructions without its required skills.
    // Suppress it before admission, retaining the closure for the receipt. Project pins
    // are eligible sources even when the workspace has paused the pinned version.
    internal static IReadOnlyList<InstalledSkillPackage> ApplyRequirements(IReadOnlyList<InstalledSkillPackage> packages,
        IReadOnlyDictionary<string, PinnedSkillText>? pins)
    {
        var unavailable = packages.Where(package => package.ReleaseStatus is "paused" or "candidate"
                && pins?.ContainsKey(package.Sidecar!.Id) != true)
            .DistinctBy(package => package.Sidecar!.Id, StringComparer.Ordinal)
            .ToDictionary(package => package.Sidecar!.Id, package => package.ReleaseStatus!, StringComparer.Ordinal);
        if (unavailable.Count == 0) return packages;
        var result = packages.ToArray();
        bool changed;
        do
        {
            changed = false;
            for (var index = 0; index < result.Length; index++)
            {
                var sidecar = result[index].Sidecar!;
                if (unavailable.ContainsKey(sidecar.Id)) continue;
                var blocker = sidecar.RequiredSkills.FirstOrDefault(skill => unavailable.ContainsKey(skill.Id));
                if (blocker is null) continue;
                var reason = unavailable[blocker.Id];
                unavailable.Add(sidecar.Id, reason);
                result[index] = result[index] with { ReleaseStatus = reason };
                changed = true;
            }
        } while (changed);
        return result;
    }

    internal static IReadOnlyList<InstalledSkillPackage> Catalogue(IReadOnlyList<InstalledSkillPackage> packages, bool library)
    {
        var valid = packages.Where(package => package.Error is null).GroupBy(package => (package.Scope, package.Sidecar!.Id))
            .Select(group => Select(group, library)).ToArray();
        var product = SkillCatalogue.ValidateRelations(
            valid.Where(package => package.Scope == SkillCatalogue.ProductScope).ToArray());
        var merged = SkillCatalogue.Merge(product,
            valid.Where(package => package.Scope == SkillCatalogue.WorkspaceScope));
        return [.. merged, .. packages.Where(package => package.Error is not null)];
    }
}
