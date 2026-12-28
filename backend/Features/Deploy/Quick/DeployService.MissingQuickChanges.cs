using AgentStudio.Projects;

namespace AgentStudio.Deploy;

/// <summary>AGT-5568: a large deploy never removes a quick change that is live.</summary>
public sealed partial class DeployService
{
    /// <summary>The live quick changes that the commit lacks; null for an unknown project.</summary>
    internal MissingQuickChanges? MissingQuickChanges(string project, string target, string commit)
        => ResolveDeploySettingsProject(project) is { } name ? _quickContainment.Read(name, target, commit) : null;

    /// <summary>
    /// Why the release may not go to Production; null when it may. A rollback goes
    /// back to an earlier version on purpose, so it is never refused here.
    /// </summary>
    private string? MissingInProduction(string project, Release release, string environmentKind, DeployIntent intent)
    {
        if (environmentKind != EnvironmentKinds.Production || intent == DeployIntent.Rollback) return null;
        var missing = _quickContainment.Read(ResolveDeploySettingsProject(project) ?? project,
            QuickMarkTargets.Master, release.CommitSha);
        return missing.Error ?? (missing.CardKeys.Count == 0 ? null
            : $"Release {release.Version} does not contain these quick changes that are live in Production: "
                + $"{string.Join(", ", missing.CardKeys)}. Deploy a release that contains them.");
    }
}
