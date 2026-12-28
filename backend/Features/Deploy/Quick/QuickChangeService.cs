using AgentStudio.Git;
using AgentStudio.Integration;
using AgentStudio.Projects;
using AgentStudio.Review;

namespace AgentStudio.Deploy;

/// <summary>
/// AGT-5565: decides whether a card may carry the quick mark and, once its
/// coding run has delivered, puts only its change on top of the live version.
/// It never touches the card, so review and integration go on unchanged.
/// </summary>
public sealed class QuickChangeService(DeployService deploy, DeployStore store, QuickChangeLiveVersion live,
    TaskScannerService scanner, GitService git, ProjectSettingsService settings, TimeProvider clock,
    ILogger<QuickChangeService> logger)
{
    /// <summary>How long a delivery that Git cannot read yet is retried before the change is refused.</summary>
    internal static readonly TimeSpan RetryFor = TimeSpan.FromMinutes(30);

    /// <summary>The completion route moves the card shortly before it records the delivery.</summary>
    internal static readonly TimeSpan RecordGrace = TimeSpan.FromMinutes(2);

    internal const string Waits = "Five quick changes are still being tested.";
    internal const string Cancelled = "The quick mark was removed before the change started.";

    private readonly object _gate = new();

    /// <summary>Held only to compare and write a record, so removing a mark never waits for Git.</summary>
    private readonly object _recordGate = new();

    /// <summary>When a waiting change got its place. After a restart its time to retry begins again.</summary>
    private readonly Dictionary<string, DateTime> _placeSince = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The records of a project, newest first; null for an unknown project.</summary>
    public IReadOnlyList<QuickChangeRecord>? Records(string project)
        => deploy.ResolveDeploySettingsProject(project) is { } name
            ? store.ReadQuickChanges(name).Reverse().OrderByDescending(record => record.States[0].AtUtc).ToArray()
            : null;

    /// <summary>The record of one card; null when the project or the record does not exist.</summary>
    public QuickChangeRecord? Record(string project, string cardKey)
        => deploy.ResolveDeploySettingsProject(project) is { } name
            ? store.ReadQuickChanges(name).FirstOrDefault(record =>
                string.Equals(record.CardKey, cardKey, StringComparison.OrdinalIgnoreCase))
            : null;

    /// <summary>Why <paramref name="card"/> may not go to <paramref name="target"/> as a quick change; null when it may.</summary>
    public string? Refusal(TaskInfo card, string target)
    {
        if (TaskModes.Normalize(card.Mode) != TaskModes.Coding || TaskKinds.IsDecision(card.Kind))
            return "Only a coding card can be a quick change.";
        return TargetRefusal(card.ProjectName, target)
            ?? (live.Read(card.ProjectName, target) is null ? NoLiveVersion(target) : null);
    }

    /// <summary>
    /// Prepares every marked card whose delivery is recorded and that has no
    /// record yet. Changes that wait for a place come first, oldest first.
    /// </summary>
    public void PrepareDelivered(CancellationToken ct = default)
    {
        lock (_gate)
        {
            var marked = scanner.ScanAllAutomationJobs().Where(card => card.Quick is not null)
                .ToLookup(card => card.ProjectName, StringComparer.OrdinalIgnoreCase);
            foreach (var project in scanner.GetWatchPaths().Select(entry => entry.Name)
                         .Concat(marked.Select(cards => cards.Key)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    Prepare(project, marked[project], ct);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Quick changes of {Project} could not be prepared; the next round tries again", project);
                }
            }
        }
    }

    private void Prepare(string project, IEnumerable<TaskInfo> marked, CancellationToken ct)
    {
        var records = store.ReadQuickChanges(project);
        // A place that a waiting change could not use yet stays its place, so no later one overtakes it.
        var kept = new List<string>();
        bool HasPlace(string target) => store.ReadQuickChanges(project)
            .Count(record => record.Target == target && QuickChangeStates.IsOpen(record.State))
            + kept.Count(item => item == target) < QuickChangePolicy.MaxOpen;

        var waiting = records.Where(record => record.State == QuickChangeStates.Waiting)
            .OrderBy(record => record.States[0].AtUtc).ToArray();
        if (waiting.Length > 0)
        {
            // The normal way goes on meanwhile, so the card can be in the archive already.
            var cards = scanner.ScanAllJobsWithArchive()
                .Where(card => string.Equals(card.ProjectName, project, StringComparison.OrdinalIgnoreCase))
                .ToLookup(KeyOf, StringComparer.OrdinalIgnoreCase);
            foreach (var record in waiting)
            {
                if (cards[record.CardKey].FirstOrDefault() is not { } card) continue;
                if (card.Quick?.Target != record.Target) CancelWaiting(card);
                else if (HasPlace(record.Target) && !TryPrepare(card, record, HasPlace, ct)) kept.Add(record.Target);
            }
        }
        var known = records.Select(record => record.CardKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var card in marked.Where(card => !known.Contains(KeyOf(card)))) TryPrepare(card, null, HasPlace, ct);
    }

    /// <returns>Whether the change has a new record; false while the next round has to try again.</returns>
    private bool TryPrepare(TaskInfo card, QuickChangeRecord? waiting, Func<string, bool> hasPlace, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (Prepare(card, waiting, hasPlace, ct) is not { } record) return false;
            lock (_recordGate)
            {
                if (waiting is not null)
                {
                    _placeSince.Remove(PlaceKey(card));
                    // The mark can be removed while Studio works on the commit.
                    if (Record(card.ProjectName, record.CardKey)?.State != QuickChangeStates.Waiting) return true;
                    record = record with { States = [.. waiting.States, .. record.States] };
                }
                store.SaveQuickChange(record);
            }
            logger.LogInformation(
                "quick-change card={CardKey} target={Target} state={State} quickCommit={QuickCommit} base={BaseCommit} reason={Reason}",
                record.CardKey, record.Target, record.State, record.QuickCommit, record.BaseCommit, record.Reason);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Quick change of {CardKey} could not be prepared; the next round tries again", KeyOf(card));
            return false;
        }
    }

    /// <summary>
    /// Ends the quick change of a card that still waits for a place, before its
    /// mark is removed. Repeating it after a failed removal is the same.
    /// </summary>
    /// <returns>False when the card has no change that waits.</returns>
    public bool CancelWaiting(TaskInfo card)
    {
        lock (_recordGate)
        {
            if (Record(card.ProjectName, KeyOf(card)) is not { } record) return false;
            if (record is { State: QuickChangeStates.Refused, Reason: Cancelled }) return true;
            if (record.State != QuickChangeStates.Waiting) return false;
            store.SaveQuickChange(record with
            {
                State = QuickChangeStates.Refused, Reason = Cancelled,
                States = [.. record.States, new(QuickChangeStates.Refused, Now)],
            });
            logger.LogInformation("quick-change card={CardKey} target={Target} cancelled while it waited", record.CardKey, record.Target);
            return true;
        }
    }

    /// <summary>The finished record, or null while the delivery is not there or cannot be read yet.</summary>
    private QuickChangeRecord? Prepare(TaskInfo card, QuickChangeRecord? waiting, Func<string, bool> hasPlace, CancellationToken ct)
    {
        var target = card.Quick!.Target;
        var subject = ReviewSubjectStore.Read(card.FolderPath);
        var repo = git.ResolveRepoRootForProject(card.ProjectName);
        var delivery = subject?.ResultSha ?? waiting?.DeliveryCommit ?? LocalDelivery(card, repo);
        if (delivery is null)
            return IsPastCoding(card) && Now - card.EnteredLaneAt.ToUniversalTime() > RecordGrace
                ? Refused(card, null, null, "Studio found no delivered commit for this card.") : null;

        // A run that started after an earlier delivery hands over only its own part of the change.
        if (File.Exists(ReviewSubjectStore.PathFor(card.FolderPath) + ".invalidated"))
            return Refused(card, delivery, null,
                "The card was coded again before Studio could prepare the quick change.");
        if (TargetRefusal(card.ProjectName, target) is { } off) return Refused(card, delivery, null, off);

        var deliveredAt = subject?.CompletedAtUtc.UtcDateTime ?? card.EnteredLaneAt.ToUniversalTime();
        var retrySince = waiting is null ? deliveredAt : PlaceSince(card);
        QuickChangeRecord? LaterOr(string reason, string? baseCommit = null)
            => Now - retrySince > RetryFor ? Refused(card, delivery, baseCommit, reason) : null;

        if (repo is null) return LaterOr("Studio could not find the repository of the project.");
        var configured = subject?.IntegrationBranch ?? card.IntegrationBranch;
        var branch = git.ResolveIntegrationBranch(repo, string.IsNullOrWhiteSpace(configured)
            ? settings.Get(card.ProjectName).IntegrationBranch : TaskIntegrationBranch.Name(configured));
        if (!FetchDelivery(card, repo, branch, delivery, ct))
            return LaterOr("Studio could not read the delivered change from Git.");
        var range = git.ReadQuickChangeRange(repo, branch, subject?.BaseSha, delivery);
        if (range.Refusal is { } unusable) return Refused(card, delivery, null, unusable);
        var verdict = QuickChangePolicy.Evaluate(range.Changes);
        if (!verdict.Allowed) return Refused(card, delivery, null, string.Join(" ", verdict.Reasons));

        if (waiting is null && !hasPlace(target)) return NewRecord(card, delivery, null, null, QuickChangeStates.Waiting, Waits);

        if (live.Read(card.ProjectName, target) is not { } served) return Refused(card, delivery, null, NoLiveVersion(target));
        if (git.GetBranchTip(repo, served) is not { } baseCommit || !git.HasCommitObject(repo, baseCommit))
            return LaterOr($"Studio could not read the version that is live on {NameOf(target)} from Git.", served);
        var replay = git.ReplayQuickChange(repo, range.Base!, delivery, baseCommit, $"{KeyOf(card)}: {card.Title}");
        switch (replay.Outcome)
        {
            case PlatformCommitReplayOutcome.Conflict:
                return Refused(card, delivery, baseCommit,
                    $"The change does not fit on the version that is live on {NameOf(target)}: "
                    + $"{string.Join(", ", replay.ConflictedFiles)} differs there.");
            case PlatformCommitReplayOutcome.AlreadyApplied:
                return Refused(card, delivery, baseCommit, $"The change is already live on {NameOf(target)}.");
            case PlatformCommitReplayOutcome.Failed:
                logger.LogWarning("Quick change of {CardKey} could not be replayed: {Error}", KeyOf(card), replay.Error);
                return LaterOr("Studio could not put the change on top of the live version.", baseCommit);
        }

        // Git may carry an edit over to the path the live version uses for a
        // file that was moved since, so the rule also holds for the result.
        var quick = replay.ReplayedSha!;
        var result = QuickChangePolicy.Evaluate(git.ChangedPathsBetween(repo, baseCommit, quick, []));
        if (!result.Allowed) return Refused(card, delivery, baseCommit, string.Join(" ", result.Reasons));
        if (!string.Equals(live.Read(card.ProjectName, target), served, StringComparison.OrdinalIgnoreCase))
            return Refused(card, delivery, baseCommit,
                $"Another version went live on {NameOf(target)} while Studio prepared the quick change.");
        if (git.KeepQuickCommit(repo, KeyOf(card), quick) is { } error)
        {
            logger.LogWarning("Quick commit of {CardKey} could not be kept: {Error}", KeyOf(card), error);
            return LaterOr("Studio could not store the quick commit in the repository.", baseCommit);
        }
        return NewRecord(card, delivery, quick, baseCommit, QuickChangeStates.Prepared, null);
    }

    private static string PlaceKey(TaskInfo card) => card.ProjectName + "/" + KeyOf(card);

    private DateTime PlaceSince(TaskInfo card)
    {
        if (!_placeSince.TryGetValue(PlaceKey(card), out var since)) _placeSince[PlaceKey(card)] = since = Now;
        return since;
    }

    private bool FetchDelivery(TaskInfo card, string repo, string branch, string delivery, CancellationToken ct)
    {
        // The merge base is only right against the published integration branch.
        if (!git.FetchIntegrationBranch(repo, branch, ct).Success) return false;
        if (git.HasCommitObject(repo, delivery)) return true;
        var source = DeliveryRefResolver.Resolve(card.Id, card.FolderPath);
        return source.IsRemote && git.FetchFencedDeliveryForInspection(repo, source.Ref, delivery, ct) is null;
    }

    /// <summary>A run on this machine leaves its delivery on the task branch and records no review subject.</summary>
    private string? LocalDelivery(TaskInfo card, string? repo)
        => repo is not null && IsPastCoding(card) && Now - card.EnteredLaneAt.ToUniversalTime() > RecordGrace
            ? git.GetBranchTip(repo, WorktreeTaskLifecycle.BranchFor(card.Id)) : null;

    private static bool IsPastCoding(TaskInfo card)
        => card.State is TaskStates.AutoReview or TaskStates.HumanReview or TaskStates.Completed;

    private string? TargetRefusal(string project, string target)
        => deploy.DeploySettings(project)?.QuickChanges switch
        {
            QuickChangeModes.BetaAndMaster => null,
            QuickChangeModes.Beta when target == QuickMarkTargets.Beta => null,
            QuickChangeModes.Beta => "Quick changes of this application may only go to Beta.",
            _ => QuickReleasePolicy.Off,
        };

    private static string NoLiveVersion(string target)
        => $"Studio knows no live version on {NameOf(target)}, so there is nothing to put a quick change on.";

    private static string NameOf(string target) => target == QuickMarkTargets.Master ? "Master" : "Beta";

    private static string KeyOf(TaskInfo card) => string.IsNullOrWhiteSpace(card.Key) ? card.Id : card.Key;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private QuickChangeRecord Refused(TaskInfo card, string? delivery, string? baseCommit, string reason)
        => NewRecord(card, delivery, null, baseCommit, QuickChangeStates.Refused, reason);

    private QuickChangeRecord NewRecord(TaskInfo card, string? delivery, string? quick, string? baseCommit,
        string state, string? reason)
        => new(card.ProjectName, KeyOf(card), card.Quick!.Target, delivery, quick, baseCommit, state, reason,
            [new(state, Now)]);
}

/// <summary>
/// Looks for delivered quick changes, begins their short check, and moves the
/// checked ones on to Beta and back; the first round after a restart picks up
/// what is open.
/// </summary>
public sealed class QuickChangeWorker(QuickChangeService quick, QuickCheckService checks, QuickChangeLiveService live,
    TaskScannerService scanner, ILogger<QuickChangeWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                quick.PrepareDelivered(stoppingToken);
                checks.StartOpen(stoppingToken);
                live.Advance(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Quick change round failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
