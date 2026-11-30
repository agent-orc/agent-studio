using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.CliHosting.RuntimeAssets;

public delegate Task<byte[]> RuntimeAssetGit(string[] args, CancellationToken ct);

internal sealed class RuntimeAssetTree(RuntimeAssetGit git)
{
    internal const string Definition = ProjectPreparationPaths.Definition;
    private static readonly Regex PathToken = new(@"[A-Za-z0-9_.@+-]+(?:/[A-Za-z0-9_.@+-]+)*",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int MaxInputs = 256;
    private const int MaxInputBytes = 2 * 1024 * 1024;
    private readonly Dictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);
    private int _bytesRead;

    internal sealed record FileEntry(string Mode, string Object);
    internal sealed record Input(string Path, string? Digest);
    internal sealed record Change(RuntimeAssetTree Tree, Dictionary<string, FileEntry> Entries,
        string[] FixturePaths, Input[] Inputs, bool CheckProject, bool CheckReview, bool CheckQuality)
    {
        internal async Task WriteFixtureAsync(string root, CancellationToken ct)
        {
            foreach (var path in FixturePaths)
            {
                var dest = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                await File.WriteAllBytesAsync(dest, await Tree.ReadAsync(Entries[path], path, ct), ct);
            }
        }
    }

    internal async Task<Change?> FindChangeAsync(string? baseline, string candidate, CancellationToken ct)
    {
        var changed = baseline is null ? null
            : Decode(await git(["diff", "--no-renames", "--name-only", "-r", "-z",
                "--no-ext-diff", baseline, candidate, "--"], ct)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (changed is { Length: 0 }) return null;

        var after = await TreeAsync(candidate, ct);
        changed ??= after.Keys.ToArray();
        var before = baseline is null ? new Dictionary<string, FileEntry>(StringComparer.Ordinal)
            : await TreeAsync(baseline, ct);
        var afterReferences = await ReferencesAsync(after, ct);
        var beforeReferences = await ReferencesAsync(before, ct);
        var projectChanged = changed.Any(path => path == Definition
            || beforeReferences.Contains(path) || afterReferences.Contains(path));
        var reviewChanged = changed.Contains(RuntimeAssetContracts.ReviewPath, StringComparer.Ordinal);
        var qualityChanged = changed.Contains(RuntimeAssetContracts.QualityPath, StringComparer.Ordinal);
        if (!projectChanged && !reviewChanged && !qualityChanged) return null;

        // A project change can alter suite bindings for an otherwise unchanged review policy.
        var checkReview = reviewChanged || projectChanged && after.ContainsKey(RuntimeAssetContracts.ReviewPath);
        var fixture = new HashSet<string>(StringComparer.Ordinal);
        if (projectChanged || checkReview)
        {
            fixture.Add(Definition);
            fixture.UnionWith(afterReferences);
            fixture.UnionWith(beforeReferences);
        }
        if (checkReview) fixture.Add(RuntimeAssetContracts.ReviewPath);
        if (qualityChanged) fixture.Add(RuntimeAssetContracts.QualityPath);
        if (fixture.Count > MaxInputs) throw new InvalidDataException("Runtime asset fixture has too many inputs.");

        var inputs = new List<Input>();
        var totalBytes = 0;
        foreach (var path in fixture.Order(StringComparer.Ordinal))
        {
            string? digest = null;
            if (after.TryGetValue(path, out var entry))
            {
                var bytes = await ReadAsync(entry, path, ct);
                totalBytes += bytes.Length;
                if (totalBytes > MaxInputBytes)
                    throw new InvalidDataException("Runtime asset fixture exceeds the input size limit.");
                digest = Convert.ToHexString(SHA256.HashData(bytes));
            }
            inputs.Add(new(path, digest));
        }
        return new(this, after, inputs.Where(input => input.Digest is not null).Select(input => input.Path).ToArray(),
            inputs.ToArray(), projectChanged, checkReview, qualityChanged);
    }

    private async Task<Dictionary<string, FileEntry>> TreeAsync(string revision, CancellationToken ct)
    {
        var tree = Decode(await git(["ls-tree", "-r", "-z", revision, "--"], ct));
        var entries = new Dictionary<string, FileEntry>(StringComparer.Ordinal);
        foreach (var line in tree.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t');
            var fields = line[..tab].Split(' ');
            entries.Add(line[(tab + 1)..], new(fields[0], fields[2]));
        }
        return entries;
    }

    private async Task<HashSet<string>> ReferencesAsync(Dictionary<string, FileEntry> tree, CancellationToken ct)
    {
        var references = new HashSet<string>(StringComparer.Ordinal);
        if (!tree.TryGetValue(Definition, out var definition)) return references;
        var pending = new Queue<(string Path, FileEntry Entry)>();
        pending.Enqueue((Definition, definition));
        var yaml = Decode(await ReadAsync(definition, Definition, ct));
        _ = ProjectDefinitionReader.Parse(yaml, path =>
        {
            path = path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;
            Add(path);
            return tree.ContainsKey(path);
        });
        while (pending.TryDequeue(out var item))
        {
            var text = Decode(await ReadAsync(item.Entry, item.Path, ct));
            foreach (Match token in PathToken.Matches(text))
            {
                var path = token.Value.StartsWith("./", StringComparison.Ordinal) ? token.Value[2..] : token.Value;
                if (!IsReference(path)) continue;
                Add(path);
                if (item.Path != Definition && item.Path.LastIndexOf('/') is >= 0 and var slash)
                    Add(item.Path[..(slash + 1)] + path);
            }
        }
        return references;

        void Add(string path)
        {
            if (path == Definition || !tree.TryGetValue(path, out var entry) || !references.Add(path)) return;
            if (references.Count > MaxInputs)
                throw new InvalidDataException("Project definition has too many runtime file references.");
            if (IsScript(path)) pending.Enqueue((path, entry));
        }
    }

    private static bool IsScript(string path) => path == ".agent-studio/prepare"
        || Path.GetExtension(path) is ".sh" or ".ps1" or ".py" or ".mjs" or ".js";
    private static bool IsReference(string path) => IsScript(path) || path.StartsWith('.')
        || Path.GetExtension(path) is ".json" or ".yaml" or ".yml" or ".toml" or ".xml" or ".txt"
            or ".csproj" or ".sln";

    private async Task<byte[]> ReadAsync(FileEntry entry, string path, CancellationToken ct)
    {
        if (entry.Mode is not ("100644" or "100755") || path.Split('/').Any(part =>
                part is "" or "." or ".." || part.Contains('\\') || part.Contains(':')))
            throw new InvalidDataException($"Runtime asset {path} must be a regular repository file.");
        if (_blobs.TryGetValue(entry.Object, out var bytes)) return bytes;
        bytes = await git(["cat-file", "blob", entry.Object], ct);
        _bytesRead += bytes.Length;
        if (bytes.Length > MaxInputBytes || _bytesRead > 2 * MaxInputBytes)
            throw new InvalidDataException($"Runtime asset byte budget exceeded at {path}.");
        _blobs.Add(entry.Object, bytes);
        return bytes;
    }

    private static string Decode(byte[] bytes) => Utf8.GetString(bytes);
}
