using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.Git;

namespace AgentStudio.Deploy;

/// <param name="Status"><c>added</c>, <c>changed</c>, <c>removed</c> or <c>renamed</c>, as for a path.</param>
/// <param name="FromRevision">The descriptor revision at the previous release commit; null when the team member was new.</param>
public sealed record ReleaseTeamMemberRevision(string Id, string? Title, string? FromRevision, string? ToRevision,
    string Status);

/// <summary>What changed between two release commits besides product code (AGT-4788).</summary>
public sealed record ReleaseChangeSet(string FromCommit, string ToCommit, IReadOnlyList<ReleaseChangedPath> Paths,
    IReadOnlyList<ReleaseTeamMemberRevision> TeamMembers, DateTime ComputedAtUtc);

/// <summary>
/// Diff facts for release pages. A read request never starts git (Git facts
/// D6): it reads a stored set, and the first read of a release pair starts
/// one detached computation that stores the set for every later read. A
/// failed computation is remembered for a few minutes so the page says
/// "unavailable" instead of waiting forever, then a later read tries again.
/// </summary>
public sealed class ReleaseChangeIndex
{
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(5);
    private readonly DeployStore _store;
    private readonly Func<string, string, string, IReadOnlyList<string>, IReadOnlyList<GitPathChange>?> _diff;
    private readonly Func<string, string, string, string?> _fileAt;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, string Reason)> _failed = new(StringComparer.Ordinal);

    public ReleaseChangeIndex(DeployStore store, GitService git, TimeProvider clock, ILogger<ReleaseChangeIndex> logger)
        : this(store, clock, logger, git.ChangedPathsBetween, git.GetFileAtCommit)
    {
    }

    /// <param name="diff">Repository, from commit, to commit and pathspecs to the changed paths; null when git fails.</param>
    /// <param name="fileAt">Repository, commit and path to the file text at that commit.</param>
    internal ReleaseChangeIndex(DeployStore store, TimeProvider clock, ILogger logger,
        Func<string, string, string, IReadOnlyList<string>, IReadOnlyList<GitPathChange>?> diff,
        Func<string, string, string, string?> fileAt)
    {
        _store = store;
        _clock = clock;
        _logger = logger;
        _diff = diff;
        _fileAt = fileAt;
    }

    /// <summary>The stored set; otherwise starts its computation and answers why there is none yet.</summary>
    public (ReleaseChangeSet? Changes, string State, string? Reason) Read(string project, string? repoRoot,
        string fromCommit, string toCommit)
    {
        if (!DeployStore.IsCommit(fromCommit) || !DeployStore.IsCommit(toCommit))
            return (null, ReleasePageChangeStates.Unavailable, "A release commit is not a commit id, so the releases cannot be compared.");
        if (_store.ReadReleaseChanges(project, fromCommit, toCommit) is { } stored)
            return (stored, ReleasePageChangeStates.Ready, null);
        if (repoRoot is null)
            return (null, ReleasePageChangeStates.Unavailable, "The project repository is not available on this server.");
        var key = Key(project, fromCommit, toCommit);
        if (_failed.TryGetValue(key, out var failure) && _clock.GetUtcNow() - failure.At < RetryAfterFailure)
            return (null, ReleasePageChangeStates.Unavailable, failure.Reason);
        Start(key, project, repoRoot, fromCommit, toCommit);
        return (null, ReleasePageChangeStates.Pending, "Comparing the two release commits.");
    }

    /// <summary>Computes and stores the set now; the background path and tests use it. Null when git cannot answer.</summary>
    public ReleaseChangeSet? ComputeAndStore(string project, string repoRoot, string fromCommit, string toCommit)
    {
        var changes = Compute(repoRoot, fromCommit, toCommit);
        if (changes is null) return null;
        _store.SaveReleaseChanges(project, changes);
        return changes;
    }

    public ReleaseChangeSet? Compute(string repoRoot, string fromCommit, string toCommit)
    {
        var diff = _diff(repoRoot, fromCommit, toCommit, ReleaseChangeClassifier.Pathspecs);
        if (diff is null) return null;
        var paths = diff.Select(ReleaseChangeClassifier.Classify).OfType<ReleaseChangedPath>()
            .OrderBy(item => item.Group, StringComparer.Ordinal)
            .ThenBy(item => item.Path, StringComparer.Ordinal).ToArray();
        var teamMembers = paths.Where(item => item.Group == ReleaseChangeGroups.TeamMember)
            .Select(item => TeamMember(repoRoot, fromCommit, toCommit, item)).ToArray();
        return new ReleaseChangeSet(fromCommit, toCommit,
            paths.Where(item => item.Group != ReleaseChangeGroups.TeamMember).ToArray(), teamMembers,
            _clock.GetUtcNow().UtcDateTime);
    }

    private ReleaseTeamMemberRevision TeamMember(string repoRoot, string fromCommit, string toCommit, ReleaseChangedPath path)
    {
        var before = Descriptor(_fileAt(repoRoot, fromCommit, path.OldPath ?? path.Path));
        var after = Descriptor(_fileAt(repoRoot, toCommit, path.Path));
        return new ReleaseTeamMemberRevision(path.LinkTarget!, after.Title ?? before.Title, before.Revision, after.Revision,
            path.Status);
    }

    private static (string? Title, string? Revision) Descriptor(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, null);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return (Text(root, "title"), Text(root, "revision"));
        }
        catch (JsonException)
        {
            return (null, null);
        }

        static string? Text(JsonElement root, string name)
            => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private void Start(string key, string project, string repoRoot, string fromCommit, string toCommit)
    {
        if (_running.ContainsKey(key)) return;
        // The computation belongs to no response, so it leaves the read scope.
        using (GitReadRequestGuard.Detach())
        {
            var work = new Task(() => Run(key, project, repoRoot, fromCommit, toCommit));
            if (!_running.TryAdd(key, work)) return;
            work.Start(TaskScheduler.Default);
        }
    }

    private void Run(string key, string project, string repoRoot, string fromCommit, string toCommit)
    {
        try
        {
            if (ComputeAndStore(project, repoRoot, fromCommit, toCommit) is null)
                _failed[key] = (_clock.GetUtcNow(), "Git could not compare the two release commits.");
            else _failed.TryRemove(key, out _);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or InvalidOperationException or ArgumentException)
        {
            _logger.LogWarning(exception, "Release changes {From}..{To} of {Project} could not be stored",
                fromCommit, toCommit, project);
            _failed[key] = (_clock.GetUtcNow(), "The release comparison could not be stored.");
        }
        finally
        {
            _running.TryRemove(key, out _);
        }
    }

    /// <summary>Waits for a running computation; tests use it instead of polling.</summary>
    internal Task WhenIdle(string project, string fromCommit, string toCommit)
        => _running.TryGetValue(Key(project, fromCommit, toCommit), out var work) ? work : Task.CompletedTask;

    private static string Key(string project, string fromCommit, string toCommit)
        => project.ToLowerInvariant() + "|" + fromCommit.ToLowerInvariant() + "|" + toCommit.ToLowerInvariant();
}
