namespace AgentStudio.Git;

/// <summary>One commit of a path-history log and the paths it changed.</summary>
public sealed record PathChangeCommit(string Sha, DateTime AtUtc, IReadOnlyList<string> Paths);

/// <summary>
/// The product version a commit carries (AGT-4785): the <c>VERSION</c> file at
/// the commit and the nearest <c>v*</c> tag it contains, with the commit count
/// after that tag. Null fields mean the repository has no such fact.
/// </summary>
public sealed record ProductVersionFacts(string? Version, string? Tag, int? CommitsAfterTag);

public sealed partial class GitService
{
    /// <inheritdoc cref="GitRepositoryReader.ListPathChanges"/>
    public IReadOnlyList<PathChangeCommit>? ListPathChanges(string repoRoot, string tip, string? exclusiveBase)
        => _reader.ListPathChanges(repoRoot, tip, exclusiveBase);

    /// <inheritdoc cref="GitRepositoryReader.ReadProductVersion"/>
    public ProductVersionFacts? ReadProductVersion(string repoRoot, string sha)
        => _reader.ReadProductVersion(repoRoot, sha);
}
