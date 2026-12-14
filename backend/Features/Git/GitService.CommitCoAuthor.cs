using CommitCoAuthor = AgentStudio.TaskServer.Contracts.CommitCoAuthor;

namespace AgentStudio.Git;

public partial class GitService
{
    /// <inheritdoc cref="GitRepositoryReader.CommitCoAuthorFor"/>
    internal CommitCoAuthor? CommitCoAuthorFor(string repoRoot) => _reader.CommitCoAuthorFor(repoRoot);

    /// <summary>
    /// <paramref name="message"/> with the project's co-author trailer. A null
    /// <paramref name="authorEmail"/> reads the author Git will use in
    /// <paramref name="repoRoot"/>, so a commit already authored by that person
    /// gets no trailer.
    /// </summary>
    internal string WithCommitCoAuthor(
        string repoRoot, string message, string? authorEmail = null,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        if (CommitCoAuthorFor(repoRoot) is not { } coAuthor) return message;
        authorEmail ??= GitAuthorEmail(repoRoot, environment);
        return coAuthor.AppendTo(message, authorEmail);
    }

    /// <summary>
    /// The integration merge message carrying the co-author. Without a setting
    /// the subject stays as the caller gave it, null included, so Git keeps
    /// writing its own default message.
    /// </summary>
    private string? CoAuthoredMergeSubject(string repoRoot, string? mergeSubject, string sourceRef)
    {
        if (CommitCoAuthorFor(repoRoot) is null) return mergeSubject;
        return WithCommitCoAuthor(repoRoot, mergeSubject ?? $"Merge {sourceRef}");
    }

    private string? GitAuthorEmail(string repoRoot, IReadOnlyDictionary<string, string?>? environment)
    {
        var (ident, _, code) = RunGitArgs(repoRoot, ["var", "GIT_AUTHOR_IDENT"], stdin: null, environment);
        if (code != 0) return null;
        var open = ident.IndexOf('<');
        var close = open < 0 ? -1 : ident.IndexOf('>', open + 1);
        return close > open + 1 ? ident[(open + 1)..close].Trim() : null;
    }
}
