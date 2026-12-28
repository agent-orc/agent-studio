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

    private readonly object _gate = new();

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

    /// <summary>Prepares every marked card whose delivery is recorded and that has no record yet.</summary>
    public void PrepareDelivered(CancellationToken ct = default)
    {
        lock (_gate)
        {
            foreach (var project in scanner.ScanAllAutomationJobs().Where(card => card.Quick is not null)
                         .GroupBy(card => card.ProjectName, StringComparer.OrdinalIgnoreCase))
            {
                var known = store.ReadQuickChanges(project.Key).Select(record => record.CardKey)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var card in project.Where(card => !known.Contains(KeyOf(card))))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (Prepare(card, ct) is not { } record) continue;
                        store.SaveQuickChange(record);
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

    /// <summary>The finished record, or null while the delivery is not there or cannot be read yet.</summary>
    private QuickChangeRecord? Prepare(TaskInfo card, CancellationToken ct)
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
            return Refused(card, delivery, null,
                "The card was coded again before Studio could prepare the quick change.");
        if (TargetRefusal(card.ProjectName, target) is { } off) return Refused(card, delivery, null, off);

        var deliveredAt = subject?.CompletedAtUtc.UtcDateTime ?? card.EnteredLaneAt.ToUniversalTime();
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
        var verdict = QuickChangePolicy.Evaluate(range.Changes);
        if (!verdict.Allowed) return Refused(card, delivery, null, string.Join(" ", verdict.Reasons));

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
