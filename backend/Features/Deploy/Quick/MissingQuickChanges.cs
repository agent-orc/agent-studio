using System.Collections.Concurrent;
using AgentStudio.Git;
using AgentStudio.Projects;

namespace AgentStudio.Deploy;

/// <summary>
/// AGT-5568: which quick changes that are live at a target are missing in a
/// commit. A deploy of that commit would silently remove them. A change is
/// contained when its card is in the history of the commit, also when it
/// landed there as a new commit.
/// </summary>
public sealed class MissingQuickChanges(DeployStore store, GitService git, ReleaseCardAttributionSource attribution,
    QuickChangeLiveVersion live, ProjectSettingsService settings, TimeProvider clock,
    ILogger<MissingQuickChanges> logger)
{
    private const int RangeWindow = 5000;

    /// <summary>The last commit each change was found in; most later commits descend from it.</summary>
    private readonly ConcurrentDictionary<(string Project, string CardKey), string> _foundIn = new();

    /// <summary>How long a published answer serves reads. It must outlast the pause of a client that asks again.</summary>
    private static readonly TimeSpan AnswerAge = TimeSpan.FromSeconds(90);
    private readonly ConcurrentDictionary<string, Answer> _published = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.Ordinal);

    /// <param name="Missing">The card keys, or null when Studio could not read the commit.</param>
    public sealed record Answer(IReadOnlyList<string>? Missing, DateTimeOffset AtUtc);

    private sealed record LiveChanges(IReadOnlyList<QuickChangeRecord> Changes, IReadOnlySet<string> Switching);

    /// <returns>
    /// The card keys, or null when Studio cannot read the commit although quick
    /// changes are live. The caller must not go on then.
    /// </returns>
    public IReadOnlyList<string>? Read(string project, string target, string commit)
        => Compare(project, target, commit, LiveAt(project, target));

    /// <summary>
    /// The same answer for a read request, which never starts Git (Git facts
    /// D6). The first read of a commit starts one detached comparison and
    /// answers null; a later read gets what it published. The live changes
    /// are part of the key, so a change that goes live is never overlooked.
    /// </summary>
    public Answer? Published(string project, string target, string commit)
    {
        var live = LiveAt(project, target);
        if (live.Changes.Count == 0) return new([], clock.GetUtcNow());
        var key = string.Join('\n', [project, target, commit, .. live.Changes.Select(record =>
            $"{record.CardKey} {record.DeliveryCommit} {record.QuickCommit} {live.Switching.Contains(record.CardKey)}")]);
        if (_published.TryGetValue(key, out var answer) && clock.GetUtcNow() - answer.AtUtc < AnswerAge) return answer;
        // The comparison belongs to no response, so it leaves the read scope.
        using (GitReadRequestGuard.Detach())
        {
            var work = new Task(() => Publish(key, project, target, commit, live));
            if (_running.TryAdd(key, work)) work.Start(TaskScheduler.Default);
        }
        return null;
    }

    private void Publish(string key, string project, string target, string commit, LiveChanges live)
    {
        try
        {
            foreach (var (old, answer) in _published)
                if (clock.GetUtcNow() - answer.AtUtc >= AnswerAge) _published.TryRemove(old, out _);
            _published[key] = new(Compare(project, target, commit, live), clock.GetUtcNow());
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Quick changes of {Project} could not be compared with {Commit}", project, commit);
            _published[key] = new(null, clock.GetUtcNow());
        }
        finally { _running.TryRemove(key, out _); }
    }

    private LiveChanges LiveAt(string project, string target)
    {
        var records = store.ReadQuickChanges(project).Where(record => record.Target == target).ToArray();
        var switching = Switching(project, records);
        // A change that Studio is taking back is meant to go, so it does not hold a deploy.
        return new(records.Where(record => record is { State: QuickChangeStates.Live, Reason: null }
            || record.State == QuickChangeStates.Tested || switching.Contains(record.CardKey)).ToArray(), switching);
    }

    private IReadOnlyList<string>? Compare(string project, string target, string commit, LiveChanges at)
    {
        var (changes, switching) = at;
        if (changes.Count == 0) return [];
        if (git.ResolveRepoRootForProject(project) is not { } repo) return null;
        if (!git.HasCommitObject(repo, commit))
        {
            git.FetchIntegrationBranch(repo, git.ResolveIntegrationBranch(repo, settings.Get(project).IntegrationBranch), CancellationToken.None);
            if (!git.HasCommitObject(repo, commit)) return null;
        }

        var missing = NotIn(project, repo, commit, changes, []);
        if (missing.Count == 0) return [];
        // Without the integration records a contained change can look missing. That holds a
        // deploy, but never lets one through.
        IReadOnlyList<IntegratedCardRecord>? cards = null;
        try { cards = attribution.IntegratedCards(project); }
        catch (ReleaseAttributionUnavailableException exception)
        {
            logger.LogWarning(exception, "Quick changes of {Project} are compared without the integration records", project);
        }
        if (cards is not null) missing = NotIn(project, repo, commit, missing, cards);

        // A person can roll back below a change; then it is not live any more. In the Master of
        // the running Studio a quick change can lie over the served version, so there only its
        // record counts.
        if (missing.Count > 0 && cards is not null
            && (target == QuickMarkTargets.Beta || !live.IsStudio(project))
            && live.Read(project, target) is { } served && git.HasCommitObject(repo, served))
        {
            var gone = NotIn(project, repo, served, missing, cards).Select(record => record.CardKey).ToHashSet();
            missing = missing.Where(record => switching.Contains(record.CardKey) || !gone.Contains(record.CardKey)).ToArray();
        }
        return missing.Select(record => record.CardKey).ToArray();
    }

    /// <summary>
    /// Whether the change is in the history of the commit (AGT-5571); null when
    /// Studio cannot tell now.
    /// </summary>
    public bool? Contains(QuickChangeRecord change, string commit)
    {
        if (git.ResolveRepoRootForProject(change.Project) is not { } repo || !git.HasCommitObject(repo, commit)) return null;
        if (NotIn(change.Project, repo, commit, [change], []).Count == 0) return true;
        try { return NotIn(change.Project, repo, commit, [change], attribution.IntegratedCards(change.Project)).Count == 0; }
        catch (ReleaseAttributionUnavailableException exception)
        {
            logger.LogWarning(exception, "Studio cannot tell yet whether {Commit} contains the quick change of {CardKey}", commit, change.CardKey);
            return null;
        }
    }

    public static string Message(string target, string commit, IReadOnlyList<string> missing)
        => $"Quick changes that are live in {NameOf(target)} are missing in commit {commit[..Math.Min(8, commit.Length)]}: "
            + $"{string.Join(", ", missing)}.";

    public static string Unreadable(string target, string commit)
        => $"Studio could not read commit {commit[..Math.Min(8, commit.Length)]}, so it cannot tell which quick changes "
            + $"that are live in {NameOf(target)} are missing in it.";

    public static string Comparing(string commit)
        => $"Studio still compares commit {commit[..Math.Min(8, commit.Length)]} with the live quick changes. Ask again.";

    private static string NameOf(string target) => QuickReleasePolicy.NameOf(target);

    /// <summary>Changes whose deploy is queued, runs, or just ended well; their record says so a round later.</summary>
    private HashSet<string> Switching(string project, IReadOnlyList<QuickChangeRecord> records)
    {
        var green = records.Where(record => record.State == QuickChangeStates.CheckGreen).ToArray();
        if (green.Length == 0) return [];
        // In the Master of the running Studio the program studio-quick switches, not a deploy.
        if (green[0].Target == QuickMarkTargets.Master && live.IsStudio(project))
            return green.Where(record => record.Job?.State == QuickMasterJobStates.Switching)
                .Select(record => record.CardKey).ToHashSet();
        var releases = store.ReadReleases(project).Where(release => release.Quick is not null).ToArray();
        var active = store.ReadDeployments(project)
            .Where(run => run.State is DeploymentStates.Queued or DeploymentStates.Running or DeploymentStates.Succeeded)
            .Select(run => run.ReleaseId).ToHashSet(StringComparer.Ordinal);
        return green.Where(record => releases.Any(release => release.CommitSha == record.QuickCommit
                && active.Contains(release.Id))).Select(record => record.CardKey).ToHashSet();
    }

    private IReadOnlyList<QuickChangeRecord> NotIn(string project, string repo, string commit,
        IReadOnlyList<QuickChangeRecord> changes, IReadOnlyList<IntegratedCardRecord> cards)
    {
        var ancestors = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Has(string? sha)
        {
            if (sha is null) return false;
            if (!ancestors.TryGetValue(sha, out var has))
                ancestors[sha] = has = git.TryIsAncestor(repo, sha, commit) == true;
            return has;
        }
        return changes.Where(record =>
        {
            var key = (project, record.CardKey);
            if (!(_foundIn.TryGetValue(key, out var known) && Has(known)) && !Has(record.DeliveryCommit)
                && !Has(record.QuickCommit) && !Landed(repo, commit, record, cards)) return true;
            _foundIn[key] = commit;
            return false;
        }).ToArray();
    }

    private bool Landed(string repo, string commit, QuickChangeRecord record, IReadOnlyList<IntegratedCardRecord> cards)
    {
        var start = record.BaseCommit is { } live && git.HasCommitObject(repo, live) ? live : null;
        // Only a subject names the card a commit belongs to. A body can mention others.
        var range = git.ListRangeCommits(repo, commit, start, RangeWindow)
            .Select(item => item with { Message = item.Message.Split('\n', 2)[0] }).ToArray();
        IntegratedCardRecord[] card = [new(record.CardKey, "", [], ""), .. cards.Where(item =>
            string.Equals(item.Key, record.CardKey, StringComparison.OrdinalIgnoreCase))];
        return InstanceRangeCards.Map(range, commit, card).Count > 0;
    }
}
