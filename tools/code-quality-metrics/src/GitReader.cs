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
        var stdout = Checked("ls-tree", "-r", "-z", commit);
        var entries = new List<(string, string)>();
        foreach (var record in NullTerminated(stdout, "ls-tree"))
        {
            // "<mode> <type> <sha>\t<path>". Submodules are commits, not blobs.
            var tab = record.IndexOf('\t');
            if (tab <= 0 || tab == record.Length - 1) throw new InvalidOperationException("Invalid git ls-tree path.");
            var metadata = record[..tab].Split(' ');
            if (metadata.Length != 3 || metadata[2].Length is not (40 or 64))
                throw new InvalidOperationException("Invalid git ls-tree metadata.");
            if (metadata[1] == "blob") entries.Add((record[(tab + 1)..], metadata[2]));
        }
        return entries;
    }

    /// <summary>Reads a path already listed in the commit tree.</summary>
    public string ReadFile(string commit, string path) => Checked("show", $"{commit}:{path}");

    /// <summary>Reads many blobs with a single `git cat-file --batch` process: writes all SHAs to its
    /// stdin on a background task while concurrently draining stdout, so neither pipe can fill up and
    /// deadlock the other.</summary>
    public IReadOnlyDictionary<string, string> ReadBlobsBatch(IEnumerable<string> blobShas)
    {
        var shas = blobShas.Distinct(StringComparer.Ordinal).ToList();
        if (shas.Count == 0) return new Dictionary<string, string>(StringComparer.Ordinal);

        var start = new ProcessStartInfo("git", "cat-file --batch")
        {
            WorkingDirectory = RepositoryRoot,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start");
        var errors = process.StandardError.ReadToEndAsync();
        var writeTask = Task.Run(() =>
        {
            using var stdin = process.StandardInput;
            foreach (var sha in shas) stdin.WriteLine(sha);
        });
        using var output = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(output);
        process.WaitForExit();
        try { writeTask.GetAwaiter().GetResult(); }
        catch (IOException) when (process.ExitCode != 0) { /* Report git's diagnostic below. */ }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git cat-file --batch failed (exit {process.ExitCode}): {errors.GetAwaiter().GetResult()}");
        return ParseBatchOutput(output.GetBuffer().AsSpan(0, (int)output.Length), shas);
    }

    internal static IReadOnlyDictionary<string, string> ParseBatchOutput(ReadOnlySpan<byte> data, IReadOnlyList<string> shas)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var sha in shas)
        {
            var lineEnd = data.IndexOf((byte)'\n');
            if (lineEnd < 0) throw new InvalidOperationException($"Incomplete git cat-file header for {sha}.");
            var header = Encoding.ASCII.GetString(data[..lineEnd]).Split(' ');
            if (header.Length != 3 || header[0] != sha || header[1] != "blob"
                || !int.TryParse(header[2], out var size) || size < 0)
                throw new InvalidOperationException($"Expected git blob {sha}, received {string.Join(' ', header)}.");
            data = data[(lineEnd + 1)..];
            if (size >= data.Length || data[size] != (byte)'\n')
                throw new InvalidOperationException($"Incomplete git blob {sha} ({size} bytes expected).");
            result.Add(sha, Encoding.UTF8.GetString(data[..size]));
            data = data[(size + 1)..];
        }
        if (!data.IsEmpty) throw new InvalidOperationException("Unexpected trailing git cat-file output.");
        return result;
    }

    public string ResolveCommit(string refOrSha)
    {
        var sha = Checked("rev-parse", "--verify", refOrSha).Trim();
        if (sha.Length is not (40 or 64)) throw new InvalidOperationException($"Invalid git revision for {refOrSha}.");
        return sha;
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
        var stdout = Checked("log", tip, $"--until={until}T23:59:59", "-1", "--format=%H");
        var sha = stdout.Trim();
        if (sha.Length == 0) return null;
        if (sha.Length is not (40 or 64)) throw new InvalidOperationException($"Invalid git log commit for {tip}.");
        return sha;
    }

    /// <summary>The author date of <paramref name="commit"/>, used to anchor the history window on
    /// the measured commit's own date rather than the wall-clock time the tool happens to run at.</summary>
    public DateTimeOffset CommitDate(string commit)
    {
        var stdout = Checked("log", "-1", "--format=%aI", commit);
        if (!DateTimeOffset.TryParse(stdout.Trim(), out var date))
            throw new InvalidOperationException($"Invalid git log date for {commit}.");
        return date;
    }

    /// <summary>Commits reachable from <paramref name="tip"/> in the <paramref name="days"/> days
    /// before <paramref name="until"/> (the measured commit's own date, not "now"), without merges,
    /// newest first: hash, ISO date, subject line, and the changed paths.</summary>
    public IReadOnlyList<GitLogEntry> Log(string tip, DateTimeOffset until, int days)
    {
        var since = until.AddDays(-days);
        // An empty NUL field starts each header. A Git path cannot be empty or contain NUL.
        var stdout = Checked("log", tip, "--no-merges", "-z", "--name-only",
            $"--since={since:yyyy-MM-ddTHH:mm:sszzz}", $"--until={until:yyyy-MM-ddTHH:mm:sszzz}",
            "--pretty=tformat:%x00%H%x00%aI%x00%s");
        var fields = NullTerminated(stdout, "log");
        var entries = new List<GitLogEntry>();
        var i = 0;
        while (i < fields.Length)
        {
            if (i + 3 >= fields.Length || fields[i] != "" || fields[i + 1].Length is not (40 or 64)
                || !DateTimeOffset.TryParse(fields[i + 2], out var date))
                throw new InvalidOperationException("Malformed git log header.");
            var sha = fields[i + 1];
            var subject = fields[i + 3];
            i += 4;
            var first = i;
            while (i < fields.Length && fields[i] != "") i++;
            // Git adds one LF between the subject and the first path.
            if (i > first)
            {
                if (!fields[first].StartsWith('\n') || fields[first].Length == 1)
                    throw new InvalidOperationException($"Malformed git log path for {sha}.");
                fields[first] = fields[first][1..];
            }
            entries.Add(new GitLogEntry(sha, date, subject, fields[first..i]));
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

    internal static string[] NullTerminated(string output, string command)
    {
        if (output.Length == 0) return [];
        if (output[^1] != '\0') throw new InvalidOperationException($"Incomplete git {command} output.");
        return output[..^1].Split('\0');
    }

    internal string Checked(params string[] args)
    {
        var (exitCode, stdout, stderr) = Run(args);
        if (exitCode != 0)
            throw new InvalidOperationException($"git {args[0]} failed (exit {exitCode}): {stderr}");
        return stdout;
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
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr.GetAwaiter().GetResult());
    }
}

public sealed record GitLogEntry(string Sha, DateTimeOffset Date, string Subject, IReadOnlyList<string> Files);
