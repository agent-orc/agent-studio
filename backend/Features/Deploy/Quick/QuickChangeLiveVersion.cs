using System.Text.Json;
using AgentStudio.Projects;

namespace AgentStudio.Deploy;

/// <summary>
/// AGT-5565: the commit that is live at Beta or Master. For the project the
/// running Studio is built from, Master is the commit of the interface: the
/// last quick change that is live there (AGT-5570), or the commit of the
/// server. Everywhere else it is the source commit of the last healthy deploy
/// job of the declared environment.
/// </summary>
public class QuickChangeLiveVersion(ProjectEnvironmentService environments, DeployStore store,
    InstanceDeployService instance)
{
    public string? ServerVersion(string project) => instance.Overlay(project)?.ServerCommit;

    /// <summary>Whether the running Studio is built from the project, so that no deploy job switches its Master.</summary>
    public bool IsStudio(string project) => instance.IsSource(project);

    /// <summary>Null when nothing is live at the target or Studio cannot say what is.</summary>
    public virtual string? Read(string project, string target)
    {
        if (target == QuickMarkTargets.Master && instance.Overlay(project) is { } studio)
            return studio.ReleaseUncertain ? null
                : QuickMasterPolicy.LiveChanges(studio.ServerCommit, studio.InterfaceSwitchedAtUtc, store.ReadQuickChanges(project))
                    .LastOrDefault()?.QuickCommit ?? studio.ServerCommit;
        try
        {
            var view = environments.Read(project);
            var kind = QuickReleasePolicy.DeclarationKind(target);
            var environment = view?.Environments.FirstOrDefault(item => item.Declaration.Kind == kind)?.Declaration;
            if (environment is null) return null;
            // A confirmed stop ends what the last healthy job put live.
            var last = view!.Jobs.Where(job => job.EnvironmentId == environment.Id && job.Kind == "standard"
                    && job.RunbookName is null && job.Tenant is null
                    && (job.Status == "healthy" || job is { IsStop: true, Status: "stopped" }))
                .OrderBy(job => job.FinishedAt ?? job.CreatedAt).LastOrDefault();
            if (last is null || last.IsStop) return null;
            // A normal deploy job names its release; only the release holds the commit.
            return last.SourceCommit ?? store.ReadReleases(project).LastOrDefault(release =>
                last.ReleaseId is null
                    ? release.ArtifactDigests.Any(digest =>
                        DeployService.DigestOf(digest) == DeployService.DigestOf(last.Artifact))
                    : release.Id == last.ReleaseId)?.CommitSha;
        }
        catch (JsonException exception)
        {
            SilentCatch.Note(exception, "Quick change: the environment declarations are unreadable, so no version counts as live");
            return null;
        }
    }
}
