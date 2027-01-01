using System.Text.RegularExpressions;

namespace AgentRunner;

/// <summary>Places task attachments in the worktree before the CLI starts.</summary>
internal static class TaskAttachmentMaterializer
{
    private static readonly Regex Reference = new(
        @"(?<![A-Za-z0-9._/-])attachments/(?<name>[A-Za-z0-9][A-Za-z0-9._-]{0,254})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal sealed record Delivery(IReadOnlyList<string> Paths, int Brief, int FollowUp, int Framing);

    private static IEnumerable<string> Names(string? prompt) =>
        Reference.Matches(prompt ?? string.Empty)
            .Select(match => match.Groups["name"].Value.TrimEnd('.'))
            .Where(name => name is not ("" or "." or ".."));

    internal static async Task<Delivery> MaterializeAsync(
        TaskServerClient client, string taskKey, string? brief, string? followUp, string? framing,
        string workspacePath, long maxBytes, CancellationToken ct, Action<string, string>? onUnavailable = null)
    {
        var delivered = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var fromBrief = await DeliverAsync(brief);
        var fromFollowUp = await DeliverAsync(followUp);
        var fromFraming = await DeliverAsync(framing);
        return new Delivery(delivered, fromBrief, fromFollowUp, fromFraming);

        async Task<int> DeliverAsync(string? prompt)
        {
            var before = delivered.Count;
            foreach (var name in Names(prompt))
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add(name)) continue;
                byte[] bytes;
                try
                {
                    bytes = await client.ReadTaskAttachmentAsync(taskKey, name, maxBytes, ct);
                }
                catch (TaskServerException ex) when (ex.StatusCode == 404)
                {
                    onUnavailable?.Invoke(name, "404");
                    continue;
                }

                var reason = await PlaceAsync(workspacePath, name, bytes, ct);
                if (reason is null)
                    delivered.Add(Path.Combine(workspacePath, "attachments", name));
                else
                    onUnavailable?.Invoke(name, reason);
            }
            return delivered.Count - before;
        }
    }

    private static async Task<string?> PlaceAsync(
        string workspacePath, string name, byte[] bytes, CancellationToken ct)
    {
        var folder = Path.Combine(workspacePath, "attachments");
        var destination = Path.Combine(folder, name);
        if (new DirectoryInfo(folder).LinkTarget is not null || new FileInfo(destination).LinkTarget is not null)
            return "symbolic link";

        var relative = $"attachments/{name}";
        var git = RunnerGitDeadlines.FromEnvironment();
        // Match the checkout's case rules even if a tracked file has been deleted from disk.
        var ignoreCase = await git.RunAsync(
            ["config", "--bool", "--default", "false", "core.ignoreCase"], workspacePath, ct);
        if (!ignoreCase.Success) throw new IOException($"Cannot read core.ignoreCase: {ignoreCase.StdErr}");
        var pathspec = bool.Parse(ignoreCase.StdOut) ? ":(icase,literal)" : ":(literal)";
        var tracked = await git.RunAsync(["ls-files", "--cached", "--", pathspec + relative], workspacePath, ct);
        if (!tracked.Success) throw new IOException($"Cannot check tracked attachments: {tracked.StdErr}");
        if (tracked.StdOut.Length > 0) return "tracked by Git";

        await ExcludeFromGitAsync(workspacePath, relative, ct);
        // A worktree .gitignore can override info/exclude.
        var ignored = await git.RunAsync(["check-ignore", "-q", "--", relative], workspacePath, ct);
        if (!ignored.Success)
            throw new IOException($"Git could not exclude {relative}: {ignored.StdErr}");

        Directory.CreateDirectory(folder);
        var current = new FileInfo(destination);
        if (current.Exists && current.Length == bytes.Length
            && (await File.ReadAllBytesAsync(destination, ct)).AsSpan().SequenceEqual(bytes))
            return null;

        // Keep partial downloads outside the worktree, including on cancellation.
        var temporary = Path.Combine(GitWorkspace.SharedGitDirectory(workspacePath), Path.GetRandomFileName());
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
            return null;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static async Task ExcludeFromGitAsync(string workspacePath, string relativePath, CancellationToken ct)
    {
        var gitDirectory = GitWorkspace.SharedGitDirectory(workspacePath);
        var exclude = Path.Combine(gitDirectory, "info", "exclude");
        var gate = await GitWorkspace.EnterGitDirectoryAsync(gitDirectory, RunnerGitDeadlines.FromEnvironment(), ct);
        try
        {
            if (!Directory.Exists(gitDirectory))
                throw new DirectoryNotFoundException($"Git directory '{gitDirectory}' was not found.");
            Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
            var line = "/" + relativePath + "\n";
            var existing = File.Exists(exclude) ? await File.ReadAllTextAsync(exclude, ct) : string.Empty;
            if (!existing.Split('\n').Contains(line.TrimEnd('\n'), StringComparer.Ordinal))
                await File.AppendAllTextAsync(exclude, "\n" + line, ct);
        }
        finally
        {
            gate.Release();
        }
    }
}
