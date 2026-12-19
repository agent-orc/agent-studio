using System.Text.Json;
using AgentStudio.Git;

namespace AgentStudio.Deploy;

/// <summary>The generated CHANGELOG.md section of a release, or why it cannot be generated yet.</summary>
public sealed record ReleaseChangelogResponse(string ReleaseId, string Version, string ChangesState, string? Reason,
    string? Markdown);

/// <summary>The project's CHANGELOG.md as committed in its working tree.</summary>
public sealed record ProjectChangelogFile(string Path, string Content);

/// <summary>
/// Release pages (Owner decision E18, AGT-4788): the release record, its notes,
/// where it is live, its cards by plan and the documents, instructions and
/// team members changed since the previous release. Reads only; the commit
/// comparison comes from <see cref="ReleaseChangeIndex"/>.
/// </summary>
public sealed class ReleasePageService
{
    public const string ChangelogFileName = "CHANGELOG.md";
    private const long MaxChangelogBytes = 2 * 1024 * 1024;
    private readonly DeployService _deploy;
    private readonly ReleaseChangeIndex _changes;
    private readonly GitService _git;
    private readonly TaskScannerService _scanner;

    public ReleasePageService(DeployService deploy, ReleaseChangeIndex changes, GitService git, TaskScannerService scanner)
    {
        _deploy = deploy;
        _changes = changes;
        _git = git;
        _scanner = scanner;
    }

    /// <summary>Newest first; null for an unknown project.</summary>
    public IReadOnlyList<ReleasePageListItem>? List(string project)
    {
        if (_deploy.ReleaseRecords(project) is not { } releases) return null;
        var statuses = _deploy.Status(project) ?? [];
        return releases.Select(release => new ReleasePageListItem(ReleasePageProjection.Ref(release),
            release.CardKeys.Count, ReleasePageProjection.LiveIn(statuses, release.Id))).ToArray();
    }

    /// <summary>The page of the release with this version (or id); null when the project or release is unknown.</summary>
    public ReleasePageView? Page(string project, string versionOrId)
    {
        if (_deploy.ReleaseRecords(project) is not { } releases
            || ReleasePageProjection.Find(releases, versionOrId) is not { } release
            || _deploy.Notes(project, release.Id) is not { } notes) return null;
        var previous = ReleasePageProjection.Previous(releases, release);
        var repo = _git.ResolveRepoRootForProject(project);
        var changes = previous is null
            ? ReleasePageProjection.Changes(null, ReleasePageChangeStates.FirstRelease,
                "There is no earlier release of this channel to compare with.")
            : Compare(project, repo, previous, release);
        var tasks = _scanner.ScanAllJobsWithArchive()
            .Where(task => string.Equals(task.ProjectName, project, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(task.Key))
            .GroupBy(task => task.Key!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        // An unedited note already is the card title, captured at release time.
        var titles = notes.Notes.ToDictionary(note => note.CardKey,
            note => note.Edited ? tasks.GetValueOrDefault(note.CardKey)?.Title ?? note.CardKey : note.Text,
            StringComparer.OrdinalIgnoreCase);
        var plans = new Dictionary<string, ReleaseCardPlan>(StringComparer.OrdinalIgnoreCase);
        var dossiers = new Dictionary<string, ReleaseCardPlan>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in release.CardKeys)
        {
            if (tasks.GetValueOrDefault(key)?.Dossier?.Path is not { Length: > 0 } path) continue;
            if (!dossiers.TryGetValue(path, out var plan)) dossiers[path] = plan = Plan(repo, path);
            plans[key] = plan;
        }
        return new ReleasePageView(ReleasePageProjection.Ref(release),
            previous is null ? null : ReleasePageProjection.Ref(previous), notes.Preview,
            ReleasePageProjection.LiveIn(_deploy.Status(project) ?? [], release.Id),
            ReleasePageProjection.Plans(notes, titles, plans), changes);
    }

    /// <summary>The generated section; <see cref="ReleaseChangelogResponse.Markdown"/> is null while the comparison runs.</summary>
    public ReleaseChangelogResponse? Changelog(string project, string versionOrId)
    {
        if (Page(project, versionOrId) is not { } page) return null;
        return new ReleaseChangelogResponse(page.Release.ReleaseId, page.Release.Version, page.Changes.State,
            page.Changes.Reason,
            page.Changes.State == ReleasePageChangeStates.Pending ? null : ReleaseChangelogSection.Render(page));
    }

    /// <summary>CHANGELOG.md of the project's working tree; null when the project has none.</summary>
    public ProjectChangelogFile? ChangelogFile(string project)
    {
        if (_git.ResolveRepoRootForProject(project) is not { } repo) return null;
        var file = new FileInfo(Path.Combine(repo, ChangelogFileName));
        if (!file.Exists || file.Length > MaxChangelogBytes
            || file.LinkTarget is not null) return null;
        return new ProjectChangelogFile(ChangelogFileName, File.ReadAllText(file.FullName));
    }

    private ReleasePageChanges Compare(string project, string? repo, Release previous, Release release)
    {
        var (changes, state, reason) = _changes.Read(project, repo, previous.CommitSha, release.CommitSha);
        return ReleasePageProjection.Changes(changes, state, reason);
    }

    /// <summary>The plan of a Dossier entry path: id and title from its workbench.json, else the folder name.</summary>
    private static ReleaseCardPlan Plan(string? repo, string dossierPath)
    {
        var normalized = dossierPath.Replace('\\', '/').TrimStart('/');
        var folder = Path.GetDirectoryName(normalized)?.Replace('\\', '/') ?? "";
        var fallback = new ReleaseCardPlan(normalized, null, Humanize(Path.GetFileName(folder) is { Length: > 0 } name
            ? name : Path.GetFileNameWithoutExtension(normalized)));
        if (repo is null || folder.Length == 0) return fallback;
        var root = Path.GetFullPath(repo);
        var descriptor = Path.GetFullPath(Path.Combine(root, folder, "workbench.json"));
        if (!descriptor.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || !File.Exists(descriptor)) return fallback;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(descriptor));
            var element = document.RootElement;
            string? Text(string property) => element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()!.Trim() : null;
            return new ReleaseCardPlan(normalized, Text("id"), Text("title") ?? fallback.Title);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return fallback;
        }
    }

    private static string Humanize(string slug)
    {
        var words = slug.Replace('-', ' ').Replace('_', ' ').Trim();
        return words.Length == 0 ? slug : char.ToUpperInvariant(words[0]) + words[1..];
    }
}
