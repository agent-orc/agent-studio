using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.CliHosting.RuntimeAssets;

/// <summary>One row of the runtime compatibility artifact catalog (<c>catalog.json</c>).</summary>
public sealed record RuntimeAssetCatalogEntry(string Role, string Release, string Revision, string? Integrity,
    string Archive, string Sha256, string EntryPoint);

/// <summary>The installed release of an SSH gate host that cannot register itself.</summary>
public sealed record RuntimeAssetSshRelease(string Release, string Revision, string? Integrity);

/// <summary>
/// Writes the operator-owned evidence directory that <see cref="RuntimeAssetPublication"/> reads:
/// release archives with the entry point at the archive root, <c>catalog.json</c>, and the
/// SSH gate release records. Deploy tooling runs it from the deployed Studio image
/// (<see cref="Flag"/>), so the writer and the reader share one row shape.
/// </summary>
public static partial class RuntimeAssetCatalog
{
    public const string FileName = "catalog.json";
    public const string SshReleasesFileName = "ssh-releases.json";
    public const string Flag = "--runtime-compatibility-catalog";
    public const string StudioEntryPoint = "OrchestratorApi.dll";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] Roles =
        [RuntimeReaderRoles.Studio, RuntimeReaderRoles.TaskServer, RuntimeReaderRoles.Runner, RuntimeReaderRoles.Gate];

    /// <summary>
    /// Archives one installed release directory and records it in the catalog. A row of the
    /// same role, release and revision is replaced. Without an explicit identity the release
    /// directory's <c>build-manifest.json</c> and <c>RELEASE-SHA</c> supply it, the same files
    /// the running release reports its identity from.
    /// </summary>
    public static async Task<RuntimeAssetCatalogEntry> AddReleaseAsync(string root, string role, string source,
        string? entryPoint = null, string? release = null, string? revision = null, string? integrity = null,
        CancellationToken ct = default)
    {
        RequireRoot(root);
        if (!Roles.Contains(role, StringComparer.Ordinal))
            throw new ArgumentException($"Role must be one of {string.Join(", ", Roles)}.");
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"Release directory '{source}' is missing.");
        var manifest = ReadBuildManifest(source);
        release ??= manifest?.Tag;
        revision ??= ReadReleaseSha(source) ?? manifest?.Commit;
        integrity ??= manifest?.Integrity;
        entryPoint ??= role == RuntimeReaderRoles.Studio ? StudioEntryPoint : null;
        if (string.IsNullOrWhiteSpace(release))
            throw new ArgumentException("Name the release, or install a build-manifest.json with a tag.");
        if (revision is null || revision.Length is < 40 or > 64 || !revision.All(Uri.IsHexDigit))
            throw new ArgumentException("The revision must be the full Git commit of the release.");
        if (string.IsNullOrWhiteSpace(entryPoint) || !IsPlainName(entryPoint))
            throw new ArgumentException("Name the entry point as a plain file name at the release root.");
        if (!File.Exists(Path.Combine(source, entryPoint)))
            throw new FileNotFoundException($"Entry point '{entryPoint}' is not at the root of '{source}'.");

        Directory.CreateDirectory(root);
        var temp = Path.Combine(root, $".{Guid.NewGuid():N}.zip.tmp");
        try
        {
            ZipFile.CreateFromDirectory(source, temp, CompressionLevel.Optimal, includeBaseDirectory: false);
            string sha256;
            await using (var stream = File.OpenRead(temp))
                sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
            var archive = $"{role}-{Unsafe().Replace(release, "-")}-{revision[..12]}-{sha256[..12]}.zip".ToLowerInvariant();
            File.Move(temp, Path.Combine(root, archive), overwrite: true);
            var entry = new RuntimeAssetCatalogEntry(role, release, revision.ToLowerInvariant(),
                string.IsNullOrWhiteSpace(integrity) ? null : integrity, archive, sha256, entryPoint);
            var rows = Read(root).Where(row => !(row.Role == role && row.Release == release
                && string.Equals(row.Revision, entry.Revision, StringComparison.OrdinalIgnoreCase))).Append(entry)
                .OrderBy(row => row.Role, StringComparer.Ordinal).ThenBy(row => row.Release, StringComparer.Ordinal)
                .ToArray();
            await WriteAsync(Path.Combine(root, FileName), rows, ct);
            Prune(root, rows);
            return entry;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Records the installed release of an SSH gate host for the Studio reader cohort.</summary>
    public static async Task<RuntimeAssetSshRelease> RecordSshReleaseAsync(string root, string host, string release,
        string revision, string? integrity = null, CancellationToken ct = default)
    {
        RequireRoot(root);
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(release))
            throw new ArgumentException("Name the SSH host and its installed release.");
        if (revision.Length is < 7 or > 64 || !revision.All(Uri.IsHexDigit))
            throw new ArgumentException("The revision must be the Git commit of the installed gate release.");
        Directory.CreateDirectory(root);
        var records = ReadSshReleases(root);
        var record = new RuntimeAssetSshRelease(release, revision.ToLowerInvariant(),
            string.IsNullOrWhiteSpace(integrity) ? null : integrity);
        records[host] = record;
        await WriteAsync(Path.Combine(root, SshReleasesFileName),
            new SortedDictionary<string, RuntimeAssetSshRelease>(records, StringComparer.Ordinal), ct);
        return record;
    }

    /// <summary>The catalog rows; an absent catalog has none.</summary>
    public static RuntimeAssetCatalogEntry[] Read(string root)
    {
        var path = Path.Combine(root, FileName);
        if (!File.Exists(path)) return [];
        return JsonSerializer.Deserialize<RuntimeAssetCatalogEntry?[]>(File.ReadAllText(path), Json)?
            .OfType<RuntimeAssetCatalogEntry>().ToArray() ?? [];
    }

    /// <summary>SSH gate release records by host; an absent or unreadable file has none.</summary>
    public static Dictionary<string, RuntimeAssetSshRelease> ReadSshReleases(string? root)
    {
        var records = new Dictionary<string, RuntimeAssetSshRelease>(StringComparer.Ordinal);
        if (root is null || !Path.IsPathFullyQualified(root)) return records;
        try
        {
            var path = Path.Combine(root, SshReleasesFileName);
            if (!File.Exists(path)) return records;
            var parsed = JsonSerializer.Deserialize<Dictionary<string, RuntimeAssetSshRelease?>>(
                File.ReadAllText(path), Json);
            foreach (var (host, record) in parsed ?? [])
                if (record is not null) records[host] = record;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Unreadable records leave the gate reader unresolved, which holds publication visibly.
        }
        return records;
    }

    /// <summary>
    /// Command line of the Studio executable:
    /// <c>--runtime-compatibility-catalog add --root DIR --role ROLE --source DIR [--entry-point FILE]
    /// [--release ID] [--revision SHA] [--integrity VALUE]</c>,
    /// <c>--runtime-compatibility-catalog ssh-gate --root DIR --host HOST --release ID --revision SHA [--integrity VALUE]</c>,
    /// or <c>--runtime-compatibility-catalog show --root DIR</c>.
    /// </summary>
    public static bool TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Length < 2 || args[0] != Flag) return false;
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 2; i < args.Length; i += 2)
            {
                if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
                    throw new ArgumentException($"Expected '--name value' at '{args[i]}'.");
                options[args[i][2..]] = args[i + 1];
            }
            string Required(string name) => options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value : throw new ArgumentException($"--{name} is required.");
            string? Optional(string name) => options.GetValueOrDefault(name);
            object written = args[1] switch
            {
                "add" => AddReleaseAsync(Required("root"), Required("role"), Required("source"), Optional("entry-point"),
                    Optional("release"), Optional("revision"), Optional("integrity")).GetAwaiter().GetResult(),
                "ssh-gate" => RecordSshReleaseAsync(Required("root"), Required("host"), Required("release"),
                    Required("revision"), Optional("integrity")).GetAwaiter().GetResult(),
                "show" => new { catalog = Read(Required("root")), sshReleases = ReadSshReleases(Required("root")) },
                _ => throw new ArgumentException($"Unknown action '{args[1]}'. Use add, ssh-gate or show."),
            };
            Console.WriteLine(JsonSerializer.Serialize(written, Json));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException
            or JsonException or InvalidDataException)
        {
            Console.Error.WriteLine($"Runtime compatibility catalog: {ex.Message}");
            exitCode = 2;
        }
        return true;
    }

    private sealed record BuildManifest(string? Tag, string? Commit, string? Integrity, bool Dirty);

    private static BuildManifest? ReadBuildManifest(string source)
    {
        var path = Path.Combine(source, "build-manifest.json");
        if (!File.Exists(path)) return null;
        var manifest = JsonSerializer.Deserialize<BuildManifest>(File.ReadAllText(path), Json);
        // A dirty build reports no revision, so it can never resolve in the catalog.
        return manifest is { Dirty: true } ? manifest with { Commit = null } : manifest;
    }

    private static string? ReadReleaseSha(string source)
    {
        var path = Path.Combine(source, "RELEASE-SHA");
        if (!File.Exists(path)) return null;
        var sha = File.ReadAllText(path).Trim();
        return sha.Length == 40 && sha.All(Uri.IsHexDigit) ? sha : null;
    }

    private static void RequireRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new ArgumentException("Set an absolute runtime compatibility artifact directory.");
    }

    private static bool IsPlainName(string name)
        => name is not ("." or "..") && !name.Contains('/') && !name.Contains('\\') && !name.Contains(':');

    private static async Task WriteAsync<T>(string path, T value, CancellationToken ct)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew))
            {
                await JsonSerializer.SerializeAsync(file, value, Json, ct);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Removes archives that no catalog row names any more.</summary>
    private static void Prune(string root, RuntimeAssetCatalogEntry[] rows)
    {
        var kept = rows.Select(row => row.Archive).ToHashSet(StringComparer.Ordinal);
        foreach (var archive in Directory.EnumerateFiles(root, "*.zip"))
            if (!kept.Contains(Path.GetFileName(archive))) File.Delete(archive);
    }

    [GeneratedRegex("[^A-Za-z0-9._-]+", RegexOptions.CultureInvariant)]
    private static partial Regex Unsafe();
}
