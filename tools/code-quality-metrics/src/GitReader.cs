using System.Diagnostics;
using System.Text;

namespace AgentStudio.CodeQualityMetrics;

/// <summary>Reads repository content through git plumbing, never through a checkout
/// of the measured commit (AGT-5781 item 1). Every read names the commit explicitly.</summary>
public sealed class GitReader(string repositoryRoot)
{
    public string RepositoryRoot { get; } = repositoryRoot;

    /// <summary>One entry per blob tracked at <paramref name="commit"/>: repo-relative path.</summary>
    public IReadOnlyList<string> ListFiles(string commit) => ListTree(commit).Select(e => e.Path).ToList();

    /// <summary>Path and blob SHA of every file tracked at <paramref name="commit"/>, so content for
    /// thousands of files can be fetched with one <see cref="ReadBlobsBatch"/> call instead of one
    /// `git show` process per file.</summary>
    public IReadOnlyList<(string Path, string BlobSha)> ListTree(string commit)
    {
        var (exitCode, stdout, _) = Run("ls-tree", "-r", "-z", commit);
        if (exitCode != 0) throw new InvalidOperationException($"git ls-tree failed for {commit}");
        var entries = new List<(string, string)>();
        foreach (var record in stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // "<mode> <type> <sha>\t<path>"
            var tab = record.IndexOf('\t');
            if (tab < 0) continue;
            var metadata = record[..tab].Split(' ');
            if (metadata.Length < 3) continue;
            entries.Add((record[(tab + 1)..], metadata[2]));
        }
        return entries;
    }

    /// <summary>The blob content of <paramref name="path"/> at <paramref name="commit"/>, or null if absent.
    /// Reading many files at once should use <see cref="ReadBlobsBatch"/> instead: one process per file
    /// does not scale to a repository with thousands of tracked files.</summary>
    public string? ReadFile(string commit, string path)
    {
        var (exitCode, stdout, _) = Run("show", $"{commit}:{path}");
        return exitCode == 0 ? stdout : null;
    }

    /// <summary>Reads many blobs with a single `git cat-file --batch` process: writes all SHAs to its
    /// stdin on a background task while concurrently draining stdout, so neither pipe can fill up and
    /// deadlock the other.</summary>
    public IReadOnlyDictionary<string, string> ReadBlobsBatch(IEnumerable<string> blobShas)
    {
        var shas = blobShas.Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (shas.Count == 0) return result;

        var start = new ProcessStartInfo("git", "cat-file --batch")
        {
            WorkingDirectory = RepositoryRoot,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start");
        var writeTask = Task.Run(() =>
        {
            using var stdin = process.StandardInput;
            foreach (var sha in shas) stdin.WriteLine(sha);
        });
        using var output = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(output);
        writeTask.Wait();
        process.WaitForExit();
        ParseBatchOutput(output.ToArray(), result);
        return result;
    }

    private static void ParseBatchOutput(byte[] data, Dictionary<string, string> result)
    {
        var i = 0;
        while (i < data.Length)
        {
            var lineEnd = Array.IndexOf(data, (byte)'\n', i);
            if (lineEnd < 0) break;
            var header = Encoding.ASCII.GetString(data, i, lineEnd - i).Split(' ');
            i = lineEnd + 1;
            if (header.Length < 2) break;
            if (header[1] == "missing") continue; // No content line follows for a missing object.
            if (header.Length < 3 || !int.TryParse(header[2], out var size)) break;
            result[header[0]] = Encoding.UTF8.GetString(data, i, size);
            i += size + 1; // Skip the single newline git appends after the object content.
        }
    }

    public string ResolveCommit(string refOrSha)
    {
        var (exitCode, stdout, stderr) = Run("rev-parse", refOrSha);
        if (exitCode != 0) throw new InvalidOperationException($"git rev-parse {refOrSha} failed: {stderr}");
        return stdout.Trim();
    }

    public bool CommitExists(string commit)
    {
        var (exitCode, _, _) = Run("cat-file", "-e", commit);
        return exitCode == 0;
    }

    /// <summary>The newest commit reachable from <paramref name="tip"/> at or before <paramref name="date"/>
    /// (used to backfill an older trend bucket, item 9), or null when history does not reach that far.</summary>
    public string? CommitBeforeOrAt(string tip, DateOnly date)
    {
        var until = date.ToString("yyyy-MM-dd");
        var (exitCode, stdout, _) = Run("log", tip, $"--until={until}T23:59:59", "-1", "--format=%H");
        if (exitCode != 0) return null;
        var sha = stdout.Trim();
        return sha.Length == 0 ? null : sha;
    }

    /// <summary>The author date of <paramref name="commit"/>, used to anchor the history window on
    /// the measured commit's own date rather than the wall-clock time the tool happens to run at.</summary>
    public DateTimeOffset CommitDate(string commit)
    {
        var (exitCode, stdout, stderr) = Run("log", "-1", "--format=%aI", commit);
        if (exitCode != 0) throw new InvalidOperationException($"git log -1 {commit} failed: {stderr}");
        return DateTimeOffset.Parse(stdout.Trim());
    }

    /// <summary>Commits reachable from <paramref name="tip"/> in the <paramref name="days"/> days
    /// before <paramref name="until"/> (the measured commit's own date, not "now"), without merges,
    /// newest first: hash, ISO date, subject line, and the changed paths.</summary>
    public IReadOnlyList<GitLogEntry> Log(string tip, DateTimeOffset until, int days)
    {
        const string recordSeparator = "\u001e";
        const string fieldSeparator = "\u001f";
        var format = $"{recordSeparator}%H{fieldSeparator}%aI{fieldSeparator}%s";
        var since = until.AddDays(-days);
        var (exitCode, stdout, _) = Run("log", tip, "--no-merges",
            $"--since={since:yyyy-MM-ddTHH:mm:sszzz}", $"--until={until:yyyy-MM-ddTHH:mm:sszzz}",
            $"--pretty=format:{format}", "--name-only");
        if (exitCode != 0) return [];
        var entries = new List<GitLogEntry>();
        foreach (var record in stdout.Split(recordSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = record.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) continue;
            var header = lines[0].Split(fieldSeparator);
            if (header.Length < 3) continue;
            var files = lines.Skip(1).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
            entries.Add(new GitLogEntry(header[0], DateTimeOffset.Parse(header[1]), header[2], files));
        }
        return entries;
    }

    /// <summary>New-side hunk ranges. Deletions have no executable lines in the measured tree.</summary>
    public Dictionary<string, List<(int Start, int End)>> ChangedLines(string baseCommit, string commit)
    {
        var (exit, output, _) = Run("-c", "core.quotePath=false", "diff", "--no-renames", "--no-color",
            "--no-ext-diff", "--no-textconv", "--unified=0", baseCommit, commit, "--");
        if (exit != 0) throw new InvalidOperationException($"git diff failed for {baseCommit} and {commit}.");
        var ranges = new Dictionary<string, List<(int, int)>>(StringComparer.Ordinal);
        string? path = null;
        foreach (var line in output.Split('\n'))
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal)) path = null;
            else if (line.StartsWith("+++ b/", StringComparison.Ordinal)) path = line[6..].TrimEnd('\t');
            else if (path is not null && line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                var range = line.Split(' ', 4)[2][1..].Split(',');
                var start = int.Parse(range[0], System.Globalization.CultureInfo.InvariantCulture);
                var count = range.Length == 1 ? 1 : int.Parse(range[1], System.Globalization.CultureInfo.InvariantCulture);
                if (count == 0) continue;
                if (!ranges.TryGetValue(path, out var changes)) ranges[path] = changes = [];
                changes.Add((start, start + count));
            }
        }
        return ranges;
    }

    private (int ExitCode, string StdOut, string StdErr) Run(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = RepositoryRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr);
    }
}

public sealed record GitLogEntry(string Sha, DateTimeOffset Date, string Subject, IReadOnlyList<string> Files);
