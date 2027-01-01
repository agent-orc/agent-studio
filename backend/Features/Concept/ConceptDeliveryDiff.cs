namespace AgentStudio.Concept;

internal static class ConceptDeliveryDiff
{
    internal static (IReadOnlyList<string>? Paths, string? Base) Read(
        GitService git, string repository, string integrationRef, string resultSha, string? recordedBase,
        string? published = null)
    {
        var branch = git.ResolveIntegrationBranch(repository, TaskIntegrationBranch.Name(integrationRef));
        var runBase = ReviewSubjectStore.IsValidResultSha(recordedBase) ? recordedBase : null;
        // A round-start merge can carry changes from both the Studio lane and origin.
        var paths = git.ChangedPathsAgainstIntegrationLine(repository, branch, resultSha, out var diffBase,
            runBase is null ? null : [runBase], publishedTip: published);

        // On replay the line already contains the result. Inspect the original delivery.
        if (paths is { Count: 0 } && runBase is not null)
            return (git.ChangedPathsAgainstMergeBase(repository, runBase, resultSha), runBase);
        return (paths, diffBase);
    }
}
