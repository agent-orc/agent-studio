using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.Bus;
using AgentStudio.Integration;
using AgentStudio.Docs;
using AgentStudio.Registry;
using AgentStudio.Secrets;
using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.StudioData;

internal sealed record StudioDataAuthor(string Name, string Email)
{
    internal static readonly StudioDataAuthor Studio = new("Agent Studio", "studio@agent-studio.invalid");

    internal static StudioDataAuthor For(StudioUser user) =>
        new(user.DisplayName, Uri.EscapeDataString(user.Id) + "@users.agent-studio.invalid");
}

internal interface IStudioDataValidator
{
    bool Matches(string path);
    bool Immutable => false;
    /// <summary>The published snapshot keeps the data-repository file version of matching files.</summary>
    bool Versioned => false;
    string? Error(string path, string content);
    StudioDataValidationError? CandidateError(IReadOnlyDictionary<string, string> previous,
        IReadOnlyDictionary<string, string> candidate) => null;
}

internal sealed record StudioDataValidationError(string Path, string Message);

internal sealed record StudioDataFile(string? Content, string? CommitSha);

internal sealed record StudioDataCommit(string Sha, DateTime AtUtc, string Author);

internal sealed record StudioDataSnapshot(string? CommitSha, IReadOnlyDictionary<string, string> Files)
{
    internal static readonly StudioDataSnapshot Empty = new(null, new Dictionary<string, string>());

    /// <summary>
    /// The file version (<see cref="StudioDataRepository.FileVersion"/>) of every file whose
    /// validator is versioned, computed when the snapshot is published so reads start no Git.
    /// </summary>
    internal IReadOnlyDictionary<string, string> Versions { get; init; } = new Dictionary<string, string>();
}

internal sealed class StudioDataRepository(
    IConfiguration configuration, IEnumerable<IStudioDataValidator> validators,
    WorkspaceArtifactPushQueue publication, AgentMessageBusBridge bus,
    ProjectRegistry projects, TaskScannerService scanner, ILogger<StudioDataRepository> logger)
{
    private const string ValidRef = "refs/agent-studio/validated";
    internal string Root { get; } = StudioDataGit.Root(configuration);
    internal object Gate { get; } = new();
    private StudioDataSnapshot? _published;
    private string? _rejected;
    private bool _initialized;
    private bool _remoteObserved;
    private bool _remoteDiverged;
    private string? _queuedTip;

    internal bool Exists => File.Exists(Path.Combine(Root, ".git", "HEAD"));
    internal bool HasRemote => !string.IsNullOrWhiteSpace(configuration["StudioData:Remote"]);
    internal StudioDataSnapshot? Published => Volatile.Read(ref _published);

    internal StudioDataFile Read(string path)
    {
        CheckPath(path);
        if (HasRemote) RefreshRemote();
        lock (Gate)
        {
            var snapshot = Observe();
            var content = snapshot.Files.TryGetValue(path, out var cached) ? cached :
                snapshot.CommitSha is { } sha ? ReadFiles(sha, [path]).GetValueOrDefault(path) : null;
            return new(content, snapshot.CommitSha);
        }
    }

    /// <summary>The text of <paramref name="path"/> at commit <paramref name="sha"/>, or null when the commit lacks it.</summary>
    internal string? ReadAt(string sha, string path)
    {
        CheckPath(path);
        return ReadFiles(sha, [path]).GetValueOrDefault(path);
    }

    internal StudioDataSnapshot ReadSnapshot(bool refreshRemote)
    {
        if (refreshRemote && HasRemote) RefreshRemote();
        return Exists ? Observe() : StudioDataSnapshot.Empty;
    }

    internal string FileVersion(string path, string snapshotSha)
    {
        CheckPath(path);
        var sha = StudioDataGit.Run(Root, ["--literal-pathspecs", "log", "-1", "--format=%H", snapshotSha, "--", path]).Trim();
        return sha.Length > 0 ? sha : throw new IOException("The Studio data file has no commit history.");
    }

    /// <summary>The commits that touched <paramref name="path"/> up to <paramref name="snapshotSha"/>, newest first.</summary>
    internal IReadOnlyList<StudioDataCommit> FileCommits(string path, string snapshotSha, int limit)
    {
        CheckPath(path);
        return StudioDataGit.Run(Root, ["--literal-pathspecs", "log", "-" + limit.ToString(CultureInfo.InvariantCulture),
                "--format=%H%x1f%aI%x1f%an", snapshotSha, "--", path])
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\x1f', 3))
            .Select(parts => new StudioDataCommit(parts[0],
                DateTimeOffset.Parse(parts[1], CultureInfo.InvariantCulture).UtcDateTime, parts[2])).ToArray();
    }

    internal StudioDataSnapshot Observe()
    {
        lock (Gate)
        {
            EnsureRepository();
            var head = StudioDataGit.Ref(Root, StudioDataGit.Branch);
            var valid = StudioDataGit.Ref(Root, ValidRef);
            var published = Published;
            if (published is null || published.CommitSha != valid)
                Volatile.Write(ref _published, valid is null ? StudioDataSnapshot.Empty : WithVersions(LoadSnapshot(valid), published));
            if (head is null || head == valid || head == _rejected) return Published!;

            try
            {
                var snapshot = LoadSnapshot(head);
                ValidateCandidate(Published!, snapshot);
                snapshot = WithVersions(snapshot, Published);
                ChangeRefs($"verify {StudioDataGit.Branch} {head}\n" + StudioDataGit.RefUpdate(ValidRef, head, valid));
                Volatile.Write(ref _published, snapshot);
                _rejected = null;
            }
            catch (InvalidDataFile error)
            {
                if (Report("invalid", head, error.Path, error.Message)) _rejected = head;
                if (valid is null) RecoverValidAncestor(head);
            }
            return Published!;
        }
    }

    internal bool RefreshRemote()
    {
        if (!HasRemote) return true;
        lock (Gate) EnsureRepository();
        try
        {
            StudioDataGit.Run(Root, ["fetch", "--no-tags", "--prune", "origin"]);
            lock (Gate)
            {
                var incoming = StudioDataGit.Ref(Root, StudioDataGit.OriginBranch);
                var local = StudioDataGit.Ref(Root, StudioDataGit.Branch);
                _remoteObserved = true;
                if (incoming is null || incoming == local || local is not null && Contains(local, incoming))
                {
                    _remoteDiverged = false;
                    if (local is not null && local != incoming && local != _queuedTip && Observe().CommitSha == local)
                        QueuePublication(PushRequest(), local);
                    return true;
                }
                if (local is not null && !Contains(incoming, local))
                {
                    _remoteDiverged = true;
                    if (incoming == _rejected) return false;
                    try { ValidateCandidate(Observe(), LoadSnapshot(incoming)); }
                    catch (InvalidDataFile error)
                    {
                        if (Report("invalid", incoming, error.Path, error.Message)) _rejected = incoming;
                        return false;
                    }
                    Report("diverged", incoming, StudioDataGit.Branch, "The local and remote branches diverged. Reconcile them in Git.");
                    return false;
                }
                ChangeRefs(StudioDataGit.RefUpdate(StudioDataGit.Branch, incoming, local));
                _remoteDiverged = false;
                return true;
            }
        }
        catch (IOException error)
        {
            logger.LogWarning(error, "Could not synchronize the Studio data repository.");
            return false;
        }
    }

    internal bool IsPublishedAtOrigin(string path, string content)
    {
        if (!HasRemote) return true;
        var remote = StudioDataGit.Ref(Root, StudioDataGit.OriginBranch);
        return remote is not null && ReadFiles(remote, [path]).GetValueOrDefault(path) == content;
    }

    internal string? Write(string? expected, IReadOnlyDictionary<string, string?> changes,
        StudioDataAuthor author, string message, string localRefUpdates = "")
    {
        lock (Gate)
        {
            var snapshot = Observe();
            if (snapshot.CommitSha != expected || StudioDataGit.Ref(Root, StudioDataGit.Branch) != expected)
                throw new IOException("The Studio data version changed or failed validation. Read it again before writing.");
            if (_remoteDiverged)
                throw new IOException("The Studio data local and remote branches must be reconciled before writing.");
            if (HasRemote && !_remoteObserved && StudioDataGit.Ref(Root, StudioDataGit.OriginBranch) is null)
                throw new IOException("The Studio data remote must be observed before writing.");

            foreach (var (path, content) in changes)
            {
                CheckPath(path);
                if (content is not null) Validate(path, content);
            }

            if (changes.Count == 0)
            {
                if (localRefUpdates.Length > 0) ChangeRefs(localRefUpdates);
                return expected;
            }

            var index = Path.Combine(Root, ".git", "studio-data-index-" + Guid.NewGuid().ToString("N"));
            WorkspaceArtifactPushIntent? intent = null;
            try
            {
                StudioDataGit.Run(Root, expected is null ? ["read-tree", "--empty"] : ["read-tree", expected], index: index);
                var updates = new StringBuilder();
                foreach (var (path, content) in changes)
                {
                    var hash = content is null
                        ? new string('0', expected?.Length ?? 40)
                        : StudioDataGit.Run(Root, ["hash-object", "-w", "--stdin"], content).Trim();
                    updates.Append(content is null ? "0 " : "100644 ").Append(hash).Append('\t').Append(path).Append('\0');
                }
                if (updates.Length > 0)
                    StudioDataGit.Run(Root, ["update-index", "-z", "--index-info"], updates.ToString(), index);
                var tree = StudioDataGit.Run(Root, ["write-tree"], index: index).Trim();
                if (expected is not null && tree == StudioDataGit.Run(Root, ["rev-parse", expected + "^{tree}"]).Trim())
                {
                    if (localRefUpdates.Length > 0) ChangeRefs(localRefUpdates);
                    return expected;
                }

                var next = LoadSnapshot(tree);
                ValidateCandidate(snapshot, next);
                var request = PushRequest();
                if (HasRemote)
                {
                    intent = publication.Prepare(request) ?? throw new IOException("The Studio data push obligation could not be persisted.");
                    message += "\n\n" + intent.Marker;
                }
                var commit = StudioDataGit.Run(Root, expected is null ? ["commit-tree", tree] : ["commit-tree", tree, "-p", expected],
                    message + "\n", author: author).Trim();
                var versions = new Dictionary<string, string>(snapshot.Versions, StringComparer.Ordinal);
                foreach (var (path, content) in changes)
                    if (content is null || !IsVersioned(path)) versions.Remove(path);
                    else if (snapshot.Files.GetValueOrDefault(path) != content) versions[path] = commit;
                ChangeRefs(StudioDataGit.RefUpdate(StudioDataGit.Branch, commit, expected)
                    + StudioDataGit.RefUpdate(ValidRef, commit, expected) + localRefUpdates);
                Volatile.Write(ref _published, next with { CommitSha = commit, Versions = versions });
                if (intent is not null && QueuePublication(request, commit))
                {
                    try { publication.CompleteIntent(intent); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(error, "Studio data push intent will be cleared by recovery.");
                    }
                }
                return commit;
            }
            finally
            {
                File.Delete(index);
            }
        }
    }

    private WorkspaceArtifactPushRequest PushRequest() => new(Root, "studio-data", AllowReplay: false);

    private bool QueuePublication(WorkspaceArtifactPushRequest request, string commit)
    {
        if (!publication.Enqueue(request with { Sha = commit })) return false;
        _queuedTip = commit;
        return true;
    }

    internal void EnsureRepository()
    {
        if (_initialized) return;
        var configured = configuration["StudioData:Remote"]?.Trim();
        if (!string.IsNullOrEmpty(configured))
        {
            var normalized = RepositoryIdentity(configured);
            if (normalized is null)
                throw new IOException("StudioData:Remote must be a dedicated HTTPS, SSH or absolute local Git repository without embedded credentials.");
            if (projects.List().Any(project => RemoteProjectRepositoryResolver.ResolveRepositoryUrl(project) is { } url
                && RepositoryIdentity(url) == normalized))
                throw new IOException("The Studio data remote must be separate from every project remote.");
        }
        var watchPaths = scanner.GetWatchPaths();
        foreach (var project in projects.List())
        {
            var entry = watchPaths.FirstOrDefault(path => WatchPathComparison.PathsEqual(path.Path, project.StorageLocation));
            var checkout = ProjectRepoResolver.Resolve(project, entry);
            if (checkout is null || GitRefFiles.GitDirectory(checkout) is null) continue;
            if (IsWithin(Root, checkout) || IsWithin(checkout, Root))
                throw new IOException("The Studio data repository must be outside every project repository.");
            if (!string.IsNullOrEmpty(configured))
            {
                var projectOrigin = StudioDataGit.Execute(checkout, ["config", "--local", "--get", "remote.origin.url"]);
                if (projectOrigin.Success && RepositoryIdentity(projectOrigin.StandardOutput.Trim()) == RepositoryIdentity(configured))
                    throw new IOException("The Studio data remote must be separate from every project remote.");
            }
        }
        if (new DirectoryInfo(Path.GetDirectoryName(Root)!).LinkTarget is not null ||
            new DirectoryInfo(Root).LinkTarget is not null ||
            new DirectoryInfo(Path.Combine(Root, ".git")).LinkTarget is not null ||
            new FileInfo(Path.Combine(Root, ".git")).Exists)
            throw new IOException("The Studio data repository path must be a dedicated directory.");
        if (!Exists)
        {
            OwnerOnlyAccess.CreateDirectory(Root);
            StudioDataGit.Run(Root, ["init", "--bare", "--initial-branch=main", ".git"]);
        }
        var origin = StudioDataGit.Execute(Root, ["config", "--local", "--get", "remote.origin.url"]);
        var originUrl = origin.Success ? origin.StandardOutput.Trim() : null;
        if (!string.IsNullOrEmpty(configured) && originUrl is null)
        {
            StudioDataGit.Run(Root, ["remote", "add", "origin", configured]);
            originUrl = configured;
        }
        if (!string.IsNullOrEmpty(configured) && RepositoryIdentity(originUrl!) != RepositoryIdentity(configured))
            throw new IOException("StudioData:Remote differs from the managed repository's origin.");
        _initialized = true;
    }

    internal static bool IsWithin(string child, string parent)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(parent), Path.GetFullPath(child));
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    internal static string Segment(string segment)
    {
        CheckSegment(segment);
        if (segment.Contains('/')) throw new IOException("A Studio data scope must be a single path segment.");
        return segment;
    }

    internal static void CheckPath(string path)
    {
        var parts = path.Split('/');
        if (parts[0] is not ("installation" or "workspaces") ||
            parts.Length < 2)
            throw new IOException("A Studio data file must be inside installation/ or workspaces/.");
        foreach (var part in parts) CheckSegment(part);
    }

    private static void CheckSegment(string segment)
    {
        if (segment.Length == 0 || segment is "." or ".." || segment.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || segment.Any(character => char.IsControl(character) || character is '\\' or ':' || character == '\0'))
            throw new IOException("A Studio data path contains an invalid segment.");
    }

    internal bool Report(string kind, string sha, string path, string error)
    {
        var id = "studio-data-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}\n{sha}\n{path}")));
        try
        {
            if (bus.EmitStudioDataIssueAsync(id, kind, sha, path, error).GetAwaiter().GetResult()) return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(failure, "Studio data issue lookup failed for {Path} at {Commit}.", path, sha);
        }
        logger.LogWarning("Studio data issue could not be recorded for {Path} at {Commit}: {Error}", path, sha, error);
        return false;
    }

    private static string? RepositoryIdentity(string url)
    {
        if (Path.IsPathFullyQualified(url)) return Path.TrimEndingDirectorySeparator(Path.GetFullPath(url));
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme is "https" or "ssh"
            && (uri.Scheme == "ssh" ? !uri.UserInfo.Contains(':') : uri.UserInfo.Length == 0)
            && uri.Query.Length == 0 && uri.Fragment.Length == 0)
            return uri.Host + RemoveGitSuffix(uri.AbsolutePath.TrimEnd('/'));
        var colon = url.IndexOf(':');
        var at = url.IndexOf('@');
        if (at > 0 && colon > at && !url.Contains("::") && !url.Any(char.IsWhiteSpace))
            return url[(at + 1)..colon].ToLowerInvariant() + "/" + RemoveGitSuffix(url[(colon + 1)..].Trim('/'));
        return null;
    }

    private static string RemoveGitSuffix(string path) =>
        path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;

    private bool Contains(string tip, string ancestor)
    {
        var result = StudioDataGit.Execute(Root, ["merge-base", "--is-ancestor", ancestor, tip]);
        return result.ExitCode switch
        {
            0 => true,
            1 => false,
            _ => throw new IOException("The Studio data repository history could not be compared."),
        };
    }

    internal void ChangeRefs(string updates) => StudioDataGit.Run(Root, ["update-ref", "--stdin"], updates);

    private void RecoverValidAncestor(string head)
    {
        var ancestors = StudioDataGit.Run(Root, ["rev-list", "--first-parent", head])
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var sha in ancestors.Skip(1))
        {
            StudioDataSnapshot snapshot;
            try
            {
                snapshot = LoadSnapshot(sha);
                ValidateCandidate(StudioDataSnapshot.Empty, snapshot);
            }
            catch (InvalidDataFile) { continue; }
            snapshot = WithVersions(snapshot, null);
            ChangeRefs($"verify {StudioDataGit.Branch} {head}\n" + StudioDataGit.RefUpdate(ValidRef, sha, null));
            Volatile.Write(ref _published, snapshot);
            return;
        }
    }

    private void ValidateCandidate(StudioDataSnapshot previous, StudioDataSnapshot candidate)
    {
        foreach (var (path, content) in previous.Files)
            if (validators.Any(validator => validator.Immutable && validator.Matches(path)) &&
                candidate.Files.GetValueOrDefault(path) != content)
                throw new InvalidDataFile(path, "The migration receipt is immutable.");
        foreach (var validator in validators)
            if (validator.CandidateError(previous.Files, candidate.Files) is { } error)
                throw new InvalidDataFile(error.Path, error.Message);
    }

    private bool IsVersioned(string path) => validators.Any(validator => validator.Versioned && validator.Matches(path));

    /// <summary>
    /// Adds the file versions of versioned files. Files that no commit since the previous
    /// snapshot touched keep their version; the others ask Git for the file's last commit.
    /// Merge commits list their paths against every parent, so a merge resolution counts as a touch.
    /// </summary>
    private StudioDataSnapshot WithVersions(StudioDataSnapshot next, StudioDataSnapshot? previous)
    {
        if (next.CommitSha is not { } sha) return next;
        var paths = next.Files.Keys.Where(IsVersioned).ToArray();
        if (paths.Length == 0) return next;
        HashSet<string>? touched = null;
        if (previous?.CommitSha is { } old && previous.Versions.Count > 0 && (old == sha || Contains(sha, old)))
            touched = old == sha ? [] : StudioDataGit.Run(Root, ["-c", "core.quotePath=off", "log", "-m", "--format=", "--name-only", "--no-renames", old + ".." + sha])
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in paths)
            versions[path] = touched is not null && !touched.Contains(path) && previous!.Versions.TryGetValue(path, out var kept)
                ? kept : FileVersion(path, sha);
        return next with { Versions = versions };
    }

    private StudioDataSnapshot LoadSnapshot(string sha)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var entries = StudioDataGit.List(Root, sha).Where(entry => validators.Any(validator => validator.Matches(entry.Path)));
        foreach (var batch in entries.Chunk(64))
        {
            foreach (var entry in batch)
                if (!entry.IsRegularFile) throw new InvalidDataFile(entry.Path, "The file must be a regular Git blob.");
            var paths = batch.Select(entry => entry.Path).ToArray();
            var result = GitService.ReadTextFilesAtRevision(Root, sha, paths);
            foreach (var path in paths)
            {
                var content = result.Failure is null ? result.Files[path] : ReadValidatedFile(sha, path);
                if (content is null) throw new IOException("A Studio data file disappeared from its commit.");
                Validate(path, content);
                files.Add(path, content);
            }
        }
        return new(sha, files);
    }

    private string? ReadValidatedFile(string sha, string path)
    {
        var result = GitService.ReadTextFilesAtRevision(Root, sha, [path]);
        if (result.Failure is not { } failure) return result.Files[path];
        if (failure.StartsWith("output exceeds the cap", StringComparison.Ordinal))
            throw new InvalidDataFile(path, "The file exceeds the Git text read limit.");
        throw new IOException(failure);
    }

    private IReadOnlyDictionary<string, string?> ReadFiles(string sha, string[] paths)
    {
        var result = GitService.ReadTextFilesAtRevision(Root, sha, paths);
        return result.Failure is null ? result.Files : throw new IOException(result.Failure);
    }

    private void Validate(string path, string content)
    {
        foreach (var validator in validators)
            if (validator.Matches(path) && validator.Error(path, content) is { } error)
                throw new InvalidDataFile(path, error);
    }

    private sealed class InvalidDataFile(string path, string error) : IOException(error)
    {
        internal string Path { get; } = path;
    }
}

