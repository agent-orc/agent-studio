using System.Collections.Concurrent;
using AgentStudio.Git;
using AgentStudio.Projects;

namespace AgentStudio.Deploy;

/// <param name="CardKeys">The cards of the live quick changes that the commit lacks, oldest first.</param>
/// <param name="Error">Why Studio cannot say it. A caller then waits or refuses, it never goes on.</param>
public sealed record MissingQuickChanges(IReadOnlyList<string> CardKeys, string? Error = null)
{
    public static readonly MissingQuickChanges None = new([]);
}

/// <summary>
/// AGT-5568: which quick changes that are live at a target are missing in a
/// commit. A large deploy of such a commit would silently remove them. A change
/// is contained when its delivery, its quick commit or the commits of its card
/// are in the history of the commit.
/// </summary>
public sealed class QuickChangeContainment(DeployStore store, GitService git, ReleaseCardAttributionSource attribution,
    TimeProvider clock)
{
    private const int RangeWindow = 5000;

    /// <summary>
    /// A contained change stays contained, because commits never change. That one
    /// is missing is read again after this time: the record that names the commits
    /// of a card can come later than the commits.
    /// </summary>
    internal static readonly TimeSpan ReadAgainAfter = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<(string Change, string Commit), (bool Contained, DateTimeOffset At)> _known = new();

    /// <param name="project">The name under which Studio stores the records of the project.</param>
    public MissingQuickChanges Read(string project, string target, string commit)
    {
        var live = LiveAt(project, target);
        if (live.Length == 0) return MissingQuickChanges.None;
        var open = live.Where(change => !IsKnown(change, commit, contained: true)).ToArray();
        if (open.Length == 0) return MissingQuickChanges.None;
        if (open.All(change => IsKnown(change, commit, contained: false)))
            return new(open.Select(change => change.CardKey).ToArray());

        if (git.ResolveRepoRootForProject(project) is not { } repo || !git.HasCommitObject(repo, commit))
            return new([], $"Studio cannot read commit {commit} from Git, so it cannot tell whether a live quick change is missing there.");
        var missing = open.Where(change => !InHistory(repo, change, commit)).ToArray();
        try
        {
            if (missing.Length > 0)
            {
                var cards = attribution.IntegratedCards(project);
                missing = missing.Where(change => !LandedAsNewCommit(repo, change, commit, cards)).ToArray();
            }
        }
        catch (ReleaseAttributionUnavailableException exception)
        {
            return new(missing.Select(change => change.CardKey).ToArray(),
                $"Studio cannot tell whether a live quick change is missing: {exception.Message}");
        }
        var now = clock.GetUtcNow();
        foreach (var change in open) _known[Key(change, commit)] = (!missing.Contains(change), now);
        return new(missing.Select(change => change.CardKey).ToArray());
    }

    /// <summary>
    /// The changes a deploy to the target could remove. A tested change is still
    /// live there. A checked change counts once its switch is queued, because the
    /// large deploy would run after it.
    /// </summary>
    private QuickChangeRecord[] LiveAt(string project, string target)
    {
        var changes = store.ReadQuickChanges(project).Where(change => change.Target == target).ToArray();
        var switching = changes.Any(change => change.State == QuickChangeStates.CheckGreen) ? Switching(project) : [];
        return changes.Where(change => change.State is QuickChangeStates.Live or QuickChangeStates.Tested
            || change.State == QuickChangeStates.CheckGreen && change.QuickCommit is { } quick && switching.Contains(quick)).ToArray();
    }

    private HashSet<string> Switching(string project)
    {
        var running = store.ReadDeployments(project)
            .Where(run => run.State is not (DeploymentStates.Failed or DeploymentStates.Cancelled))
            .Select(run => run.ReleaseId).ToHashSet(StringComparer.Ordinal);
        return store.ReadReleases(project).Where(release => release.Quick is not null && running.Contains(release.Id))
            .Select(release => release.CommitSha).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private bool InHistory(string repo, QuickChangeRecord change, string commit)
        => new[] { change.DeliveryCommit, change.QuickCommit }.OfType<string>()
            .Any(own => git.TryIsAncestor(repo, own, commit) == true);

    /// <summary>Only commits that the delivery did not have yet count, so an earlier part of the same card does not.</summary>
    private bool LandedAsNewCommit(string repo, QuickChangeRecord change, string commit, IReadOnlyList<IntegratedCardRecord> cards)
    {
        var start = change.DeliveryCommit is { } delivery && git.HasCommitObject(repo, delivery) ? delivery : change.BaseCommit;
        if (start is null) return false;
        var card = cards.FirstOrDefault(item => string.Equals(item.Key, change.CardKey, StringComparison.OrdinalIgnoreCase))
            ?? new(change.CardKey, change.CardKey, [], "");
        return InstanceRangeCards.Map(git.ListRangeCommits(repo, commit, start, RangeWindow), commit, [card]).Count > 0;
    }

    private bool IsKnown(QuickChangeRecord change, string commit, bool contained)
        => _known.TryGetValue(Key(change, commit), out var known) && known.Contained == contained
            && (contained || clock.GetUtcNow() - known.At < ReadAgainAfter);

    private static (string, string) Key(QuickChangeRecord change, string commit)
        => ((change.QuickCommit ?? change.CardKey).ToLowerInvariant(), commit.ToLowerInvariant());
}
