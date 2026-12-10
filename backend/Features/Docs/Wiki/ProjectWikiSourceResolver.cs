namespace AgentStudio.Docs.Wiki;

/// <summary>
/// Selects the one repository view used by every Wiki-backed read surface.
/// Checkout mode reads the registered project checkout. A configured
/// <c>wikiSourceBranch</c> reads the immutable Git snapshot materialized by
/// <see cref="GitService"/>. Keeping this policy outside individual readers
/// prevents catalogue discovery and page serving from choosing different roots.
///
/// <para>When hosted publication has promoted a revision for the project, that
/// PUBLISHED COMMIT wins over a live resolution of the same ref. Resolving the
/// ref per reader would let a fetch that moves <c>origin/develop</c> mid-request
/// serve the tree from one commit and the history or Pulse projection from the
/// next one. Pinning every surface to the promoted commit is what makes the
/// published tree single-valued; the promotion itself is the only place the
/// commit changes.</para>
/// </summary>
internal static class ProjectWikiSourceResolver
{
    public static ProjectRecord? ResolveProject(
        string projectName,
        TaskScannerService scanner,
        ProjectRegistry registry)
    {
        var entry = scanner.GetWatchPaths().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, projectName, StringComparison.OrdinalIgnoreCase));
        if (entry != null && registry.FindByStorageLocation(entry.Path) is { } registered)
            return registered;
        return registry.FindByIdOrDisplayName(projectName)
            ?? registry.FindByShortCode(projectName);
    }

    public static WikiSourceContext? Resolve(
        string projectName,
        TaskScannerService scanner,
        ProjectRegistry registry,
        GitService? git,
        WikiPublicationService? publication = null,
        bool materializeSnapshot = true)
    {
        var project = ResolveProject(projectName, scanner, registry);
        var checkout = ProjectRepoResolver.ResolveForProject(projectName, scanner, registry);
        if (checkout == null && project != null)
        {
            var entry = scanner.GetWatchPaths().FirstOrDefault(candidate =>
                string.Equals(
                    registry.FindByStorageLocation(candidate.Path)?.Id,
                    project.Id,
                    StringComparison.OrdinalIgnoreCase));
            checkout = ProjectRepoResolver.Resolve(project, entry);
        }
        if (checkout == null) return null;

        var configured = project?.WikiSourceBranch;
        var repoRoot = git?.ResolveRepoRootForProject(projectName) ?? checkout;
        if (string.IsNullOrWhiteSpace(configured))
        {
            // AGT-3793: only the branch name and the HEAD commit, both read
            // from the ref files. A full working-tree status here cost four
            // Git processes on every Wiki fill and every Dossier list.
            var branch = git?.ReadBranchAt(repoRoot);
            var sha = git?.GetHeadShaCached(repoRoot);
            return new WikiSourceContext(checkout, new WikiSourceInfo(
                "checkout",
                string.IsNullOrWhiteSpace(branch) ? "checkout" : branch,
                sha,
                ShortSha(sha),
                true,
                null));
        }

        if (publication?.GetPublished(project) is { } published
            && string.Equals(published.SourceRef, configured, StringComparison.Ordinal)
            && Directory.Exists(Path.Combine(published.SnapshotRoot, "docs")))
        {
            return new WikiSourceContext(published.SnapshotRoot, new WikiSourceInfo(
                "branch",
                configured,
                published.Sha,
                published.ShortSha,
                false,
                null));
        }

        if (!materializeSnapshot) return null;

        if (git == null)
        {
            return new WikiSourceContext(
                UnavailableRoot(),
                new WikiSourceInfo(
                    "branch",
                    configured,
                    null,
                    null,
                    false,
                    "Git service is unavailable."));
        }

        var snapshot = git.GetWikiBranchSnapshotCached(repoRoot, configured);
        var snapshotRoot = string.IsNullOrWhiteSpace(snapshot.RootPath)
            ? UnavailableRoot()
            : snapshot.RootPath;
        return new WikiSourceContext(snapshotRoot, new WikiSourceInfo(
            "branch",
            configured,
            snapshot.Sha,
            snapshot.ShortSha,
            false,
            snapshot.Error));
    }

    private static string UnavailableRoot() =>
        Path.Combine(Path.GetTempPath(), "agent-studio", "wiki-unavailable");

    private static string? ShortSha(string? sha) =>
        string.IsNullOrWhiteSpace(sha) ? null : sha[..Math.Min(8, sha.Length)];
}
