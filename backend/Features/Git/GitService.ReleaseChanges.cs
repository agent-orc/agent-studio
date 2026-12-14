namespace AgentStudio.Git;

/// <summary>One path of a two-commit diff: <c>A</c>, <c>M</c>, <c>D</c> or <c>R</c> with the old path of a rename.</summary>
public sealed record GitPathChange(string Status, string Path, string? OldPath = null);

public partial class GitService
{
    /// <inheritdoc cref="GitRepositoryReader.ChangedPathsBetween"/>
    public IReadOnlyList<GitPathChange>? ChangedPathsBetween(string repoRoot, string fromSha, string toSha,
        IReadOnlyList<string> pathspecs)
        => _reader.ChangedPathsBetween(repoRoot, fromSha, toSha, pathspecs);

    /// <summary>Parses <c>git diff --name-status -z</c>: a status field, then one path, or two for a rename or copy.</summary>
    internal static IReadOnlyList<GitPathChange> ParseNameStatus(string output)
        => GitRepositoryReader.ParseNameStatus(output);
}
