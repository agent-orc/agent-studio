using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.Registry;
using AgentStudio.Secrets;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.StudioData;

/// <summary>
/// What a chat turn's artifact became: a stored version, or the reason, written for the person,
/// why it was not stored.
/// </summary>
public sealed record ChatArtifactOutcome(string Name, int? Version = null, string? Kind = null, string? Rejection = null)
{
    /// <summary>The chat line for the outcome, for example "wrote pomodoro/v2".</summary>
    public string Label => Version is { } version ? $"wrote {Name}/v{version}" : Rejection ?? $"{Name} was not saved.";
}

public sealed record ChatArtifactSummary(string Name, string Kind, int LatestVersion, int VersionCount,
    DateTime UpdatedAt, string? OwnerMember);

public sealed record ChatArtifactList(string Project, string Folder, IReadOnlyList<ChatArtifactSummary> Items);

public sealed record ChatArtifactVersionView(string Name, int Version, string Kind, string? OwnerMember, string TurnId,
    DateTime CreatedAt, long Bytes, string Sha256, string Path);

public sealed record ChatArtifactVersionList(string Project, string Name, IReadOnlyList<ChatArtifactVersionView> Items);

/// <summary>The HTML of a stored version is not in the local read cache yet; the data worker adds it.</summary>
internal sealed class ChatArtifactNotReadyException(string message) : IOException(message);

/// <summary>
/// Chat artifacts in the project's Studio data repository (AGT-5165, owner decisions E3 to E5).
/// A turn's artifacts are validated again and committed together, each as the next immutable
/// version. Read requests serve the published snapshot and a content-addressed HTML cache beside
/// the data repository, so they start no Git; the data worker fills the cache for versions that
/// arrived by a hand commit or from the remote.
/// </summary>
public sealed class ChatArtifactStore
{
    /// <summary>Uploads one turn may hand in, including rejections; the rest is ignored.</summary>
    internal const int MaxUploadsPerTurn = 16;
    private const int MaxMaterializedPerSweep = 64;
    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly StudioDataRepository data;
    private readonly ProjectRegistry projects;
    private readonly ILogger<ChatArtifactStore> logger;
    private readonly HashSet<string> reported = new(StringComparer.Ordinal);

    internal ChatArtifactStore(StudioDataRepository data, ProjectRegistry projects, ILogger<ChatArtifactStore> logger)
    {
        this.data = data;
        this.projects = projects;
        this.logger = logger;
        CacheRoot = Path.Combine(Path.GetDirectoryName(data.Root)!, "studio-data-cache", "artifacts");
    }

    internal string CacheRoot { get; }

    internal ProjectRecord? FindProject(string projectName) => projects.FindByIdOrDisplayName(projectName);

    /// <summary>
    /// Validates and commits a turn's artifacts as the next versions. Rejected uploads and a failed
    /// commit come back as outcomes with a reason for the person; nothing is reported as stored
    /// before the data commit succeeded.
    /// </summary>
    internal IReadOnlyList<ChatArtifactOutcome> Commit(ProjectRecord project, IReadOnlyList<ChatArtifactUpload> uploads,
        string? ownerMember, string turnId, DateTime at)
    {
        // Outcomes keep the order of the uploads, whatever becomes of each.
        var limited = uploads.Take(MaxUploadsPerTurn).ToArray();
        var outcomes = new ChatArtifactOutcome?[limited.Length];
        var accepted = new List<(int Index, string Name, string Html)>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        for (var index = 0; index < limited.Length; index++)
        {
            var upload = limited[index];
            var name = upload.Name ?? "";
            if (upload.Rejection is { } rejection)
            {
                outcomes[index] = new(Clip(name, 80), Rejection: Clip(rejection, 400));
                continue;
            }
            if (!ChatArtifactRules.IsName(name) || !names.Add(name))
            {
                outcomes[index] = new(Clip(name, 80), Rejection: $"{Clip(name, 80)} was not saved: the artifact name is invalid or repeated.");
                continue;
            }
            if (accepted.Count == ChatArtifactRules.MaxArtifactsPerTurn)
            {
                outcomes[index] = new(name, Rejection: $"{name} was not saved: a turn can write at most {ChatArtifactRules.MaxArtifactsPerTurn} artifacts.");
                continue;
            }
            if (Decode(name, upload.ContentBase64, out var content) is { } decodeError)
            {
                outcomes[index] = new(name, Rejection: decodeError);
                continue;
            }
            if (ChatArtifactRules.HtmlError(name, content, out var html) is { } error)
            {
                outcomes[index] = new(name, Rejection: error);
                continue;
            }
            if (total + content.Length > ChatArtifactRules.MaxTurnBytes)
            {
                outcomes[index] = new(name, Rejection: ChatArtifactRules.TurnSizeError(name));
                continue;
            }
            total += content.Length;
            accepted.Add((index, name, html!));
        }

        var stored = new List<(int Index, ChatArtifactOutcome Outcome, string Sha256, string Html)>();
        if (accepted.Count > 0)
        {
            try
            {
                lock (data.Gate)
                {
                    var snapshot = data.Observe();
                    var changes = new Dictionary<string, string?>(StringComparer.Ordinal);
                    foreach (var (index, name, html) in accepted)
                    {
                        var version = LatestVersion(snapshot, project.WorkspaceId, project.Id, name) + 1;
                        if (version > ChatArtifactPaths.MaxVersion)
                            throw new IOException($"{name} has reached the version limit.");
                        var bytes = Utf8.GetBytes(html);
                        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                        var kind = ChatArtifactRules.KindOf(html);
                        var meta = new ChatArtifactMeta(name, version, kind, ownerMember, turnId,
                            DateTime.SpecifyKind(at, DateTimeKind.Utc), sha, bytes.Length);
                        changes[ChatArtifactPaths.Html(project.WorkspaceId, project.Id, name, version)] = html;
                        changes[ChatArtifactPaths.Meta(project.WorkspaceId, project.Id, name, version)] =
                            JsonSerializer.Serialize(meta, ChatArtifactPaths.Json) + "\n";
                        stored.Add((index, new(name, version, kind), sha, html));
                    }
                    data.Write(snapshot.CommitSha, changes, StudioDataAuthor.Studio,
                        $"Chat turn {turnId} wrote {string.Join(", ", stored.Select(item => $"{item.Outcome.Name}/v{item.Outcome.Version}"))} for {project.Id}");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // The model's answer must survive a data repository failure; the artifacts become rejections.
                logger.LogWarning(error, "Chat turn {TurnId} artifacts for {Project} could not be committed.", turnId, project.Id);
                foreach (var (index, name, _) in accepted)
                    outcomes[index] = new(name, Rejection: $"{name} was not saved: the Studio data repository could not store it. Ask again in a moment.");
                return outcomes.OfType<ChatArtifactOutcome>().ToArray();
            }
        }

        foreach (var (index, outcome, sha, html) in stored)
        {
            try { WriteCache(sha, html); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The commit is durable; the data worker fills the read cache later.
                logger.LogWarning(error, "Artifact {Name} v{Version} committed; its read cache will be filled by the data worker.",
                    outcome.Name, outcome.Version);
            }
            outcomes[index] = outcome;
        }
        return outcomes.OfType<ChatArtifactOutcome>().ToArray();
    }

    /// <summary>The project's artifacts from the published snapshot; starts no Git.</summary>
    internal ChatArtifactList List(ProjectRecord project)
    {
        var items = Metas(Published(), project)
            .GroupBy(meta => meta.Meta.Name, StringComparer.Ordinal)
            .Select(group =>
            {
                var latest = group.MaxBy(item => item.Meta.Version)!.Meta;
                return new ChatArtifactSummary(latest.Name, latest.Kind, latest.Version, group.Count(), latest.CreatedAt, latest.OwnerMember);
            })
            .OrderByDescending(item => item.UpdatedAt).ThenBy(item => item.Name, StringComparer.Ordinal)
            .ToArray();
        return new(project.DisplayName, ChatArtifactPaths.Folder(project.WorkspaceId, project.Id), items);
    }

    /// <summary>The versions of one artifact, newest first, or null when the project has no such artifact.</summary>
    internal ChatArtifactVersionList? Versions(ProjectRecord project, string name)
    {
        if (!ChatArtifactRules.IsName(name)) return null;
        var items = Metas(Published(), project).Where(item => item.Meta.Name == name)
            .OrderByDescending(item => item.Meta.Version).Select(item => View(item.Meta, item.Path)).ToArray();
        return items.Length == 0 ? null : new(project.DisplayName, name, items);
    }

    /// <summary>
    /// One version's HTML from the read cache, or null when the version does not exist. Throws
    /// <see cref="ChatArtifactNotReadyException"/> while the cache does not hold it yet.
    /// </summary>
    internal (ChatArtifactVersionView View, string Html)? Read(ProjectRecord project, string name, int version)
    {
        if (!ChatArtifactRules.IsName(name) || version < 1 || version > ChatArtifactPaths.MaxVersion) return null;
        var path = ChatArtifactPaths.Meta(project.WorkspaceId, project.Id, name, version);
        if (!Published().Files.TryGetValue(path, out var content)) return null;
        var meta = ChatArtifactPaths.ReadMeta(content);
        var cached = CachePath(meta.Sha256);
        if (!File.Exists(cached))
            throw new ChatArtifactNotReadyException($"{name}/v{version} is still being prepared. Try again in a minute.");
        return (View(meta, path), File.ReadAllText(cached, Utf8));
    }

    /// <summary>
    /// Data worker step: adds the HTML of published versions that the read cache lacks, after it
    /// checked the bytes against the sha256 of their <c>meta.json</c>. A mismatch raises one
    /// installation Activity item and the version is never served.
    /// </summary>
    internal int Materialize()
    {
        if (!data.Exists || data.Published is not { CommitSha: { } commit } snapshot) return 0;
        var added = 0;
        foreach (var (path, content) in snapshot.Files)
        {
            if (added == MaxMaterializedPerSweep) break;
            if (ChatArtifactPaths.ParseMeta(path) is not { } scope) continue;
            ChatArtifactMeta meta;
            try { meta = ChatArtifactPaths.ReadMeta(content); }
            catch (InvalidDataException) { continue; }
            if (File.Exists(CachePath(meta.Sha256))) continue;
            var htmlPath = ChatArtifactPaths.Html(scope.Workspace, scope.Project, scope.Name, scope.Version);
            var html = data.ReadAt(commit, htmlPath);
            if (html is null || Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(html))) != meta.Sha256)
            {
                if (reported.Add(commit + "\n" + htmlPath))
                    data.Report("invalid", commit, htmlPath, html is null
                        ? "The artifact version has no index.html."
                        : "The artifact index.html does not match the sha256 in its meta.json.");
                continue;
            }
            WriteCache(meta.Sha256, html);
            added++;
        }
        return added;
    }

    internal static int LatestVersion(StudioDataSnapshot snapshot, string workspace, string project, string name) =>
        snapshot.Files.Keys.Select(ChatArtifactPaths.ParseMeta)
            .Where(scope => scope is { } item && item.Workspace == workspace && item.Project == project && item.Name == name)
            .Select(scope => scope!.Value.Version).DefaultIfEmpty(0).Max();

    private StudioDataSnapshot Published() => !data.Exists ? StudioDataSnapshot.Empty
        : data.Published ?? throw new IOException("The Studio data repository is warming.");

    private static IEnumerable<(string Path, ChatArtifactMeta Meta)> Metas(StudioDataSnapshot snapshot, ProjectRecord project)
    {
        foreach (var (path, content) in snapshot.Files)
            if (ChatArtifactPaths.ParseMeta(path) is { } scope && scope.Workspace == project.WorkspaceId && scope.Project == project.Id)
                yield return (path, ChatArtifactPaths.ReadMeta(content));
    }

    private static ChatArtifactVersionView View(ChatArtifactMeta meta, string metaPath) =>
        new(meta.Name, meta.Version, meta.Kind, meta.OwnerMember, meta.TurnId, meta.CreatedAt, meta.Bytes, meta.Sha256,
            metaPath[..^(ChatArtifactPaths.MetaFile.Length + 1)]);

    private string CachePath(string sha) => Path.Combine(CacheRoot, sha + ".html");

    private void WriteCache(string sha, string html)
    {
        var target = CachePath(sha);
        if (File.Exists(target)) return;
        OwnerOnlyAccess.CreateDirectory(CacheRoot);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, html, Utf8);
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string? Decode(string name, string? base64, out byte[] content)
    {
        content = [];
        if (string.IsNullOrEmpty(base64)) return $"{name} was not saved: index.html is empty.";
        // Base64 holds four characters per three bytes; reject before decoding what cannot fit.
        if (base64.Length / 4L * 3 > ChatArtifactRules.MaxHtmlBytes + 3)
            return ChatArtifactRules.SizeError(name, base64.Length / 4L * 3);
        try { content = Convert.FromBase64String(base64); }
        catch (FormatException) { return $"{name} was not saved: its content could not be read."; }
        return null;
    }

    private static string Clip(string value, int length) => value.Length <= length ? value : value[..length] + "...";
}
