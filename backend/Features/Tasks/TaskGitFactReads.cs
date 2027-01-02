using System.Text;

namespace AgentStudio.Tasks;

/// <summary>
/// The task Git reads of Git facts S3 (AGT-3323): provenance, commit lists,
/// commit files, the default diff and the run views, answered by joining the
/// current task with the facts the Git fact producer published. A read starts
/// no Git process. A fact that is not published yet is queued for the
/// producer with priority and the read answers <c>warming</c>.
/// </summary>
internal static class TaskGitFactReads
{
    /// <summary>
    /// The published facts of a task's repository, an empty fact set for a
    /// project without a Git repository (every join then answers from the task
    /// alone), or null while the repository's first generation is warming.
    /// </summary>
    internal static GitPublishedFacts? Facts(GitCardFactReader reader, TaskInfo info, ProjectSettingsService settings)
    {
        var lookup = reader.Read(info.WatchPath);
        if (lookup.Known) return lookup.Facts;
        return GitPublishedFacts.Unavailable(info.WatchPath, settings.Get(info.ProjectName).IntegrationBranch);
    }

    /// <summary>The job-level commit aggregate from the run timeline and published facts.</summary>
    internal static TaskCommitsAggregate Aggregate(TaskInfo info, GitPublishedFacts facts, ICollection<GitFactWork> misses)
        => GitCardFactJoins.Commits(info, Runs(info), facts, misses);

    /// <summary>The runs of the task's timeline, as <c>JobCommitsAggregation.Build</c> reads them.</summary>
    internal static IReadOnlyList<RunRecord> Runs(TaskInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.FolderPath)) return [];
        var events = TaskSessionLog.ReadSessionEventsInFolder(info.FolderPath);
        var lines = CliOutputLogParser.ParseFile(TaskPaths.CliOutputLog(info.FolderPath));
        return RunTimelineBuilder.Build(events, lines, DateTime.UtcNow).Runs;
    }

    /// <summary>
    /// Whether <paramref name="sha"/> belongs to the job: its recorded commit,
    /// a commit of its aggregate, or the commit of the repair card that landed it. Null when the aggregate is still warming.
    /// </summary>
    internal static bool? IsKnownCommit(TaskInfo info, GitPublishedFacts facts, string sha, ICollection<GitFactWork> misses)
    {
        if (string.IsNullOrWhiteSpace(sha)) return false;
        if (info.Commit != null && string.Equals(info.Commit.Sha, sha, StringComparison.OrdinalIgnoreCase)) return true;
        if (info.Commits.Any(commit => string.Equals(commit.Sha, sha, StringComparison.OrdinalIgnoreCase))) return true;
        if (GitCardChange.LandedRecord(info) is { } landed
            && string.Equals(landed.IntegrationSha, sha, StringComparison.OrdinalIgnoreCase)) return true;
        var aggregate = Aggregate(info, facts, misses);
        if (aggregate.Commits.Any(commit => string.Equals(commit.Sha, sha, StringComparison.OrdinalIgnoreCase))) return true;
        return misses.Count > 0 ? null : false;
    }

    /// <summary>
    /// The unified diff of one commit object, all files or one path. Null and a
    /// queued object while it is not written yet.
    /// </summary>
    internal static string? CommitDiff(GitCardFactReader reader, GitPublishedFacts facts, GitCommitFact commit,
        string? path, ICollection<GitFactWork> misses, out bool tooLarge)
    {
        tooLarge = false;
        var key = GitDiffObjectKey.Commit(facts.RepoId, commit);
        var manifest = reader.DiffObject(facts, key.ObjectId);
        if (manifest is null)
        {
            misses.Add(new GitCommitDiffWork(commit.Sha));
            return null;
        }
        tooLarge = manifest.State == GitDiffObjectManifest.TooLarge;
        return Join(reader.DiffPatches(facts, key.ObjectId, NormalizePath(path)));
    }

    /// <summary>
    /// What the card changes against its base. Null for a card without commits,
    /// and while a commit the base needs is still queued in <paramref name="misses"/>.
    /// </summary>
    internal static GitCardChange? Change(TaskInfo info, GitPublishedFacts facts, ICollection<GitFactWork> misses)
    {
        var aggregate = Aggregate(info, facts, misses);
        return misses.Count > 0 ? null
            : GitCardChange.Resolve(info, GitCardFactJoins.ActiveShas(info, aggregate), facts.Catalog, misses);
    }

    /// <summary>The body of <c>GET /commits/files</c>, or null and queued work while an object is not written yet.</summary>
    internal static TaskChangeFiles? ChangeFiles(GitCardFactReader reader, GitPublishedFacts facts, GitCardChange change,
        ICollection<GitFactWork> misses)
    {
        if (ChangeObject(reader, facts, change, misses) is not { } manifest) return null;
        var files = manifest.Files
            .Select(file => new TaskChangeFile(file.Status, file.Path, file.OldPath, file.Added, file.Removed,
                file.Binary, file.Truncated))
            .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToList();
        return new TaskChangeFiles
        {
            Files = files,
            Added = files.Sum(file => file.Added),
            Removed = files.Sum(file => file.Removed),
            BaseSha = change.BaseSha,
            HeadSha = change.HeadSha,
            Landed = change.Landed is { } record
                ? new TaskChangeLanding(change.HeadSha, record.RepairCardKey, record.IntegrationBranch) : null,
        };
    }

    /// <summary>
    /// The unified diff of the card's change, all files or one path. A change
    /// without one base concatenates the patch of each commit.
    /// </summary>
    internal static string? ChangeDiff(GitCardFactReader reader, GitPublishedFacts facts, GitCardChange change,
        string? path, ICollection<GitFactWork> misses, out bool tooLarge)
    {
        tooLarge = false;
        if (ChangeObject(reader, facts, change, misses) is not { } manifest) return null;
        tooLarge = manifest.State == GitDiffObjectManifest.TooLarge;
        if (change.IsNet) return Join(reader.DiffPatches(facts, manifest.ObjectId, NormalizePath(path)));
        var parts = new StringBuilder();
        foreach (var member in manifest.Members)
        {
            if (reader.DiffObject(facts, member) is { State: GitDiffObjectManifest.TooLarge }) tooLarge = true;
            var diff = Join(reader.DiffPatches(facts, member, NormalizePath(path)));
            if (string.IsNullOrWhiteSpace(diff)) continue;
            if (parts.Length > 0) parts.AppendLine();
            parts.Append(diff.TrimEnd());
            parts.AppendLine();
        }
        return parts.ToString();
    }

    /// <summary>
    /// The lines the same change added, for the paths <paramref name="wanted"/> selects. A change without one base is followed through its commits, oldest first. Null and queued
    /// work while an object is not written yet.
    /// </summary>
    internal static AgentStudio.Review.CardAddedLines? ChangeLines(GitCardFactReader reader, GitPublishedFacts facts,
        GitCardChange change, Func<string, bool> wanted, ICollection<GitFactWork> misses)
    {
        if (ChangeObject(reader, facts, change, misses) is not { } manifest) return null;
        var lines = new AgentStudio.Review.CardAddedLines();
        if (change.IsNet)
            Apply(manifest.ObjectId, manifest.Files.Select(file =>
                new GitCommitFileFact(file.Status, file.Path, file.OldPath, file.Added, file.Removed, file.Binary)));
        else
            foreach (var commit in GitCardFactJoins.Facts(change.Commits, facts, misses))
                Apply(GitDiffObjectKey.Commit(facts.RepoId, commit).ObjectId, commit.Files);
        return misses.Count > 0 ? null : lines;

        void Apply(string objectId, IEnumerable<GitCommitFileFact> files)
        {
            var patches = reader.DiffPatches(facts, objectId, null).ToLookup(patch => patch.Path, StringComparer.Ordinal);
            foreach (var file in files.Where(file => wanted(file.Path))) lines.ApplyPatches(file, patches[file.Path].ToList());
        }
    }

    /// <summary>The identity of the stored diff of a change; the same commits give the same one.</summary>
    internal static string ChangeId(GitPublishedFacts facts, GitCardChange change)
        => change.DiffKey(facts.RepoId, facts.Catalog).ObjectId;

    private static GitDiffObjectManifest? ChangeObject(GitCardFactReader reader, GitPublishedFacts facts,
        GitCardChange change, ICollection<GitFactWork> misses)
    {
        var manifest = reader.DiffObject(facts, change.DiffKey(facts.RepoId, facts.Catalog).ObjectId);
        if (manifest is null) misses.Add(change.DiffWork(facts.Catalog));
        return manifest;
    }

    /// <summary>
    /// The commit list of <c>GET /commits</c> with the kind of each commit, and
    /// the commit of a repair card that landed the change.
    /// </summary>
    internal static TaskCommitsAggregate WithKinds(TaskInfo info, GitPublishedFacts facts, TaskCommitsAggregate aggregate,
        ICollection<GitFactWork> misses)
    {
        var commits = aggregate.Commits
            .Select(commit => facts.Catalog.ResolveCommit(commit.Sha) is { IsMerge: true }
                ? commit with { Kind = TaskCommitKinds.Joined } : commit)
            .ToList();
        if (GitCardChange.LandedRecord(info) is { } record)
        {
            var landed = GitCardFactJoins.Facts([record.IntegrationSha!], facts, misses).FirstOrDefault();
            if (landed is not null)
            {
                commits.RemoveAll(commit => string.Equals(commit.Sha, landed.Sha, StringComparison.OrdinalIgnoreCase));
                commits.Insert(0, new TaskCommitRecord
                {
                    Sha = landed.Sha, ShortSha = landed.ShortSha, AuthorDateUtc = landed.AuthorDateUtc,
                    Author = landed.Author, Subject = landed.Subject, FilesChanged = landed.Files.Count,
                    Added = landed.Added, Removed = landed.Removed, Kind = TaskCommitKinds.Repaired,
                });
            }
        }
        return aggregate with
        {
            Count = commits.Count,
            TotalAdded = commits.Sum(commit => commit.Added),
            TotalRemoved = commits.Sum(commit => commit.Removed),
            TotalFilesChanged = commits.Sum(commit => commit.FilesChanged),
            Commits = commits,
        };
    }

    /// <summary>The tree diff object of <c>base..head</c>, or null and a queued object.</summary>
    internal static GitDiffObjectManifest? RangeObject(GitCardFactReader reader, GitPublishedFacts facts,
        string baseSha, string headSha, ICollection<GitFactWork> misses)
    {
        var manifest = reader.DiffObject(facts, GitDiffObjectKey.Range(facts.RepoId, baseSha, headSha).ObjectId);
        if (manifest is null) misses.Add(new GitRangeDiffWork(baseSha, headSha));
        return manifest;
    }

    internal static string RangeDiff(GitCardFactReader reader, GitPublishedFacts facts, GitDiffObjectManifest manifest,
        string? path)
        => Join(reader.DiffPatches(facts, manifest.ObjectId, NormalizePath(path)));

    /// <summary>Queues every miss for the producer; true when something was missing.</summary>
    internal static bool Queue(GitCardFactReader reader, TaskInfo info, ICollection<GitFactWork> misses)
    {
        if (misses.Count == 0) return false;
        reader.Request(info.WatchPath, misses.DistinctBy(item => item.Key).ToList());
        return true;
    }

    internal static object DiffJson(string diff, string emptyReason)
    {
        var hasDiff = !string.IsNullOrWhiteSpace(diff);
        return new { diff, hasDiff, emptyReason = hasDiff ? null : emptyReason };
    }

    internal const string TooLargeReason = "The diff of this commit exceeds the stored diff limit.";

    private static string Join(IReadOnlyList<GitPatchFile> patches)
        => patches.Count == 1 ? patches[0].Patch : string.Concat(patches.Select(file => file.Patch));

    private static string? NormalizePath(string? path)
        => string.IsNullOrWhiteSpace(path) ? null : path.Replace('\\', '/').TrimStart('/');
}

/// <summary>
/// One file of the card's change. <c>Status</c> is the Git name status
/// (<c>A</c>, <c>M</c>, <c>D</c>, <c>R100</c>); <c>OldPath</c> is set for a move.
/// </summary>
public sealed record TaskChangeFile(
    string Status, string Path, string? OldPath, int Added, int Removed, bool Binary, bool Truncated);

/// <summary>The commit that brought the change to the integration branch through a repair card.</summary>
public sealed record TaskChangeLanding(string Sha, string? RepairKey, string? Branch);

/// <summary>
/// The change of a card against its base: files, sums and the commit whose
/// file contents show the result. <c>BaseSha</c> is null when the commits of the
/// card share no single base; the files are then summed over its commits.
/// </summary>
public sealed record TaskChangeFiles
{
    public IReadOnlyList<TaskChangeFile> Files { get; init; } = [];
    public int Added { get; init; }
    public int Removed { get; init; }
    public string? BaseSha { get; init; }
    public string? HeadSha { get; init; }
    public TaskChangeLanding? Landed { get; init; }
}
