using AgentStudio.Docs;
using AgentStudio.Registry;
using AgentStudio.Review;

namespace AgentStudio.Integration;

/// <summary>AGT-5621: the commit order of a project's integration branch, for red results measured at a commit.</summary>
public interface IIntegrationBranchHistory
{
    string Branch(ProjectRecord project);

    /// <summary>
    /// Whether the integration branch contains the commit. Throws an <see cref="IOException"/> when the
    /// clone does not have the commit and the branch cannot be fetched.
    /// </summary>
    bool IsPublished(ProjectRecord project, string commit, CancellationToken ct);

    /// <summary>Whether <paramref name="tip"/> contains the commit; null when Git cannot tell.</summary>
    bool? Contains(ProjectRecord project, string tip, string commit);
}

public sealed class GitIntegrationBranchHistory(GitService git, TaskScannerService scanner, ProjectSettingsService settings)
    : IIntegrationBranchHistory
{
    public string Branch(ProjectRecord project)
        => settings.Get(project.DisplayName).IntegrationBranch is { } branch && !string.IsNullOrWhiteSpace(branch)
            ? branch : "develop";

    public bool IsPublished(ProjectRecord project, string commit, CancellationToken ct)
    {
        if (!ReviewSubjectStore.IsValidResultSha(commit) || Repository(project) is not { } root) return false;
        var branch = Branch(project);
        if (git.IsAncestor(root, commit, branch) || git.IsAncestor(root, commit, "origin/" + branch)) return true;
        // Without a remote the local branch is the whole truth. Otherwise the clone can lag behind.
        if (git.GetBranchTip(root, "origin/" + branch) is null) return false;
        var tip = git.FetchBatchIntegrationTip(root, branch, ct)
            ?? throw new IOException($"The integration branch {branch} of {project.Id} could not be fetched.");
        return git.IsAncestor(root, commit, tip);
    }

    public bool? Contains(ProjectRecord project, string tip, string commit)
        => Repository(project) is { } root ? git.TryIsAncestor(root, commit, tip) : null;

    private string? Repository(ProjectRecord project)
        => ProjectRepoResolver.Resolve(project, scanner.GetWatchPaths().FirstOrDefault(entry =>
            string.Equals(entry.Path, project.StorageLocation, StringComparison.OrdinalIgnoreCase)));
}
