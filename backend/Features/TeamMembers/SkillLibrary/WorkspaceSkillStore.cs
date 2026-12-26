using System.Text;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

/// <summary>The stored facts of one workspace skill version.</summary>
public sealed record WorkspaceSkillManifest(int SchemaVersion, string WorkspaceId, string Id, string Version,
    string Digest, IReadOnlyList<string> Files, DateTimeOffset CreatedAtUtc, string CreatedBy);

/// <summary>The retirement marker of a workspace skill version.</summary>
public sealed record WorkspaceSkillRetirement(DateTimeOffset RetiredAtUtc, string RetiredBy);

/// <summary>The answer of an upload: the library row, the manifest digest and whether it was stored now.</summary>
public sealed record WorkspaceSkillUploadResponse(SkillLibraryEntry Skill, string Digest, bool Created);

/// <summary>
/// AGT-5259: workspace skill packages under
/// <c>&lt;TaskRepository&gt;/.metadata/workspace-skills/&lt;workspaceId&gt;/&lt;namespace&gt;/&lt;name&gt;/&lt;version&gt;/</c>.
/// A version is immutable: its files sit in <c>package/</c> beside <c>manifest.json</c>, and
/// retirement only adds <c>retired.json</c>, so receipts keep resolving its bytes. A version is
/// staged in a sibling folder and moved into place in one step, so a half-written version is never read.
/// </summary>
public sealed class WorkspaceSkillStore
{
    internal const string FolderName = "workspace-skills";
    private const string PackageFolder = "package";
    private const string ManifestFile = "manifest.json";
    private const string RetiredFile = "retired.json";
    private const string StagingPrefix = ".staging-";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _root;
    private readonly ProjectRegistry? _projects;
    private readonly TimeProvider _clock;
    private readonly Func<IReadOnlyList<InstalledSkillPackage>> _product;
    private readonly StudioDecisionStore? _decisions;
    private IReadOnlyList<InstalledSkillPackage>? _retained;
    private readonly object _gate = new();

    public WorkspaceSkillStore(IConfiguration configuration, ProjectRegistry projects, TimeProvider clock, StudioDecisionStore decisions)
        : this(Root(configuration), clock, projects,
            decisions: string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null : decisions)
    {
    }

    internal WorkspaceSkillStore(string root, TimeProvider clock, ProjectRegistry? projects = null,
        Func<IReadOnlyList<InstalledSkillPackage>>? product = null, StudioDecisionStore? decisions = null)
    {
        _root = root;
        _projects = projects;
        _clock = clock;
        _product = product ?? RunSkillSelector.InstalledPackages;
        _decisions = decisions;
    }

    private static string Root(IConfiguration configuration) =>
        configuration["TaskRepository"] is { } repository && !string.IsNullOrWhiteSpace(repository)
            ? Path.Combine(RegistryPaths.MetadataDir(repository), FolderName)
            : LocalStateRoot.Combine("agent-taskboard", FolderName);

    // A single installation baseline covers workspaces that have not yet made a run.
    internal void InitializeReleases()
    {
        _retained = _decisions?.DiscoverSkills(_product(), () => Directory.Exists(_root)
            ? Directory.EnumerateDirectories(_root).Select(Path.GetFileName).OfType<string>()
                .SelectMany(workspace => Available(workspace).Select(package => (workspace, package)))
            : []);
        if (_retained is null) return;
        foreach (var package in _retained.Where(package => package.ReleaseStatus == "candidate"))
            Retain(package);
    }

    private IEnumerable<InstalledSkillPackage> Available(string workspaceId) =>
        Versions(workspaceId).Where(version => version.Retirement is null).Select(version => version.Package);

    private IReadOnlyList<InstalledSkillPackage> Packages(string workspaceId)
    {
        if (_decisions is null)
            return [.. _product().Select(package => package with { ReleaseStatus = "released" }),
                .. Available(workspaceId).Select(package => package with { ReleaseStatus = "candidate" })];
        var retained = _retained ?? throw new InvalidOperationException("The skill release catalogue has not been initialized.");
        return _decisions.ReleasePackages(workspaceId, [.. retained, .. Available(workspaceId)]);
    }

    internal InstalledSkillPackage? Version(string workspaceId, string skillId, string version)
    {
        if (!RoleSkillValidator.IsId(skillId) || !RoleSkillValidator.IsVersion(version)) return null;
        return Packages(workspaceId).FirstOrDefault(package => package.Error is null && package.Sidecar?.Id == skillId
            && package.Sidecar.Version == version);
    }

    internal IReadOnlyList<InstalledSkillPackage> Library(string workspaceId) =>
        SkillReleases.Catalogue(Packages(workspaceId), library: true);

    /// <summary>The product packages followed by the workspace's active packages: the catalogue of its runs.</summary>
    internal IReadOnlyList<InstalledSkillPackage> Catalogue(string workspaceId) =>
        SkillReleases.Catalogue(Packages(workspaceId), library: false);

    /// <summary>
    /// The catalogue of a card run: that of the workspace that owns the card's project, or the
    /// product catalogue under the installation defaults when the project is not registered.
    /// </summary>
    internal IReadOnlyList<InstalledSkillPackage> Catalogue(TaskInfo task)
    {
        var project = _projects?.FindByStorageLocation(task.WatchPath) ?? _projects?.FindByIdOrDisplayName(task.ProjectName);
        return project is null
            ? SkillReleases.Catalogue(_retained ?? _product(), library: false)
            : Catalogue(project.WorkspaceId);
    }

    /// <summary>The highest non-retired version of each workspace skill id.</summary>
    internal IReadOnlyList<InstalledSkillPackage> Active(string workspaceId) =>
        Versions(workspaceId).Where(version => version.Retirement is null)
            .GroupBy(version => version.Manifest.Id, StringComparer.Ordinal)
            .Select(group => group.Aggregate((best, next) =>
                SkillVersionRange.CompareVersions(next.Manifest.Version, best.Manifest.Version) > 0 ? next : best).Package)
            .OrderBy(package => package.Sidecar?.Id, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Stores a checked upload. The same id and version with the same bytes answers the stored
    /// version unchanged; different bytes, or a retired version, answer 409 <c>skill-version-exists</c>.
    /// </summary>
    internal (WorkspaceSkillUploadResponse? Response, WorkspaceSkillRefusal? Refusal) Add(string workspaceId,
        WorkspaceSkillUploadRequest request, string actor)
    {
        RequireSegment(workspaceId);
        lock (_gate)
        {
            var product = _product();
            var active = Active(workspaceId);
            var (candidate, refusal) = WorkspaceSkillUpload.Check(request, product, active);
            if (candidate is null) return (null, refusal);
            var sidecar = candidate.Sidecar;
            var folder = VersionFolder(workspaceId, sidecar.Id, sidecar.Version);
            if (ReadVersion(folder) is { } stored)
                return stored.Manifest.Digest != candidate.Digest || stored.Retirement is not null
                    ? (null, new(409, WorkspaceSkillUpload.VersionExists, stored.Retirement is null
                        ? $"{sidecar.Id} {sidecar.Version} is stored with other content. Publish a new version."
                        : $"{sidecar.Id} {sidecar.Version} is retired. Publish a new version."))
                    : (new(UploadEntry(workspaceId, stored.Package), stored.Manifest.Digest, false), null);

            var package = Load(folder, candidate.Files.ToDictionary(pair => pair.Key,
                pair => Encoding.UTF8.GetString(pair.Value), StringComparer.Ordinal));
            var merged = SkillCatalogue.Merge(product,
                [.. active.Where(other => other.Sidecar?.Id != sidecar.Id), package]);
            if (merged.Single(entry => ReferenceEquals(entry.Sidecar, package.Sidecar)).Error is { } error)
                return (null, new(400, error.Split(':')[0], error));

            var manifest = new WorkspaceSkillManifest(1, workspaceId, sidecar.Id, sidecar.Version, candidate.Digest,
                candidate.Files.Keys.Order(StringComparer.Ordinal).ToArray(), _clock.GetUtcNow(), actor);
            Write(folder, candidate.Files, manifest);
            Retain(package);
            return (new(SkillLibrary.Entry(package with { ReleaseStatus = "candidate" }), candidate.Digest, true), null);
        }
    }

    private SkillLibraryEntry UploadEntry(string workspaceId, InstalledSkillPackage package)
    {
        Retain(package);
        return SkillLibrary.Entry(Version(workspaceId, package.Sidecar!.Id, package.Sidecar.Version)
            ?? package with { ReleaseStatus = "candidate" });
    }

    private void Retain(InstalledSkillPackage package)
    {
        if (package is { Sidecar: { } sidecar, Bundle: { } text, Error: null })
            _decisions?.KeepVersion(StudioVersionKinds.Skill, sidecar.Id, SkillExport.ContentDigest(text),
                _clock.GetUtcNow().UtcDateTime, text);
    }

    /// <summary>
    /// Retires a version from selection and keeps its bytes. False for an unknown version;
    /// a second retirement keeps the first marker.
    /// </summary>
    internal bool Retire(string workspaceId, string skillId, string version, string actor)
    {
        RequireSegment(workspaceId);
        if (!RoleSkillValidator.IsId(skillId) || !RoleSkillValidator.IsVersion(version)) return false;
        lock (_gate)
        {
            var folder = VersionFolder(workspaceId, skillId, version);
            if (ReadVersion(folder) is not { } stored) return false;
            if (stored.Retirement is null)
                WriteAtomic(Path.Combine(folder, RetiredFile),
                    JsonSerializer.SerializeToUtf8Bytes(new WorkspaceSkillRetirement(_clock.GetUtcNow(), actor), Json));
            return true;
        }
    }

    private sealed record StoredVersion(WorkspaceSkillManifest Manifest, WorkspaceSkillRetirement? Retirement,
        InstalledSkillPackage Package);

    private IEnumerable<StoredVersion> Versions(string workspaceId)
    {
        if (!IsSegment(workspaceId)) return [];
        var workspace = Path.Combine(_root, workspaceId);
        if (!Directory.Exists(workspace)) return [];
        return Directory.EnumerateDirectories(workspace)
            .SelectMany(Directory.EnumerateDirectories)
            .SelectMany(Directory.EnumerateDirectories)
            .Where(folder => !Path.GetFileName(folder).StartsWith(StagingPrefix, StringComparison.Ordinal))
            .Select(ReadVersion).OfType<StoredVersion>()
            .Where(version => version.Manifest.WorkspaceId == workspaceId)
            .ToArray();
    }

    // A folder without a readable manifest was never completed and is not a version.
    private static StoredVersion? ReadVersion(string folder)
    {
        WorkspaceSkillManifest? manifest;
        WorkspaceSkillRetirement? retirement = null;
        try
        {
            var path = Path.Combine(folder, ManifestFile);
            if (!File.Exists(path)) return null;
            manifest = JsonSerializer.Deserialize<WorkspaceSkillManifest>(File.ReadAllBytes(path), Json);
            var retired = Path.Combine(folder, RetiredFile);
            if (File.Exists(retired))
                retirement = JsonSerializer.Deserialize<WorkspaceSkillRetirement>(File.ReadAllBytes(retired), Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SilentCatch.Warn(ex, "A workspace skill manifest could not be read.");
            return null;
        }
        if (manifest is null) return null;
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in manifest.Files.Where(SkillSidecarValidator.IsPackagePath))
        {
            try { files[file] = File.ReadAllText(Path.Combine(folder, PackageFolder, file), Encoding.UTF8); }
            // The missing file makes the package an error row below.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SilentCatch.Warn(ex, "A workspace skill file could not be read.");
            }
        }
        var package = Load(folder, files);
        // Changed bytes on disk are not the stored version: the package stays visible as an error row.
        if (package.Error is null && WorkspaceSkillUpload.Digest(files.ToDictionary(pair => pair.Key,
                pair => Encoding.UTF8.GetBytes(pair.Value), StringComparer.Ordinal)) != manifest.Digest)
            package = package with { Error = "skill-digest-mismatch: the stored files no longer match the manifest digest." };
        return new(manifest, retirement, package);
    }

    private static InstalledSkillPackage Load(string folder, IReadOnlyDictionary<string, string> files)
    {
        var parent = Path.GetDirectoryName(folder)!;
        var name = $"{Path.GetFileName(Path.GetDirectoryName(parent))}/{Path.GetFileName(parent)}@{Path.GetFileName(folder)}";
        return SkillCatalogue.LoadPackage(name, path => files.GetValueOrDefault(path[(name.Length + 1)..]))
            with { Scope = SkillCatalogue.WorkspaceScope };
    }

    private void Write(string folder, IReadOnlyDictionary<string, byte[]> files, WorkspaceSkillManifest manifest)
    {
        var staging = Path.Combine(Path.GetDirectoryName(folder)!, StagingPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var (path, content) in files)
            {
                var target = Path.GetFullPath(Path.Combine(staging, PackageFolder, path));
                if (!target.StartsWith(Path.GetFullPath(Path.Combine(staging, PackageFolder)) + Path.DirectorySeparatorChar,
                        StringComparison.Ordinal))
                    throw new InvalidOperationException("A skill file path left the package folder.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, content);
            }
            File.WriteAllBytes(Path.Combine(staging, ManifestFile), JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
            Directory.Move(staging, folder);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    private static void WriteAtomic(string path, byte[] content)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, content);
            File.Move(temporary, path, overwrite: false);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private string VersionFolder(string workspaceId, string skillId, string version)
    {
        var parts = skillId.Split('/');
        return Path.Combine(_root, workspaceId, parts[0], parts[1], version);
    }

    private static void RequireSegment(string workspaceId)
    {
        if (!IsSegment(workspaceId)) throw new ArgumentException("The workspace id is not a folder name.", nameof(workspaceId));
    }

    private static bool IsSegment(string value) => value is { Length: > 0 } && value is not ("." or "..")
        && value.IndexOfAny([.. Path.GetInvalidFileNameChars(), '/', '\\', ':']) < 0;
}
