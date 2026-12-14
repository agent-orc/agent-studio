namespace AgentStudio.Git;

/// <summary>One file of a two-commit <c>git diff --numstat</c>; a binary file reports null line counts.</summary>
public sealed record GitFileLineChange(string Path, int? Added, int? Removed);

public partial class GitService
{
    /// <inheritdoc cref="GitRepositoryReader.ResolveCommitId"/>
    public string? ResolveCommitId(string repoRoot, string commit)
        => _reader.ResolveCommitId(repoRoot, commit);

    /// <inheritdoc cref="GitRepositoryReader.LineChangesBetween"/>
    public IReadOnlyList<GitFileLineChange>? LineChangesBetween(string repoRoot, string fromSha, string toSha)
        => _reader.LineChangesBetween(repoRoot, fromSha, toSha);

    /// <inheritdoc cref="GitRepositoryReader.ParseNumstat"/>
    internal static IReadOnlyList<GitFileLineChange> ParseNumstat(string output)
        => GitRepositoryReader.ParseNumstat(output);
}
