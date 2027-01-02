using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using AgentStudio.Cli;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Runner;

namespace AgentStudio.Tasks;

/// <summary>
/// Collects everything that can change the body of a board read
/// (<c>GET /api/tasks/</c>, <c>GET /api/tasks/grouped</c>) into one cache
/// token. <see cref="BoardReadValidator"/> turns that token into the entity
/// tag; this class owns the question the tag has to answer correctly:
/// <i>could this response differ from the one the client already holds?</i>
///
/// <para><b>Completeness is the whole contract.</b> A part that is missing here
/// does not merely cost performance - it serves a client a
/// <c>304 Not Modified</c> for a board that did move. So every input the two
/// endpoints read is represented, and where an input has no version of its own,
/// the value it produces is folded directly:</para>
/// <list type="bullet">
/// <item><description><b>Task index</b> - <c>TaskScannerService.SnapshotGeneration</c>.
/// Covers <c>task.json</c> semantics, lane membership, folder structure, and
/// everything the lane sort orders by. Inside a board read this is the pinned
/// generation the task cards are built from (AGT-3088). The separately
/// published dependency graph has its own generation in the signature.</description></item>
/// <item><description><b>Generated sidecars</b> -
/// <see cref="TaskSidecarGeneration"/>. The task index deliberately ignores
/// them, but the response projects them (pipeline execution record, step prompt
/// log, spawn ledger, planning closure, concept dossier, token
/// receipts).</description></item>
/// <item><description><b>Git-derived state</b> -
/// <see cref="TaskListGitProjectionCache.Generation"/> plus the published
/// freshness stamp, which the grouped body carries as
/// <c>gitStateAt</c>/<c>stale</c>.</description></item>
/// <item><description><b>Project settings</b> -
/// <see cref="ProjectSettingsService.Version"/>. Lane sort strategies reorder
/// every lane; pipeline and benchmark settings change what the live-status and
/// better-candidate projections say.</description></item>
/// <item><description><b>Review decision journals</b> - the per-project
/// <c>logs/decisions/{project}.jsonl</c> stamp. These live outside every watch
/// path, so no watcher event covers them.</description></item>
/// <item><description><b>Review queue</b> - the durable attempt authority's
/// ordered priority and claimable position snapshot, plus, per visible Auto
/// Review card, the current ReviewAttempt facts the live-status queue line
/// reads (state, outcome, lease holder, lease start, scheduled infrastructure
/// retry) and whether the authority knows the card at all.</description></item>
/// <item><description><b>In-memory runtime state</b> - the runtime fold below.
/// CLI executions, run-activity facts, auto-loop snapshots, summariser state,
/// runner badges, quota fallbacks, queue positions and execution locations
/// exist only in process memory and leave no file trace at all.</description></item>
/// <item><description><b>Request shape</b> - route, caller-visible task set and
/// query variant, so two clients with different project access or different
/// query parameters never share a tag.</description></item>
/// </list>
///
/// <para><b>Deliberate gaps, and why they are safe.</b> Two projected values
/// still read a clock rather than a fact. The better-candidate evidence age is
/// quantised to the UTC day at the source, so the UTC date is folded in and the
/// age advances exactly once a day. The execution-location freshness verdict
/// (a 75 s heartbeat window and a 3 min activity window, which decide
/// <c>connectionState</c> and the recovering state) cannot be derived from a
/// fact alone; a coarse tick is folded in while any card sits in the Progress
/// lane, which is the only lane those branches apply to. An idle board has no
/// Progress card and so does not pay that tick at all.</para>
///
/// <para><b>Upper bound on missed changes.</b> Folder events publish a new
/// generation; a 15-minute background reconciliation repairs missed events.
/// If a new generation produces identical bytes, the ETag remains stable and
/// the next conditional board read still answers 304.</para>
/// </summary>
public sealed class BoardReadSignatureSource(
    TaskScannerService scanner,
    TaskSidecarGeneration sidecars,
    TaskListGitProjectionCache gitProjection,
    ProjectSettingsService projectSettings,
    AutoReviewPostProcessingQueue reviewQueue,
    AttemptAuthorityService attemptAuthority,
    IConfiguration configuration,
    TimeProvider? timeProvider = null,
    DeliveryIntegrationQueueBoard? integrationQueue = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Resolution of the clock tick folded in while a Progress card is on the
    /// board. Comfortably below the 75 s heartbeat window that is the shortest
    /// time threshold any projected field uses, so a freshness verdict can
    /// never be more than one tick behind the truth.
    /// </summary>
    internal static readonly TimeSpan ProgressClockTick = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Builds the cache token for one board read. <paramref name="jobs"/> is the
    /// caller-visible task set the endpoint has already scanned and filtered -
    /// passing it in keeps the signature aligned with the exact set the response
    /// is built from, including the project-access filter.
    /// </summary>
    public string Compose(
        string route,
        string variant,
        IReadOnlyList<TaskInfo> jobs,
        GitProjectionFreshness freshness,
        CliRouter router,
        TaskRunnerService runners,
        bool completedSummary = false)
    {
        var anyProgress = false;
        for (var i = 0; i < jobs.Count && !anyProgress; i++)
            anyProgress = jobs[i].State == TaskStates.Progress;

        return BoardReadValidator.Compose(
            route,
            variant,
            Part("tasks", scanner.SnapshotGeneration),
            Part("coreDependencies", scanner.CoreDependencyGeneration),
            Part("sidecars", sidecars.Generation),
            Part("git", gitProjection.Generation),
            Part("gitStateAt", freshness.GitStateAt?.UtcDateTime.Ticks ?? -1),
            Part("gitStale", freshness.Stale ? 1 : 0),
            Part("settings", projectSettings.Version),
            "reviewQueue=" + BoardReadValidator.FormatETag(string.Join(';', TaskSwitchTrace.Run("compose.review-queue", () => attemptAuthority.ReadReviewQueue())
                .OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
                .Select(entry => $"{Uri.EscapeDataString(entry.Key)}:{entry.Value.Priority}:{entry.Value.Position}"))),
            Part("decisions", DecisionJournalFold(jobs)),
            Part("runtime", TaskSwitchTrace.Run("compose.runtime", () => RuntimeFold(jobs, router, runners, completedSummary))),
            "visible=" + VisibleSetDigest(jobs),
            Part("day", DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime).DayNumber),
            Part("tick", anyProgress ? ProgressTick() : -1),
            Part("count", jobs.Count));
    }

    private static string Part(string name, long value)
        => name + "=" + value.ToString(CultureInfo.InvariantCulture);

    internal static string VisibleSetDigest(IReadOnlyList<TaskInfo> jobs)
    {
        var keys = jobs.Select(job => job.TaskKey).OrderBy(key => key, StringComparer.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(string.Join('\n', keys));
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private long ProgressTick()
        => _time.GetUtcNow().UtcDateTime.Ticks / ProgressClockTick.Ticks;

    /// <summary>
    /// Folds the append-only review decision journals the board reads for its
    /// orchestrator-verdict chips. One (length, write time) probe per project on
    /// the board, mirroring how the journal reader itself validates its cached
    /// index. A verdict normally also moves its card to another lane, but the
    /// journal is the field's actual source and lives outside every watch path,
    /// so it is probed rather than assumed.
    /// </summary>
    private long DecisionJournalFold(IReadOnlyList<TaskInfo> jobs)
    {
        var workspace = configuration["TaskRepository"];
        if (string.IsNullOrWhiteSpace(workspace)) return 0;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hash = new HashCode();
        foreach (var job in jobs)
        {
            if (string.IsNullOrWhiteSpace(job.ProjectName)) continue;
            if (!seen.Add(job.ProjectName)) continue;
            hash.Add(job.ProjectName);
            try
            {
                var file = new FileInfo(ReviewDecisionLog.DecisionsFile(workspace!, job.ProjectName));
                hash.Add(file.Exists ? file.Length : -1L);
                hash.Add(file.Exists ? file.LastWriteTimeUtc.Ticks : 0L);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // An unreadable journal contributes nothing to the response
                // either - the reader swallows the same failures - so fold a
                // constant rather than failing the read.
                SilentCatch.Note(ex, "BoardReadSignatureSource: decision journal probe");
                hash.Add(0L);
            }
        }
        return hash.ToHashCode();
    }

    /// <summary>
    /// Folds the in-memory runtime overlay the board projects onto each card.
    /// Nothing here touches disk: every value is a read out of a runner or CLI
    /// registry, and the runner status reads the request's pinned index
    /// generation (provider waits from the snapshot, one shared queue order per
    /// generation, AGT-3088), so the fold stays cheap enough to run before the
    /// endpoint decides whether the response is even needed.
    ///
    /// <para>The lane gates mirror <c>TaskEndpointHelpers.WithRuntime</c>
    /// exactly. When a new runtime field is projected onto a card, it belongs
    /// here too - a field that is projected but not folded is a stale card
    /// behind a 304.</para>
    /// </summary>
    private long RuntimeFold(IReadOnlyList<TaskInfo> jobs, CliRouter router, TaskRunnerService runners, bool completedSummary)
    {
        var hash = new HashCode();
        BoardAuthoritySnapshot? authority = null;
        long leaseTicks = 0;
        var configuredRunners = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var bindingProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Runner queues decide the "position n in queue" chip on Ready cards and
        // the runner mode pill, and they move without any file changing.
        var runnerStatus = TaskSwitchTrace.Run("compose.runner-status", runners.GetStatus);
        foreach (var (name, status) in runnerStatus.Projects.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            hash.Add(name);
            hash.Add(status.Mode);
            hash.Add(status.ActiveJobId);
            hash.Add(status.QueuedJobIds.Count);
            foreach (var queued in status.QueuedJobIds) hash.Add(queued);
            // The waiting reason of a Ready card comes from the breaker, the
            // pickup gate and the per-card skips. Pickup ticks change them in
            // memory, so no file or index generation moves with them (AGT-5341).
            hash.Add(status.BreakerCooldownUntil);
            hash.Add(status.BreakerReason);
            hash.Add(status.PickupGate?.Code);
            hash.Add(status.PickupGate?.Detail);
            hash.Add(status.PickupSkips.Count);
            foreach (var skip in status.PickupSkips)
            {
                hash.Add(skip.JobId);
                hash.Add(skip.Code);
                hash.Add(skip.Detail);
            }
        }

        using var cardTrace = TaskSwitchTrace.Span("compose.cards");
        foreach (var job in jobs)
        {
            // Completed summaries contain only resident task facts. No runtime
            // overlay can change their bytes, so it cannot change their validator.
            if (completedSummary && job.State == TaskStates.Completed) continue;
            hash.Add(job.TaskKey);
            hash.Add(job.State);

            // AGT-5675: the projects and the liveness of a runner have no version,
            // so the hold they produce is folded once per project.
            if (job.State == TaskStates.Ready && bindingProjects.Add(job.ProjectName)
                && runners.RunnerBinding(job.ProjectName) is { } binding)
            {
                hash.Add(binding.Reason);
                hash.Add(binding.Runners[0].Id);
            }

            var progress = job.State == TaskStates.Progress;
            var execution = progress ? router.Get(job.CliType).GetExecution(job.TaskKey) : null;
            hash.Add(execution);
            hash.Add(runners.GetStuckLoopStateForJob(job.Id, job.ProjectName));
            hash.Add(runners.SummaryService.GetState(job.TaskKey));

            TaskRunActivity? activity = null;
            if (progress)
            {
                // The outcome issue the endpoint passes only decorates the
                // projection with a message that comes from task.json, which the
                // task index generation already covers; the kind - the part the
                // execution location reads back - does not depend on it.
                activity = TaskRunActivityClassifier.Classify(
                    runners.GetRunActivityForJob(job.Id, job.ProjectName), execution, outcomeIssue: null);
                hash.Add(activity);
                hash.Add(runners.ResolveRunnerBadge(job));
                hash.Add(runners.GetQuotaFallbackForJob(job.Id, job.ProjectName));
                // AGT-5481: a heartbeat starts and ends the sign-in wait line.
                authority ??= attemptAuthority.ReadBoardAuthoritySnapshot();
                hash.Add(TaskLiveStatusProjection.CapacityWaitOf(job, authority, _time.GetUtcNow().UtcDateTime));
            }
            if (job.State == TaskStates.AutoReview)
            {
                hash.Add(reviewQueue.PositionOf(job.ProjectName, job.Id));
                var deliveryPosition = integrationQueue?.PositionOf(job.ProjectName, job.Id);
                hash.Add(deliveryPosition?.IsHeld);
                hash.Add(deliveryPosition?.Describe(), StringComparer.Ordinal);
                // AGT-3094: the queue line names the review's lease holder or
                // its terminal outcome, which change without the position
                // moving. Fold exactly the snapshot fields the mapper reads.
                // Lease expiry already reaches the tag through the position.
                authority ??= attemptAuthority.ReadBoardAuthoritySnapshot();
                var authorityKey = TaskLiveStatusProjection.CanonicalAuthorityKey(job, authority);
                hash.Add(authorityKey);
                if (authorityKey is not null && authority.Reviews.TryGetValue(authorityKey, out var review))
                {
                    hash.Add(review.AttemptId);
                    hash.Add(review.State);
                    hash.Add(review.Outcome);
                    hash.Add(review.ExecutorId);
                    hash.Add(review.AcquiredAt);
                    hash.Add(review.PendingInfrastructureRetryAt);
                    // AGT-3690: the lost-review line names its classification,
                    // host, loss time and retry number.
                    hash.Add(review.FailureClassification);
                    hash.Add(review.HostId);
                    hash.Add(review.TerminalAt);
                    hash.Add(review.PendingInfrastructureRetryNumber);
                }
            }

            // Folded as the projected value rather than as its inputs: the run
            // lease registry and client identity store have no version of their
            // own, and the freshness verdict is derived rather than stored.
            // Only the card's share of it is folded; the client last-seen stamp
            // and trust sentence are detail facts that move on every poll.
            var leaseStarted = Stopwatch.GetTimestamp();
            if (!configuredRunners.TryGetValue(job.ProjectName, out var configured))
            {
                configured = projectSettings.Get(job.ProjectName).ExecutionRunner;
                configuredRunners[job.ProjectName] = configured;
            }
            var location = runners.ResolveExecutionLocation(job, execution, activity, configured);
            leaseTicks += Stopwatch.GetTimestamp() - leaseStarted;
            hash.Add(BoardCardSummary.ExecutionLocationOnCard(job.State, location));
        }

        TaskSwitchTrace.RecordMeasured("compose.lease", leaseTicks);

        return hash.ToHashCode();
    }
}
