using System.Text;
using System.Text.Json;

namespace AgentRunner.WorkContainers;

/// <summary>Packages only declared worker outputs and a staged Git delta inside the work container.</summary>
internal static class WorkContainerResultStaging
{
    internal const int MissingExportExitCode = 76;
    internal static readonly string ExportScript = $$"""
        set -eu -o pipefail
        if [[ -L /work/terminal-export.json || ! -f /work/terminal-export.json ]]; then
            exit {{MissingExportExitCode}}
        fi
        head -c 33554433 /work/terminal-export.json | base64 -w0 | tr '+/' '-_'
        """;

    internal static async Task StageAsync(string work, string role, string sha, CancellationToken ct)
    {
        var repo = Path.Combine(work, "repo");
        var worker = Path.Combine(work, "worker");
        WorkResultPayload payload;
        if (role == "coding")
        {
            var stored = ReadFile(Path.Combine(worker, "result.json"), WorkResultPayload.FileLimit);
            var result = JsonSerializer.Deserialize<DetachedJobResult>(stored, WorkResultPayload.Json);
            var files = new List<WorkResultFile>();
            var remaining = WorkResultPayload.ContentLimit;
            var results = Path.Combine(work, "results");
            if (Directory.Exists(results))
            {
                Collect(DirectoryInfoFor(results), "");
                void Collect(DirectoryInfo directory, string prefix)
                {
                    if (prefix.Length > 240) throw new InvalidDataException("Container result path exceeds its export budget.");
                    foreach (var item in directory.EnumerateFileSystemInfos())
                    {
                        if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            throw new InvalidDataException("Container result contains a link.");
                        var path = prefix + item.Name;
                        if (item is DirectoryInfo child)
                        {
                            Collect(child, path + "/");
                            continue;
                        }
                        if (files.Count == WorkResultPayload.FileCountLimit)
                            throw new InvalidDataException("Container result contains too many files.");
                        var content = ReadFile(item.FullName, Math.Min(remaining, WorkResultPayload.FileLimit));
                        remaining -= content.Length;
                        files.Add(new(path, content));
                    }
                }
            }

            // Stage the final filesystem in a private index. Neither the work
            // command's index nor any commit it made is part of the handoff.
            var index = Path.Combine(work, "export-index-" + Guid.NewGuid().ToString("N"));
            try
            {
                var environment = new Dictionary<string, string?> { ["GIT_INDEX_FILE"] = index };
                async Task<ProcessResult> Git(string[] args, Stream? output = null)
                {
                    var process = await ProcessRunner.RunAsync("git", args, repo, environment: environment,
                        ct: ct, stdoutDestination: output);
                    if (!process.Success) throw new InvalidDataException("Could not stage the container's Git changes.");
                    return process;
                }
                await Git(["read-tree", sha]);
                await Git(["add", "--all", "--", "."]);
                var tree = (await Git(["write-tree"])).StdOut.Trim();
                using var patch = new WorkResultCapture(remaining);
                await Git(["diff", "--cached", "--binary", "--full-index", "--no-ext-diff", "--no-textconv",
                    "--no-renames", "--src-prefix=a/", "--dst-prefix=b/", sha, "--"], patch);
                payload = new(sha, tree, patch.Bytes(), result, null,
                    files.OrderBy(file => file.Path, StringComparer.Ordinal).ToArray());
            }
            finally { File.Delete(index); }
        }
        else if (role == "review")
        {
            var stored = ReadFile(Path.Combine(worker, "review-result.json"), WorkResultPayload.ContentLimit);
            payload = new(sha, null, null, null,
                JsonSerializer.Deserialize<DetachedReviewResult>(stored, WorkResultPayload.Json), []);
        }
        else throw new InvalidDataException("Unknown container result role.");

        var wire = JsonSerializer.Serialize(payload, WorkResultPayload.Json);
        WorkResultPayload.Parse(wire, new("", role, "", "", 0, 0), sha);
        WorkContainerResultSpool.Write(Path.Combine(work, "terminal-export.json"), payload);
    }

    private static DirectoryInfo DirectoryInfoFor(string path)
    {
        var directory = new DirectoryInfo(path);
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Container result directory is a link.");
        return directory;
    }

    private static byte[] ReadFile(string path, int limit)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Container result file is a link.");
        using var stream = File.OpenRead(path);
        if (stream.Length > limit) throw new InvalidDataException("Container result file exceeds its export budget.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Container result file grew during export.");
        return bytes;
    }
}

/// <summary>Drains a subprocess stream while retaining at most the allowed prefix.</summary>
internal sealed class WorkResultCapture(int limit) : MemoryStream
{
    internal const int TransportLimit = ((WorkResultPayload.WireLimit + 2) / 3) * 4;

    private bool _overflow;

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var keep = (int)Math.Min(buffer.Length, limit - Length);
        _overflow |= keep < buffer.Length;
        base.Write(buffer.Span[..keep]);
        return ValueTask.CompletedTask;
    }

    internal byte[] Bytes() => _overflow
        ? throw new InvalidDataException("Container result exceeds its export budget.")
        : ToArray();

    internal string Decode()
    {
        if (_overflow) throw new InvalidDataException("Container result exceeds its export budget.");
        return new UTF8Encoding(false, true).GetString(GetBuffer(), 0, checked((int)Length));
    }

    internal static bool IsTransportText(string value) => value.Length is > 0 and <= TransportLimit
        && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '=');

}
