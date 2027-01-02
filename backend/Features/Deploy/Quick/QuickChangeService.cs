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
    TaskScannerService scanner, GitService git, ProjectSettingsService settings, ProjectFaultRates rates,
    TimeProvider clock, ILogger<QuickChangeService> logger)
{
    /// <summary>How long a delivery that Git cannot read yet is retried before the change is refused.</summary>
    internal static readonly TimeSpan RetryFor = TimeSpan.FromMinutes(30);

    /// <summary>The completion route moves the card shortly before it records the delivery.</summary>
    internal static readonly TimeSpan RecordGrace = TimeSpan.FromMinutes(2);

    private const string CodedAgain = "The card was coded again before Studio could prepare the quick change.";

    private readonly object _gate = new();

    /// <summary>
    /// Since when a waiting change fits. It could not start before, so its tries
    /// count from here. After a restart they start again.
    /// </summary>
    private readonly Dictionary<(string Project, string CardKey), DateTime> _fitsSince = [];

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

    internal QuickChangeRecord? PanelRecord(string project, string cardKey)
    {
        var record = Record(project, cardKey);
        if (record is not { State: QuickChangeStates.Tested, Target: QuickMarkTargets.Master, InBeta: null }) return record;
        return record with
        {
            WaitForBeta = record.Live?.ReleaseId is not null && !live.IsStudio(record.Project) && deploy.DeclaresBeta(record.Project),
        };
    }

    /// <summary>Why <paramref name="card"/> may not go to <paramref name="target"/> as a quick change; null when it may.</summary>
    public string? Refusal(TaskInfo card, string target)
    {
        if (TaskModes.Normalize(card.Mode) != TaskModes.Coding || TaskKinds.IsDecision(card.Kind))
            return "Only a coding card can be a quick change.";
        return TargetProblem(card.ProjectName, target);
    }

    internal string? TargetProblem(string project, string target)
        => TargetRefusal(project, target) ?? (live.Read(project, target) is null ? NoLiveVersion(target) : null);

    internal IReadOnlyList<TaskInfo> MarkedCards(string project)
        => scanner.GetResidentIdentityFacts().Where(card => card.ProjectName == project && card.Quick is not null && card.State != TaskStates.Archive).ToArray();

    internal bool StillLive(QuickChangeRecord root, IReadOnlyList<(QuickChangeRecord Record, string Reason)> stack,
        IReadOnlyList<QuickChangeRecord> records)
    {
        var tip = live.Read(root.Project, root.Target);
        if (!QuickRollback.ContainsTip(stack, tip)) return false;
        // The host can already be changing the tip before the next record becomes live.
        return !records.Any(next => next.Target == root.Target && next.State == QuickChangeStates.CheckGreen
            && string.Equals(next.BaseCommit, tip, StringComparison.OrdinalIgnoreCase)
            && (next.Job?.State == QuickMasterJobStates.Switching
                || next.QuickCommit is { } commit && deploy.QuickSwitch(next.Project, next.CardKey, commit) is { } queued
                    && DeploymentStates.IsActive(queued.Run.State)));
    }

    /// <summary>
    /// AGT-5568: ends a change that waits, because its mark is being
    /// removed. False when the change does not wait. A repeat after a failed
    /// write of the card succeeds as well.
    /// </summary>
    public bool CancelWaiting(TaskInfo card)
    {
        if (Record(card.ProjectName, KeyOf(card)) is not { } record) return false;
        return IsCancelled(record) || record.State == QuickChangeStates.Waiting
            && store.SaveQuickChange(record with
            {
                State = QuickChangeStates.Refused, Reason = QuickChangePlaces.Cancelled,
                States = [.. record.States, new(QuickChangeStates.Refused, Now)],
            }, stored => stored?.State == QuickChangeStates.Waiting);
    }

    private static bool IsCancelled(QuickChangeRecord record)
        => record is { State: QuickChangeStates.Refused, Reason: QuickChangePlaces.Cancelled };

    /// <summary>
    /// Prepares every marked card whose delivery is recorded and that has no
    /// record yet, after the changes that wait, oldest first.
    /// </summary>
    public void PrepareDelivered(CancellationToken ct = default)
    {
        lock (_gate)
        {
            foreach (var project in scanner.ScanAllAutomationJobsWithArchive().Where(card => card.Quick is not null)
                         .GroupBy(card => card.ProjectName, StringComparer.OrdinalIgnoreCase))
            {
                var records = store.ReadQuickChanges(project.Key).ToDictionary(record => record.CardKey, StringComparer.OrdinalIgnoreCase);
                var open = project.Select(card => (Card: card, Record: records.GetValueOrDefault(KeyOf(card))))
                    .Where(item => item.Record is null ? item.Card.State != TaskStates.Archive
                        : item.Record.State == QuickChangeStates.Waiting)
                    .OrderBy(item => item.Record?.States[0].AtUtc ?? DateTime.MaxValue).ThenBy(item => item.Card.EnteredLaneAt);
                // A waiting change that Git cannot read yet keeps its place, so that no younger one takes it.
                var held = new Dictionary<string, int>(StringComparer.Ordinal);
                var rate = new Lazy<decimal>(() => rates.Read(project.Key).Share);
                var holdLine = new Lazy<int>(() => deploy.DeploySettings(project.Key)?.QuickChangeHoldLine
                    ?? QuickChangeLimits.Default.HoldLine);
                foreach (var (card, waiting) in open)
                {
                    ct.ThrowIfCancellationRequested();
                    var target = card.Quick!.Target;
                    try
                    {
                        var percent = QuickChangePlaces.Percent(rate.Value, 1 + held.GetValueOrDefault(target)
                            + QuickChangePlaces.Open(store.ReadQuickChanges(project.Key), target));
                        var waitReason = percent < holdLine.Value ? QuickChangePlaces.Waiting(target, percent) : null;
                        DateTime? fitsSince = null;
                        if (waiting is not null)
                        {
                            var key = (project.Key, waiting.CardKey);
                            if (waitReason is not null && card.State != TaskStates.Archive)
                            {
                                _fitsSince.Remove(key);
                                if (waiting.Reason != waitReason)
                                    store.SaveQuickChange(waiting with { Reason = waitReason },
                                        stored => stored?.State == QuickChangeStates.Waiting);
                                continue;
                            }
                            if (_fitsSince.TryAdd(key, Now)) logger.LogInformation(
                                "quick-change card={CardKey} target={Target} fits again: {Percent} percent", waiting.CardKey, target, percent);
                            fitsSince = _fitsSince[key];
                            held[target] = held.GetValueOrDefault(target) + 1;
                        }
                        if ((waiting is null ? Prepare(card, waitReason, null, ct)
                                : StartRefusal(card) ?? Prepare(card, waitReason, fitsSince, ct))
                            is not { } record) continue;
                        if (waiting is not null)
                        {
                            held[target]--;
                            _fitsSince.Remove((project.Key, waiting.CardKey));
                            record = record with { States = [.. waiting.States, .. record.States] };
                        }
                        // The mark can be removed during the preparation. Then the change stays cancelled.
                        if (!store.SaveQuickChange(record, stored => stored?.State == waiting?.State)) continue;
                        logger.LogInformation(
                            "quick-change card={CardKey} target={Target} state={State} quickCommit={QuickCommit} base={BaseCommit} reason={Reason}",
                            record.CardKey, record.Target, record.State, record.QuickCommit, record.BaseCommit, record.Reason);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        logger.LogWarning(exception, "Quick change of {CardKey} could not be prepared; the next round tries again", KeyOf(card));
                    }
                }
            }
        }
    }

    /// <summary>Ends a waiting change whose card moved on, so that it never holds a place.</summary>
    private QuickChangeRecord? StartRefusal(TaskInfo card)
    {
        if (card.State == TaskStates.Archive)
            return Refused(card, null, null, "The card was archived while the change was waiting.");
        return ReviewSubjectStore.Read(card.FolderPath) is null && !IsPastCoding(card)
            ? Refused(card, null, null, CodedAgain) : null;
    }

    /// <summary>The finished record, or null while the delivery is not there or cannot be read yet.</summary>
    /// <param name="waitReason">Set when the live version would not be sure enough; the change then waits before anything is committed.</param>
    /// <param name="fitsSince">For a change that waited: when it could start at the earliest.</param>
    private QuickChangeRecord? Prepare(TaskInfo card, string? waitReason, DateTime? fitsSince, CancellationToken ct)
    {
        var target = card.Quick!.Target;
        var subject = ReviewSubjectStore.Read(card.FolderPath);
        var repo = git.ResolveRepoRootForProject(card.ProjectName);
        var delivery = subject?.ResultSha ?? LocalDelivery(card, repo);
        if (delivery is null)
            return IsPastCoding(card) && Now - card.EnteredLaneAt.ToUniversalTime() > RecordGrace
                ? Refused(card, null, null, "Studio found no delivered commit for this card.") : null;

        // A run that started after an earlier delivery hands over only its own part of the change.
        if (File.Exists(ReviewSubjectStore.PathFor(card.FolderPath) + ".invalidated"))
            return Refused(card, delivery, null, CodedAgain);
        if (TargetRefusal(card.ProjectName, target) is { } off) return Refused(card, delivery, null, off);

        var deliveredAt = subject?.CompletedAtUtc.UtcDateTime ?? card.EnteredLaneAt.ToUniversalTime();
        if (fitsSince > deliveredAt) deliveredAt = fitsSince.Value;
        QuickChangeRecord? LaterOr(string reason, string? baseCommit = null)
            => Now - deliveredAt > RetryFor ? Refused(card, delivery, baseCommit, reason) : null;

        if (repo is null) return LaterOr("Studio could not find the repository of the project.");
        var configured = subject?.IntegrationBranch ?? card.IntegrationBranch;
        var branch = git.ResolveIntegrationBranch(repo, string.IsNullOrWhiteSpace(configured)
            ? settings.Get(card.ProjectName).IntegrationBranch : TaskIntegrationBranch.Name(configured));
        if (!FetchDelivery(card, repo, branch, delivery, ct))
            return LaterOr("Studio could not read the delivered change from Git.");
        var range = git.ReadQuickChangeRange(repo, branch, subject?.BaseSha, delivery);
        if (range.Refusal is { } unusable) return Refused(card, delivery, null, unusable);
        var settingsForTarget = deploy.DeploySettings(card.ProjectName);
        var scope = target == QuickMarkTargets.Master && settingsForTarget?.IsStudio == true
            ? settingsForTarget.QuickScope : QuickScopes.Interface;
        var verdict = QuickChangePolicy.Evaluate(range.Changes, scope,
            path => git.QuickChangedLines(repo, range.Base!, delivery, path),
            () => git.QuickRouteSources(repo, range.Base!, delivery));
        if (!verdict.Allowed) return Refused(card, delivery, null, string.Join(" ", verdict.Reasons));
        var server = QuickChangePolicy.UsesServer(range.Changes);
        if (server && store.ReadQuickChanges(card.ProjectName).Any(QuickMasterPolicy.HoldsServer))
            waitReason = "Another server change is waiting for its full check or rollback.";
        if (waitReason is not null) return NewRecord(card, delivery, null, null, QuickChangeStates.Waiting, waitReason) with { Server = server };

        if (live.Read(card.ProjectName, target) is not { } served) return Refused(card, delivery, null, NoLiveVersion(target));
        if (git.GetBranchTip(repo, served) is not { } baseCommit || !git.HasCommitObject(repo, baseCommit))
            return LaterOr($"Studio could not read the version that is live on {QuickReleasePolicy.NameOf(target)} from Git.", served);
        var replay = git.ReplayQuickChange(repo, range.Base!, delivery, baseCommit, $"{KeyOf(card)}: {card.Title}");
        switch (replay.Outcome)
        {
            case PlatformCommitReplayOutcome.Conflict:
                return Refused(card, delivery, baseCommit,
                    $"The change does not fit on the version that is live on {QuickReleasePolicy.NameOf(target)}: "
                    + $"{string.Join(", ", replay.ConflictedFiles)} differs there.");
            case PlatformCommitReplayOutcome.AlreadyApplied:
                return Refused(card, delivery, baseCommit, $"The change is already live on {QuickReleasePolicy.NameOf(target)}.");
            case PlatformCommitReplayOutcome.Failed:
                logger.LogWarning("Quick change of {CardKey} could not be replayed: {Error}", KeyOf(card), replay.Error);
                return LaterOr("Studio could not put the change on top of the live version.", baseCommit);
        }

        // Git may carry an edit over to the path the live version uses for a
        // file that was moved since, so the rule also holds for the result.
        var quick = replay.ReplayedSha!;
        var paths = git.ChangedPathsBetween(repo, baseCommit, quick, []);
        var result = QuickChangePolicy.Evaluate(paths, scope,
            path => git.QuickChangedLines(repo, baseCommit, quick, path),
            () => git.QuickRouteSources(repo, baseCommit, quick));
        if (!result.Allowed) return Refused(card, delivery, baseCommit, string.Join(" ", result.Reasons));
        if (server != QuickChangePolicy.UsesServer(paths))
            return Refused(card, delivery, baseCommit, "The replay changed the kind of quick change.");
        if (!string.Equals(live.Read(card.ProjectName, target), served, StringComparison.OrdinalIgnoreCase))
            return Refused(card, delivery, baseCommit,
                $"Another version went live on {QuickReleasePolicy.NameOf(target)} while Studio prepared the quick change.");
        if (git.KeepQuickCommit(repo, KeyOf(card), quick) is { } error)
        {
            logger.LogWarning("Quick commit of {CardKey} could not be kept: {Error}", KeyOf(card), error);
            return LaterOr("Studio could not store the quick commit in the repository.", baseCommit);
        }
        return NewRecord(card, delivery, quick, baseCommit, QuickChangeStates.Prepared, null) with
        {
            Server = server,
            ServerBase = server ? live.ServerVersion(card.ProjectName) : null,
            AlsoInterface = server && paths!.Any(change => !QuickChangePolicy.IsServer(change.Path)),
        };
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
            QuickChangeModes.Beta => QuickReleasePolicy.NotToMaster,
            _ => QuickReleasePolicy.Off,
        };

    private static string NoLiveVersion(string target)
        => $"Studio knows no live version on {QuickReleasePolicy.NameOf(target)}, so there is nothing to put a quick change on.";

    internal static string KeyOf(TaskInfo card) => string.IsNullOrWhiteSpace(card.Key) ? card.Id : card.Key;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private QuickChangeRecord Refused(TaskInfo card, string? delivery, string? baseCommit, string reason)
        => NewRecord(card, delivery, null, baseCommit, QuickChangeStates.Refused, reason);

    private QuickChangeRecord NewRecord(TaskInfo card, string? delivery, string? quick, string? baseCommit,
        string state, string? reason)
        => new(card.ProjectName, KeyOf(card), card.Quick!.Target, delivery, quick, baseCommit, state, reason,
            [new(state, Now)]) { MarkedBy = card.Quick.By };
}

/// <summary>
/// Looks for delivered quick changes, begins their short check, and moves the
/// checked ones on to Beta or Master and back; the first round after a restart picks up
/// what is open.
/// </summary>
public sealed class QuickChangeWorker(QuickChangeService quick, QuickCheckService checks, QuickChangeLiveService live,
    QuickMasterService master, TaskScannerService scanner, ILogger<QuickChangeWorker> logger) : BackgroundService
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
                master.Advance();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Quick change round failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
