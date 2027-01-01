using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.Deploy;

/// <summary>
/// The project's deploy knowledge (AGT-5140, owner decision E4): the
/// Release manager's knowledge of how the application deploys, what to watch
/// for, how a deploy is verified and how it rolls back. It lives in the
/// application's repository at <see cref="Path"/> and is shown and edited on
/// the Release manager's page.
/// </summary>
public static class ReleaseKnowledgeFile
{
    /// <summary>Repository-relative path of the knowledge file.</summary>
    public const string Path = ".agents/deploy/RELEASE.md";

    /// <summary>Shown when the project has no knowledge file yet.</summary>
    public const string MissingHint = "No deploy knowledge yet";

    /// <summary>Largest file Studio reads or writes; a larger file is refused, never truncated silently.</summary>
    public const int MaxBytes = 64 * 1024;

    /// <summary>The level-two sections the file is expected to contain, in order.</summary>
    public static readonly IReadOnlyList<string> Sections =
        ["How to deploy", "What to watch for", "How to verify", "How to roll back"];

    /// <summary>A starting point for a new file: the four sections with no content.</summary>
    public static string Template()
        => "# Release\n\n" + string.Join("\n", Sections.Select(section => $"## {section}\n\n"));

    /// <summary>Sections from <see cref="Sections"/> the content has no <c>## </c> heading for.</summary>
    public static IReadOnlyList<string> MissingSections(string content)
    {
        var headings = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Where(line => line.StartsWith("## ", StringComparison.Ordinal))
            .Select(line => line[3..].Trim().TrimEnd('#').Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Sections.Where(section => !headings.Contains(section)).ToArray();
    }

    public static string Digest(string content)
        => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    /// <summary>A refusal for content Studio does not write, or null when the content is acceptable.</summary>
    public static string? Refusal(string? content)
    {
        if (content is null) return "content is required.";
        if (string.IsNullOrWhiteSpace(content)) return "The deploy knowledge file cannot be empty.";
        if (Encoding.UTF8.GetByteCount(content) > MaxBytes)
            return $"The deploy knowledge file is limited to {MaxBytes / 1024} KB.";
        return null;
    }

    /// <summary>
    /// Reads the file from a repository checkout. A missing repository or file
    /// is the absent state; a read failure or an oversized file is an error,
    /// so an unreadable file is never shown as missing knowledge.
    /// </summary>
    public static ReleaseKnowledge Read(string projectId, string? repositoryRoot)
    {
        if (string.IsNullOrWhiteSpace(repositoryRoot) || !Directory.Exists(repositoryRoot))
            return ReleaseKnowledge.Absent(projectId);
        var full = System.IO.Path.Combine(repositoryRoot, Path);
        if (!File.Exists(full)) return ReleaseKnowledge.Absent(projectId);
        try
        {
            var info = new FileInfo(full);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                return ReleaseKnowledge.Absent(projectId) with { Error = "The deploy knowledge file is a link; Studio reads only a regular file." };
            if (info.Length > MaxBytes)
                return ReleaseKnowledge.Absent(projectId) with
                {
                    Exists = true, Error = $"The deploy knowledge file is larger than {MaxBytes / 1024} KB.",
                };
            var content = File.ReadAllText(full);
            return new ReleaseKnowledge(projectId, Path, true, content, Digest(content), MissingSections(content), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ReleaseKnowledge.Absent(projectId) with
            {
                Exists = true, Error = "The deploy knowledge file could not be read: " + ex.Message,
            };
        }
    }
}

/// <summary>
/// The deploy knowledge of one project as the member page and the Release
/// manager's context read it. <see cref="Hint"/> is set when the file is absent.
/// </summary>
public sealed record ReleaseKnowledge(string ProjectId, string Path, bool Exists, string? Content, string? Digest,
    IReadOnlyList<string> MissingSections, string? Hint)
{
    public string? Error { get; init; }
    public string? CommitSha { get; init; }

    public static ReleaseKnowledge Absent(string projectId)
        => new(projectId, ReleaseKnowledgeFile.Path, false, null, null, ReleaseKnowledgeFile.Sections, ReleaseKnowledgeFile.MissingHint);
}

/// <summary>
/// The member page's write. <c>ExpectedDigest</c> is the digest the editor
/// loaded; when given, a file changed since then is refused instead of overwritten.
/// </summary>
public sealed record ReleaseKnowledgeWriteRequest(string? Content, string? ExpectedDigest = null);
