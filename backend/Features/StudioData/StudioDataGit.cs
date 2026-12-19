using System.Diagnostics;
using System.Text;
using AgentStudio.Secrets;

namespace AgentStudio.StudioData;

internal static class StudioDataGit
{
    internal const string RelativeRoot = ".security/studio-data";
    internal const string Branch = "refs/heads/main";
    internal const string OriginBranch = "refs/remotes/origin/main";

    internal static string Root(IConfiguration configuration) =>
        Path.GetFullPath(Path.Combine(SecretStorePaths.WorkspaceRoot(configuration), RelativeRoot));

    internal sealed record Entry(string Path, string Mode, string ObjectId)
    {
        internal bool IsRegularFile => Mode is "100644" or "100755";
    }

    internal static Entry[] List(string root, string sha, params string[] paths) =>
        Run(root, ["ls-tree", "-r", "-t", "-z", sha, "--", .. paths])
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(line =>
            {
                var tab = line.IndexOf('\t');
                var metadata = line[..tab].Split(' ');
                return new Entry(line[(tab + 1)..], metadata[0], metadata[2]);
            }).ToArray();

    internal static string Blob(string root, string objectId) => Run(root, ["cat-file", "blob", objectId]);

    internal static string? Ref(string root, string reference)
    {
        var answer = GitRefFiles.TryResolve(root, reference, out var sha);
        if (answer != GitRefFileAnswer.Unknown) return sha;
        var result = Execute(root, ["rev-parse", "--verify", "--quiet", reference]);
        return result.ExitCode == 1 ? null : Require(result, "rev-parse").Trim();
    }

    internal static string RefUpdate(string reference, string next, string? previous) =>
        $"update {reference} {next} {previous ?? new string('0', next.Length)}\n";

    internal static string Run(string root, string[] arguments, string? input = null,
        string? index = null, StudioDataAuthor? author = null) =>
        Require(Execute(root, arguments, input, index, author), arguments[0]);

    internal static GitProcessResult Execute(string root, string[] arguments, string? input = null,
        string? index = null, StudioDataAuthor? author = null)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null,
        };
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (input is not null) start.StandardInputEncoding = new UTF8Encoding(false);
        if (index is not null) start.Environment["GIT_INDEX_FILE"] = index;
        if (author is not null)
        {
            start.Environment["GIT_AUTHOR_NAME"] = author.Name;
            start.Environment["GIT_AUTHOR_EMAIL"] = author.Email;
            start.Environment["GIT_COMMITTER_NAME"] = StudioDataAuthor.Studio.Name;
            start.Environment["GIT_COMMITTER_EMAIL"] = StudioDataAuthor.Studio.Email;
        }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return GitProcessBoundary.Run(start, input, timeout: GitNetworkProcessRunner.DefaultTimeout);
    }

    private static string Require(GitProcessResult result, string operation) =>
        result.Success ? result.StandardOutput :
            throw new IOException($"Studio data Git {operation} failed: {CredentialRedactor.Redact(result.StandardError.Trim())}");
}
