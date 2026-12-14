using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.CliHosting.RuntimeAssets;

public delegate Task<byte[]> RuntimeAssetGit(string[] args, CancellationToken ct);

/// <summary>
/// A fixture that exceeds the verifier's input limits. The same commit can never pass, so this
/// refusal is deterministic and must not wait for the runtime catalog.
/// </summary>
internal sealed class RuntimeAssetFixtureLimitException(string message) : IOException(message);

/// <summary>
/// Collects the runtime asset fixture of a delivery from Git objects.
/// <para>
/// What the deployed readers do with each fixture file (AGT-5045, traced through
/// <see cref="RuntimeAssetProbe"/>):
/// </para>
/// <list type="bullet">
/// <item>Read by content: the project definition (the project reader, the review planner and the
/// review suite inventory), the review policy (ReviewBaseChecks) and the quality policy
/// (QualityAnalysisPolicy). This verifier also reads every referenced script to find the files it
/// names.</item>
/// <item>Checked for existence only: every other referenced file. The project reader hands the
/// prepare script, toolVersions manifests such as <c>global.json</c> and release identity sources
/// to a file-exists callback, and no reader opens a data file that a script names. The review
/// planner reads <c>package.json</c> only for auto-discovery, which the probe refuses because it
/// requires a plan from the project definition.</item>
/// </list>
/// <para>
/// Only read-by-content files count against <see cref="MaxInputBytes"/>. An existence-only file
/// is digested by its Git blob id without reading its bytes and written into the fixture as an
/// empty file, so the receipt still changes with the file and the probe still finds it.
/// </para>
/// </summary>
internal sealed class RuntimeAssetTree(RuntimeAssetGit git)
{
    internal const string Definition = ProjectPreparationPaths.Definition;
    private static readonly Regex PathToken = new(@"[A-Za-z0-9_.@+-]+(?:/[A-Za-z0-9_.@+-]+)*",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int MaxInputs = 256;
    private const int MaxInputBytes = 2 * 1024 * 1024;
    private readonly Dictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _readSizes = new(StringComparer.Ordinal);
    private int _bytesRead;

    internal sealed record FileEntry(string Mode, string Object);
    internal sealed record Input(string Path, string? Digest);
    internal sealed record Change(RuntimeAssetTree Tree, Dictionary<string, FileEntry> Entries,
        string[] FixturePaths, Input[] Inputs, bool CheckProject, bool CheckReview, bool CheckQuality,
        IReadOnlySet<string> ExistenceOnly)
    {
        internal async Task WriteFixtureAsync(string root, CancellationToken ct)
        {
            foreach (var path in FixturePaths)
            {
                var dest = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                await File.WriteAllBytesAsync(dest, ExistenceOnly.Contains(path) ? []
                    : await Tree.ReadAsync(Entries[path], path, ct), ct);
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
        if (fixture.Count > MaxInputs)
            throw new RuntimeAssetFixtureLimitException(
                $"Runtime asset fixture has {fixture.Count} inputs, above the limit of {MaxInputs}.");

        var present = fixture.Order(StringComparer.Ordinal)
            .Select(path => (Path: path, Entry: after.GetValueOrDefault(path))).ToArray();
        var content = new List<(string Path, long Size)>();
        foreach (var (path, entry) in present)
        {
            if (entry is not null && IsReadByContent(path, entry))
                content.Add((path, await SizeAsync(entry, path, ct)));
        }
        var totalBytes = content.Sum(file => file.Size);
        if (totalBytes > MaxInputBytes) throw SizeLimit(totalBytes, MaxInputBytes, content);

        var inputs = new List<Input>();
        var existenceOnly = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, entry) in present)
        {
            string? digest = null;
            if (entry is not null && IsReadByContent(path, entry))
                digest = Convert.ToHexString(SHA256.HashData(await ReadAsync(entry, path, ct)));
            else if (entry is not null)
            {
                RequireRegularFile(entry, path);
                digest = "git-blob:" + entry.Object;
                existenceOnly.Add(path);
            }
            inputs.Add(new(path, digest));
        }
        return new(this, after, inputs.Where(input => input.Digest is not null).Select(input => input.Path).ToArray(),
            inputs.ToArray(), projectChanged, checkReview, qualityChanged, existenceOnly);
    }

    private static bool IsReadByContent(string path, FileEntry entry)
        => path is Definition or RuntimeAssetContracts.ReviewPath or RuntimeAssetContracts.QualityPath
            || IsScript(path, entry);

    private static RuntimeAssetFixtureLimitException SizeLimit(long total, long limit,
        IEnumerable<(string Path, long Size)> files)
        => new($"Runtime asset fixture exceeds the input size limit: the files read by content total {total} bytes, "
            + $"above the limit of {limit} bytes. Largest: "
            + string.Join(", ", files.OrderByDescending(file => file.Size).ThenBy(file => file.Path, StringComparer.Ordinal)
                .Take(3).Select(file => $"{file.Path} ({file.Size} bytes)")) + ".");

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
                // Any token naming a file of the tree is a reference, whatever its
                // extension: a script can invoke ./scripts/helper without one.
                var path = token.Value.StartsWith("./", StringComparison.Ordinal) ? token.Value[2..] : token.Value;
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
                throw new RuntimeAssetFixtureLimitException(
                    $"Project definition has more than {MaxInputs} runtime file references, the input limit.");
            if (IsScript(path, entry)) pending.Enqueue((path, entry));
        }
    }

    private static bool IsScript(string path, FileEntry entry) => path == ".agent-studio/prepare"
        || entry.Mode == "100755"
        || Path.GetExtension(path) is ".sh" or ".ps1" or ".py" or ".mjs" or ".js";

    private async Task<byte[]> ReadAsync(FileEntry entry, string path, CancellationToken ct)
    {
        RequireRegularFile(entry, path);
        if (_blobs.TryGetValue(entry.Object, out var bytes)) return bytes;
        bytes = await git(["cat-file", "blob", entry.Object], ct);
        _bytesRead += bytes.Length;
        _readSizes[path] = bytes.Length;
        // Scripts of the baseline and the candidate are read to find references; both trees share this budget.
        if (bytes.Length > MaxInputBytes)
            throw SizeLimit(bytes.Length, MaxInputBytes, [(path, bytes.Length)]);
        if (_bytesRead > 2 * MaxInputBytes)
            throw SizeLimit(_bytesRead, 2 * MaxInputBytes, _readSizes.Select(file => (file.Key, file.Value)));
        _blobs.Add(entry.Object, bytes);
        return bytes;
    }

    private async Task<long> SizeAsync(FileEntry entry, string path, CancellationToken ct)
    {
        RequireRegularFile(entry, path);
        if (_blobs.TryGetValue(entry.Object, out var bytes)) return bytes.Length;
        return long.TryParse(Decode(await git(["cat-file", "-s", entry.Object], ct)).Trim(),
            NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            ? size : throw new InvalidDataException($"Could not read the size of runtime asset {path}.");
    }

    private static void RequireRegularFile(FileEntry entry, string path)
    {
        if (entry.Mode is not ("100644" or "100755") || path.Split('/').Any(part =>
                part is "" or "." or ".." || part.Contains('\\') || part.Contains(':')))
            throw new InvalidDataException($"Runtime asset {path} must be a regular repository file.");
    }

    private static string Decode(byte[] bytes) => Utf8.GetString(bytes);
}
