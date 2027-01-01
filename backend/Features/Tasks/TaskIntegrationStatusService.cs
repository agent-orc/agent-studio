using System.Collections.Concurrent;
using AgentStudio.CliHosting.RuntimeAssets;
using AgentStudio.Registry;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>
/// AGT-2202 - computes the honest, git-derived integration verdict for delivered
/// cards (4-auto-review / 5-human-review / 5e-escalated / 6-completed / 7-archive): is the task's
/// work actually folded into the integration branch (develop)? The result is attached to
/// <see cref="TaskInfo.Integration"/> so the board renders a single, unambiguous
/// "integrated / not integrated / conflict / no branch" badge on every delivered
/// card, and so acceptance can refuse a delivery that has not passed the
/// integration boundary.
///
/// <para>
/// The verdict's anchor is the current immutable review result when one exists,
/// otherwise the integrable subset of the attributed <c>commits[]</c> list.
/// Zero-file runner lifecycle markers are not delivery expectations; every
/// commit that carries changed files remains an anchor within its current
/// review generation. This
/// keeps the badge aligned with delivered work (AGT-2171: the widget showed the
/// attributed commits on develop while the badge, keying off the branch
/// <em>tip</em> WIP snapshot, claimed "not integrated"). The signals are collapsed
/// into the six
/// <see cref="IntegrationStatuses"/> states:
/// <list type="number">
/// <item>ALL attributed commits are ancestors of the PUSHED develop
///   (<c>origin/develop</c>) → <c>integrated</c> (even when the branch tip still
///   carries further, un-integrated WIP commits the widget never showed);</item>
/// <item>ALL attributed commits are in the local develop graph but at least one
///   is not on <c>origin/develop</c> → <c>merged-locally</c> (AGT-2849);</item>
/// <item>SOME attributed commits are ancestors → <c>partial</c>, with the missing
///   short-SHAs in the detail;</item>
/// <item>NONE are ancestors → <c>pending</c> (or <c>conflict-skipped</c> when a
///   typed accepted-integration failure was recorded);</item>
/// <item>no attributed commit and no evidenced delivery ref →
///   <c>no-branch</c>.</item>
/// </list>
/// </para>
///
/// <para>
/// Same design invariant as <see cref="BoardMergeStatusService"/>: <b>no repeated
/// per-card git spawn on the hot path</b>. Legacy content probes are bounded and
/// cached by repository, commit and target head. Per repository it computes one target-branch
/// ancestor SHA set, cached against the resolved target HEAD fingerprint, and
/// answers every card in that repo with in-memory lookups. Provenance merge
/// records, pipeline success, lane state, and curated merge subjects never
/// override commit membership. A current review subject is an ancestry fallback
/// only when no attributed commit exists; it cannot hide a missing current
/// commit. This also detects out-of-band merges on the next read. Per-card local
/// reads resolve the delivery ref from the same task card
/// and review-subject truth as acceptance; the not-integrated subset also reads
/// <c>pipeline-execution.json</c> best-effort (integration-failed vs. plain
/// pending). Never throws: a git failure yields the conservative reading.
/// </para>
///
/// <para>
/// AGT-2856 - one card's verdict never depends on the batch it was computed
/// in. Every card contributes the repository key its verdict is read from,
/// including the project's primary repository for a card without attributed
/// commits, so a lookup of one card and a lookup of the whole board agree.
/// Acceptance asks for one card and the board asks for hundreds; they must not
/// disagree about the same delivery.
/// </para>
/// </summary>
public sealed partial class TaskIntegrationStatusService
{
    private readonly GitService _git;
    private readonly ProjectSettingsService _settings;
    private readonly PipelineExecutionLog _pipelineLog;
    private readonly ILogger<TaskIntegrationStatusService> _logger;
    private readonly ProjectRegistry? _registry;
    private readonly Func<string, string?> _readOriginUrl;
    private readonly GitReachabilityIndex? _reachability;
    private readonly GitAncestryGraphCache _verificationGraphs = new();
    private readonly BatchGateStore _batchGates;
    private readonly PostMergeRunStore? _postMerge;
    private readonly AttemptAuthorityService? _attemptAuthority;
    private readonly TimeProvider _clock;

    /// <summary>The delivered lanes this verdict applies to. Cards outside get no entry.</summary>
    internal static readonly HashSet<string> DeliveredLanes = new(StringComparer.Ordinal)
    {
        TaskStates.AutoReview,
        TaskStates.Escalated,
        TaskStates.HumanReview,
        TaskStates.Completed,
        TaskStates.Archive,
    };

    internal static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan ShortFallbackTtl = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan FailureCacheTtl = TimeSpan.FromSeconds(1);

    private readonly GenerationSingleFlightCache<RepoIntegration> _cache;
    private readonly GenerationSingleFlightCache<bool?> _contentCache;
    private readonly GenerationSingleFlightCache<IReadOnlyList<string>> _pathCache;
    private readonly GenerationSingleFlightCache<DateTime?> _tipDates;
    private readonly ConcurrentDictionary<string, (long Version, IntegrationVerificationRecord? Record)> _verificationRecords
        = new(FileSystemPathComparer.Instance);
    private readonly ConcurrentDictionary<string, string> _netChangeSources = new(StringComparer.OrdinalIgnoreCase);
    private readonly IntegrationConflictOwnership? _conflicts;
    private int _computationCount;
    private int _lookupCount;

    internal Func<TaskInfo, TaskIntegrationStatus?>? TestStatusOverride { get; set; }

    public TaskIntegrationStatusService(
        GitService git,
        ProjectSettingsService settings,
        PipelineExecutionLog pipelineLog,
        ILogger<TaskIntegrationStatusService> logger,
        ProjectRegistry? registry = null,
        GitOriginStore? originStore = null,
        GitReachabilityIndex? reachability = null,
        BatchGateStore? batchGates = null,
        PostMergeRunStore? postMerge = null,
        IntegrationConflictOwnership? conflicts = null,
        AttemptAuthorityService? attemptAuthority = null)
        : this(git, settings, pipelineLog, logger, TimeProvider.System, registry,
            originStore: originStore, reachability: reachability, batchGates: batchGates, postMerge: postMerge, conflicts: conflicts,
            attemptAuthority: attemptAuthority)
    {
    }

    internal TaskIntegrationStatusService(
        GitService git,
        ProjectSettingsService settings,
        PipelineExecutionLog pipelineLog,
        ILogger<TaskIntegrationStatusService> logger,
        TimeProvider timeProvider,
        ProjectRegistry? registry = null,
        Func<string, string?>? readOriginUrl = null,
        GitOriginStore? originStore = null,
        GitReachabilityIndex? reachability = null,
        BatchGateStore? batchGates = null,
        PostMergeRunStore? postMerge = null,
        IntegrationConflictOwnership? conflicts = null,
        AttemptAuthorityService? attemptAuthority = null)
    {
        _git = git;
        _settings = settings;
        _pipelineLog = pipelineLog;
        _logger = logger;
        _registry = registry;
        // AGT-3083: the host shares one origin store with the Git state index.
        // A service built without one keeps a private store, so tests stay isolated.
        _readOriginUrl = readOriginUrl ?? (originStore ?? new GitOriginStore()).ReadOrigin;
        // AGT-3323 (Git facts S3): ancestor sets come from the shared
        // reachability index, so a moved ref costs one incremental rev-list and
        // card classification shares it with provenance and the integration view.
        _reachability = reachability;
        _batchGates = batchGates ?? new BatchGateStore();
        _postMerge = postMerge;
        _conflicts = conflicts;
        _attemptAuthority = attemptAuthority;
        _clock = timeProvider;
        _cache = new GenerationSingleFlightCache<RepoIntegration>(timeProvider);
        _contentCache = new GenerationSingleFlightCache<bool?>(timeProvider);
        _pathCache = new GenerationSingleFlightCache<IReadOnlyList<string>>(timeProvider);
        _tipDates = new GenerationSingleFlightCache<DateTime?>(timeProvider);
    }

    /// <summary>
    /// Per-<see cref="TaskInfo.TaskKey"/> integration verdict for delivered cards
    /// in the given board set. Auto Review is included because a green Remote
    /// delivery now integrates before it moves to Human Review. Every earlier
    /// lane carries no verdict and the card renders none. Never throws.
    /// </summary>
    public Dictionary<string, TaskIntegrationStatus> BuildLookup(IReadOnlyCollection<TaskInfo> jobs)
        => BuildLookupCore(jobs, deliveredOnly: true);

    // Admission on the retry route uses local evidence. The worker refreshes
    // remote refs when it revalidates the replay.
    internal TaskIntegrationStatus? ReadForRetryAdmission(TaskInfo job)
        => BuildLookupCore([job], deliveredOnly: true, allowRefRefresh: false, deferRemoteBaseCheck: true)
            .GetValueOrDefault(job.TaskKey);

    internal Dictionary<string, TaskIntegrationStatus> BuildProjectionLookup(IReadOnlyCollection<TaskInfo> jobs)
        => BuildLookupCore(jobs, deliveredOnly: true, memoizeVerification: true);

    internal Dictionary<string, TaskIntegrationStatus> ReadForBranchRetention(IReadOnlyCollection<TaskInfo> jobs)
        => BuildLookupCore(jobs, deliveredOnly: true, allowRefRefresh: false, deferRemoteBaseCheck: true);

    /// <summary>
    /// Computes the completion verdict for one card regardless of its source lane.
    /// Board projection uses the same lane filter through <see cref="BuildProjectionLookup"/>.
    /// </summary>
    public TaskIntegrationStatus BuildForCompletion(TaskInfo job)
        => BuildLookupCore([job], deliveredOnly: false)[job.TaskKey];

    public TaskIntegrationStatus BuildForAcceptance(TaskInfo job)
        => WithAcceptanceReason(job, BuildForCompletion(job));

    // A preview must not refresh an origin tracking ref to test replayability.
    internal TaskIntegrationStatus ReadForAcceptance(TaskInfo job)
        => WithAcceptanceReason(job, BuildLookupCore([job], deliveredOnly: false, allowRefRefresh: false)[job.TaskKey]);

    private PostMergeAcceptanceEvidence? PostMergeEvidence(string projectName)
    {
        try
        {
            return _postMerge is not null && _registry?.FindByIdOrDisplayName(projectName) is { } project
                ? _postMerge.ReadAcceptanceEvidence(project.Id) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            SilentCatch.Note(ex, "TaskIntegrationStatusService: post-merge receipts could not be read");
            return null;
        }
    }

    internal string? PostMergeEvidenceVersion(string projectName) => PostMergeEvidence(projectName)?.Version;

    private TaskIntegrationStatus WithAcceptanceReason(TaskInfo job, TaskIntegrationStatus status,
        VerificationEvidenceReads? evidence = null, Action<DateTimeOffset>? expires = null)
    {
        if (status.Status != IntegrationStatuses.Integrated
            || status.Verification is not { State: IntegrationVerificationStates.Unverified, Sha: { } tip } verification
            || !ReviewSubjectStore.IsValidResultSha(tip)
            || VerifyDefinitionPolicy.DescribesMissingDefinition(verification.Reason)) return status;

        var root = _git.ResolveRepoRootForWatchPath(job.WatchPath);
        var postMerge = evidence is null ? PostMergeEvidence(job.ProjectName) : evidence.PostMerge(job.ProjectName);
        var pending = postMerge?.PendingWindow;
        var now = _clock.GetUtcNow();
        string Since(DateTimeOffset at)
        {
            var minutes = Math.Max(0, (long)(now - at).TotalMinutes);
            if (expires is not null && minutes + 1 < (DateTimeOffset.MaxValue - at).TotalMinutes)
                expires(at.AddMinutes(minutes + 1));
            return $"{at.UtcDateTime:yyyy-MM-dd HH:mm} UTC ({minutes} minutes ago)";
        }
        var date = root is null ? null : _tipDates.GetOrCreateVersioned(
            $"{root}\0{tip}", string.Empty, value => value is null ? TimeSpan.Zero : TimeSpan.FromDays(1),
            () => _git.GetTipCommitDateUtc(root, tip));
        if (root is not null && date is null) expires?.Invoke(now);
        var age = date is { } committed ? $" from {Since(committed)}" : "";
        var reason = $"An owner can record a verification for {status.IntegrationBranch} tip {tip}{age}.";
        if (pending?.TipSha == tip && pending.AdmissionReason is { Length: > 0 } cause)
        {
            reason = $"Tip {tip} needs a green post-merge run. It has been waiting for admission since "
                + $"{Since(postMerge!.AdmissionWaitingSinceUtc ?? pending.ObservedAtUtc)} ({cause}). "
                + (pending.OpenedAtUtc is { } opened ? $"The window opened {Since(opened)}. " : "") + reason;
        }
        if (root is not null && pending?.TipSha != tip)
        {
            var active = evidence is null
                ? PendingBatchContaining(root, tip, job.ProjectName, status.IntegrationBranch)
                : evidence.PendingBatch(root, tip, job.ProjectName, status.IntegrationBranch);
            if (active is not null)
                reason = $"Tip {tip} is awaiting the running gate of {active.CandidateSha}, started {Since(active.StartedAtUtc)}. " + reason;
        }
        return status with { Verification = verification with
        {
            Reason = reason + " " + verification.Reason,
            UncoveredPublication = tip,
        } };
    }

    private BatchGateRunRecord? PendingBatchContaining(string root, string tip, string project, string branch,
        Func<IReadOnlyList<BatchGateManifest>>? manifests = null)
    {
        try
        {
            return (manifests?.Invoke() ?? _batchGates.ListManifests())
                .Where(manifest => manifest.Scope.Project == project
                    && IntegrationVerificationProjection.SameBranch(manifest.Scope.IntegrationBranch, branch))
                .SelectMany(manifest => _batchGates.ListRuns(manifest.BatchId)
                    .Where(run => _batchGates.ReadVerdict(manifest.BatchId, run.BatchRunId) is null))
                .FirstOrDefault(run => ReviewSubjectStore.IsValidResultSha(run.CandidateSha)
                    && _git.IsObservedCandidateDeliveryPublished(root, tip, run.CandidateSha));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            SilentCatch.Note(ex, "TaskIntegrationStatusService: pending batch details are unavailable");
            return null;
        }
    }

    private Dictionary<string, TaskIntegrationStatus> BuildLookupCore(
        IReadOnlyCollection<TaskInfo> jobs, bool deliveredOnly, bool memoizeVerification = false,
        bool allowRefRefresh = true,
        bool deferRemoteBaseCheck = false)
    {
        Interlocked.Increment(ref _lookupCount);
        var result = new Dictionary<string, TaskIntegrationStatus>(StringComparer.Ordinal);
        if (jobs.Count == 0) return result;

        using var _t = GitProcessTelemetry.BeginRequest(
            deliveredOnly ? "board/integration-status" : "task/completion-integration-status", _logger);

        var verificationEvidence = new VerificationEvidenceReads(this);
        var work = new List<(TaskInfo Job, CardStatusMemo? Memo, CardInput Input,
            CardIntegrationWork Work, ConflictPublication? Publication)>(jobs.Count);
        var repositories = new RepositoryLookup(this);
        var branches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string BranchFor(string project)
        {
            if (!branches.TryGetValue(project, out var branch))
                branches[project] = branch = _settings.Get(project).IntegrationBranch;
            return branch;
        }
        var repoKeys = new HashSet<RepoBranchKey>();
        // One origin read per primary repository in this computation. The read
        // answers from the process-wide GitOriginStore while every config file
        // Git said contributed is unchanged, and resolves through Git again
        // otherwise. Git itself interprets includes, conditional includes and
        // worktree config, so there is no partial filesystem parser or TTL.
        var origins = new Dictionary<string, string?>(FileSystemPathComparer.Instance);
        // One repository-root resolution per watch path, not per card: each
        // resolution re-binds the WatchPaths configuration, which made this
        // loop a top allocator on a board with thousands of cards (AGT-3369).
        var roots = new Dictionary<string, string?>(FileSystemPathComparer.Instance);
        string? RootFor(TaskInfo job)
        {
            var watchPath = job.WatchPath ?? string.Empty;
            if (!roots.TryGetValue(watchPath, out var root))
                roots[watchPath] = root = _git.ResolveRepoRootForWatchPath(job.WatchPath);
            return root;
        }
        foreach (var job in jobs)
        {
            var inDeliveredLane = DeliveredLanes.Contains(job.State);
            if (deliveredOnly && !inDeliveredLane && _conflicts is null) continue;
            var memo = deliveredOnly && TestStatusOverride is null
                ? _cardStatuses.Get(job) : null;
            var previous = memo is null ? null : Volatile.Read(ref memo.Status);
            var folderVersion = memo?.ReadFolderVersion() ?? 0;
            var primaryBranch = BranchFor(job.ProjectName);
            var linked = _conflicts is null ? null
                : memo is null ? _conflicts.ReadPublication(job, primaryBranch)
                : memo.ReadLinkedPublication(_conflicts, job, primaryBranch, folderVersion);
            if (deliveredOnly && !inDeliveredLane && linked is null) continue;
            if (TestStatusOverride?.Invoke(job) is { } testStatus)
            {
                result[job.TaskKey] = memoizeVerification && job.State == TaskStates.HumanReview
                    ? WithAcceptanceReason(job, testStatus, verificationEvidence) : testStatus;
                continue;
            }

            var primaryRoot = RootFor(job);
            string? origin = null;
            if (memo is not null && primaryRoot is not null && (job.Commits.Count > 0 || job.Commit is not null)
                && !origins.TryGetValue(primaryRoot, out origin))
                origins[primaryRoot] = origin = _readOriginUrl(primaryRoot);
            var input = new CardInput(folderVersion, primaryRoot, primaryBranch, origin,
                memo is null ? null : repositories.Version(BranchFor), linked);
            var card = previous is not null && previous.Input == input
                && !previous.Work.CheckoutChanged()
                ? previous.Work
                : BuildCardWork(job, origins, primaryRoot, primaryBranch, repositories, BranchFor);
            work.Add((job, memo, input, card, linked));
            foreach (var key in card.Keys) repoKeys.Add(key);
        }

        var reaches = new ConcurrentDictionary<RepoBranchKey, RepoIntegration>();
        Parallel.ForEach(
            repoKeys,
            new ParallelOptions { MaxDegreeOfParallelism = ReadOnlyGitConcurrencyLimiter.MaxConcurrency },
            key =>
            {
                var cacheKey = $"{key.Root}\0{key.Branch}";
                var refFingerprint = ReadOnlyGitRefFingerprint.CaptureDetailed(
                    key.Root,
                    [key.Branch, BoardMergeStatusService.ReleaseBranch]);
                reaches[key] = _cache.GetOrCreateVersioned(
                    cacheKey,
                    refFingerprint.Value,
                    value => value.Succeeded
                        ? refFingerprint.RequiresShortFallback ? ShortFallbackTtl : CacheTtl
                        : FailureCacheTtl,
                    () => ComputeRepoIntegration(key.Root, key.Branch));
            });

        foreach (var (job, memo, input, card, publication) in work)
        {
            var cached = memo is null ? null : Volatile.Read(ref memo.Status);
            if (cached is null || cached.Input != input || !ReferenceEquals(cached.Work, card)
                || !cached.MatchesReach(reaches)
                || cached.EvidenceStage != VerificationEvidenceStage.None
                    && (cached.SharedEvidence is null || cached.SharedEvidence != verificationEvidence.Version(
                        job, cached.Result.IntegrationBranch, card.PrimaryKey?.Root, cached.EvidenceStage))
                || cached.Result.Failure?.Code == AcceptedIntegrationFailureCodes.GateEvidenceUndecidable
                    && job.State == TaskStates.Escalated)
            {
                Interlocked.Increment(ref _cardComputationCount);
                var classified = ClassifyCard(job, card, publication, reaches, verificationEvidence, out var stage);
                cached = new CardStatus(input, card, card.Keys.Select(key => reaches[key]).ToArray(),
                    classified, stage, verificationEvidence.Version(job, classified.IntegrationBranch, card.PrimaryKey?.Root, stage));
                if (memo is not null)
                    Volatile.Write(ref memo.Status, cached);
            }

            var status = WithServerCheckoutReplay(job, cached.Result, allowRefRefresh, deferRemoteBaseCheck);
            result[job.TaskKey] = memoizeVerification && job.State == TaskStates.HumanReview
                ? WithFullCheck(job, cached, memo is null || !ReferenceEquals(status, cached.Result)
                    ? WithAcceptanceReason(job, status, verificationEvidence)
                    : ProjectionStatus(job, cached, verificationEvidence), verificationEvidence)
                : status;
        }

        return result;
    }

    private CardIntegrationWork BuildCardWork(TaskInfo job, Dictionary<string, string?> origins,
        string? primaryRoot, string primaryBranch, RepositoryLookup repositories, Func<string, string> branchFor)
    {
        var groups = BuildRepositoryGroups(job, origins, primaryRoot, primaryBranch, repositories, branchFor);
        // Even a card without an attributed commit uses primary repository reachability.
        var primaryKey = string.IsNullOrWhiteSpace(primaryRoot) ? null : new RepoBranchKey(primaryRoot, primaryBranch);
        var keys = groups.Select(group => group.Key).Append(primaryKey).OfType<RepoBranchKey>().Distinct()
            .OrderBy(key => key.Root, StringComparer.Ordinal).ThenBy(key => key.Branch, StringComparer.Ordinal)
            .ToArray();
        return new(groups, primaryKey, primaryBranch, keys);
    }

    private TaskIntegrationStatus ClassifyCard(TaskInfo job, CardIntegrationWork card,
        ConflictPublication? publication, IReadOnlyDictionary<RepoBranchKey, RepoIntegration> reaches,
        VerificationEvidenceReads verificationEvidence, out VerificationEvidenceStage stage)
    {
        stage = VerificationEvidenceStage.None;
        if (publication is not null && card.PrimaryKey is { } key && reaches.TryGetValue(key, out var reach)
            && reach.HasPublishedBranch && AncestorSetContains(reach.PublishedAncestors, publication.Sha))
        {
            return Integrated(Short(publication.Sha), reach.IntegrationBranch,
                DeliveryRefFor(job), $"Linked integration conflict published by gate {publication.GateId}.") with
            {
                ContainingPublishedTip = reach.PublishedHead,
                CurrentResultReleased = AncestorSetContains(reach.ReleaseAncestors, publication.Sha),
                TargetRefFingerprint = $"{key.Root}:{key.Branch}:{reach.PublishedHead}",
                Verification = new TaskIntegrationVerification
                {
                    State = IntegrationVerificationStates.Verified,
                    Sha = publication.Sha,
                    Evidence = IntegrationVerificationEvidence.PublishedGate,
                    GateVerdict = nameof(BuildTestGateVerdict.Ok),
                    Reason = publication.Reason,
                },
            };
        }
        var classified = !AcceptanceIntegrationPolicy.IsIntegrationRequired(job)
            ? new TaskIntegrationStatus
            {
                Status = IntegrationStatuses.NotApplicable,
                IntegrationBranch = card.PrimaryBranch,
                Detail = "The delivery contract expects no repository change.",
            }
            : ClassifyRepositories(job, card, reaches);
        if (classified.Status is not (IntegrationStatuses.Integrated or IntegrationStatuses.NotApplicable)
            && ReadRuntimeCatalogStatus(job) is { } catalogStatus)
        {
            classified = classified with
            {
                Status = IntegrationStatuses.Pending,
                Detail = catalogStatus.Reason,
                Failure = catalogStatus,
            };
        }
        else if (classified.Status == IntegrationStatuses.MergedLocally
            && ReadLatestPushStep(job) is { Status: PipelineStepStatus.Failed, Reason: { } reason,
                Verdict: RuntimeAssetPublicationResult.IncompatibleStatus
                    or AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible
                    or AcceptedIntegrationFailureCodes.RuntimeAssetFixtureLimit
                    or RuntimeAssetPublicationPolicy.EvidenceUnavailable
                    or RuntimeAssetPublicationPolicy.EvidenceChanged } refused
            && (ReadLatestMergeStep(job)?.CompletedAt is not { } latest || latest <= refused.CompletedAt))
        {
            classified = classified with { Detail = reason };
        }
        var fingerprint = string.Join("|", card.Keys.Select(key =>
            $"{key.Root}:{key.Branch}:{reaches[key].PublishedHead ?? "missing"}"));
        var integrationSha = CurrentIntegrationSha(classified, card, reaches);
        verificationEvidence.Stage = VerificationEvidenceStage.None;
        var result = classified with
        {
            TargetRefFingerprint = fingerprint,
            ContainingPublishedTip = classified.Status == IntegrationStatuses.Integrated ? integrationSha : null,
            Verification = IntegrationStatuses.IsMerged(classified.Status)
                ? ResolveVerification(
                    job,
                    classified,
                    integrationSha,
                    classified.IntegrationBranch,
                    CurrentReviewSubject(job)?.ResultSha ?? classified.Sha,
                    BranchHistory(classified, card, reaches),
                    card.PrimaryKey?.Root, verificationEvidence)
                : null,
        };
        stage = verificationEvidence.Stage;
        return result;
    }

    /// <summary>
    /// Integration verdicts of delivered cards whose project has no usable server
    /// checkout. The Git state index cannot publish a projection for such a
    /// project, so every cache-only card read carries no verdict and the card loses the
    /// recorded failure code (for example <c>server-checkout-missing</c>) that
    /// selects its remedy. The failed merge step is a local file, so this reads
    /// it without starting Git. Cards with a usable checkout, outside the delivered
    /// lanes, or without a recorded failure are absent from the result.
    /// </summary>
    public Dictionary<string, TaskIntegrationStatus> BuildRecordedFailuresWithoutCheckout(
        IEnumerable<TaskInfo> jobs)
    {
        var result = new Dictionary<string, TaskIntegrationStatus>(StringComparer.Ordinal);
        var checkout = new Dictionary<string, bool>(FileSystemPathComparer.Instance);
        foreach (var job in jobs)
        {
            if (!DeliveredLanes.Contains(job.State)) continue;
            var watchPath = job.WatchPath ?? string.Empty;
            if (!checkout.TryGetValue(watchPath, out var usable))
                checkout[watchPath] = usable = _git.HasUsableConfiguredRepository(job.WatchPath);
            if (usable || ReadIntegrationFailure(job) is null) continue;
            var status = ClassifyNotIntegrated(job,
                TaskIntegrationBranch.Resolve(job, ConfiguredIntegrationBranch(job)));
            if (status.Failure is not null) result[job.TaskKey] = status;
        }
        return result;
    }

    /// <summary>
    /// A recorded checkout failure is replayable only when the provider's
    /// integration base can also be resolved. Runs only on the Git-derived
    /// lookup; cache-only card reads stay free of Git processes.
    /// </summary>
    private TaskIntegrationStatus WithServerCheckoutReplay(
        TaskInfo job, TaskIntegrationStatus status, bool allowRefRefresh, bool deferRemoteBaseCheck)
        => status.Failure is { Code: AcceptedIntegrationFailureCodes.ServerCheckoutMissing, ReplayAvailable: false } failure
           && HasServerCheckoutAndIntegrationBase(job, status.IntegrationBranch, allowRefRefresh, deferRemoteBaseCheck)
            ? status with { Failure = failure with { ReplayAvailable = true } }
            : status;

    /// <summary>
    /// Match both prerequisites checked by the integration worktree provider:
    /// a Git checkout and its selected base ref. A local developer branch is
    /// not a substitute for a missing origin tracking ref.
    /// </summary>
    private bool HasServerCheckoutAndIntegrationBase(
        TaskInfo job, string branch, bool allowRefRefresh, bool deferRemoteBaseCheck)
    {
        if (!_git.HasConfiguredRepository(job.WatchPath)) return false;
        var root = _git.ResolveRepoRootForWatchPath(job.WatchPath);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)
            || !Directory.Exists(Path.Combine(root, ".git"))
                && !File.Exists(Path.Combine(root, ".git"))) return false;
        if (string.IsNullOrWhiteSpace(branch)) return false;
        var baseRef = _git.IntegrationBaseRef(root, branch);
        if (baseRef.StartsWith("refs/remotes/origin/", StringComparison.Ordinal))
        {
            if (deferRemoteBaseCheck) return true;
            if (allowRefRefresh && _git.GetBranchTip(root, baseRef) is null)
                _git.ObservePublishedIntegrationTip(root, branch, timeProvider: _clock);
        }
        return _git.GetBranchTip(root, baseRef) is not null;
    }

    /// <summary>
    /// Returns whether the exact fenced remote delivery reviewed for this task is
    /// already an ancestor of the configured integration branch. This is a
    /// recovery-only distinction: the attributed commit set can be present while
    /// a later fenced lifecycle snapshot is not itself an integration
    /// expectation. A process crash after the local merge can also leave the
    /// exact result SHA contained while losing the pipeline record and queued
    /// push.
    /// </summary>
    public bool IsFencedDeliveryIntegrated(TaskInfo job)
    {
        try
        {
            var subject = CurrentReviewSubject(job);
            if (subject is null || !ReviewSubjectStore.IsValidResultSha(subject.ResultSha))
                return false;

            var root = _git.ResolveRepoRootForWatchPath(job.WatchPath);
            if (string.IsNullOrWhiteSpace(root))
                return false;

            var branch = _git.ResolveIntegrationBranch(
                root,
                ConfiguredIntegrationBranch(job));
            return _git.IsAncestor(root, subject.ResultSha, branch);
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "TaskIntegrationStatusService: fenced delivery ancestry is best-effort");
            return false;
        }
    }

    /// <summary>
    /// Resolves accepted-integration recovery from the same Git-derived status
    /// projected onto the board. Pipeline history describes the last attempt;
    /// it cannot turn a delivery missing from the target branch into an
    /// integrated delivery. The card's timeline, read only when the decision
    /// would replay the merge or return the card, can carry an acceptance
    /// recorded without a run attempt (AGT-3098).
    /// </summary>
    internal AcceptedIntegrationRecoveryDecision ResolveAcceptedIntegrationRecovery(
        TaskInfo job,
        TaskIntegrationStatus? status,
        Func<IReadOnlyList<TimelineEvent>>? readTimeline = null)
    {
        var decision = ResolveRecoveryFromIntegrationFacts(job, status);
        if (readTimeline is null
            || decision.Action is not (AcceptedIntegrationRecoveryAction.Retry
                or AcceptedIntegrationRecoveryAction.ReturnToReview))
            return decision;
        // AGT-3098: the timeline, not the pipeline record, carries this
        // acceptance. A card whose pipeline record was lost in the crash never
        // received the operator-override merge step, and the merge runner
        // refuses the earlier-epoch run attempt its review subject names.
        var acceptance = AcceptanceAttemptLineagePolicy.FindAcceptanceWithoutRunAttempt(
            job.State, CurrentReviewSubject(job)?.RunAttemptId, readTimeline());
        return acceptance is null
            ? decision
            : new AcceptedIntegrationRecoveryDecision(
                acceptance.OutcomeRecorded
                    ? AcceptedIntegrationRecoveryAction.Ignore
                    : AcceptedIntegrationRecoveryAction.RecordAcceptanceWithoutRunAttempt,
                "The operator accepted the integrated delivery without a run attempt in the current "
                + "authority epoch; the merge is not replayed.",
                decision.LastMergeAttempt);
    }

    private AcceptedIntegrationRecoveryDecision ResolveRecoveryFromIntegrationFacts(
        TaskInfo job,
        TaskIntegrationStatus? status)
    {
        var lastMerge = ReadLatestMergeStep(job);
        if (!AcceptanceIntegrationPolicy.IsIntegrationRequired(job)
            || string.Equals(lastMerge?.Verdict, "operator-override", StringComparison.OrdinalIgnoreCase))
        {
            return new AcceptedIntegrationRecoveryDecision(
                AcceptedIntegrationRecoveryAction.Ignore,
                "This acceptance explicitly expects no integration.",
                lastMerge);
        }
        if (IntegrationStatuses.IsMerged(status?.Status)
            && lastMerge?.Status != PipelineStepStatus.Pending)
        {
            return ResolveMergedRecovery(job, status!.Verification, lastMerge);
        }

        // AGT-3002 lets cards with a historical verification row reach this
        // decision so a merged one is checked for exact-tree evidence. For a
        // delivery that is not merged the row stays what it always was:
        // bookkeeping, never a request to replay a merge or move the card.
        if (TaskIntegrationRecordDetector.LatestVerification(job) is not null)
        {
            return new AcceptedIntegrationRecoveryDecision(
                AcceptedIntegrationRecoveryAction.Ignore,
                "A historical verification row records this card; it is not a merge-replay request.",
                lastMerge);
        }

        // AGT-2688: the merge itself already succeeded and only the deferred
        // push is blocked (main/develop lineage, or a diverged remote). That is
        // not a merge-replay case - re-running the merge cannot fix a push
        // problem, and doing so on every backstop sweep is exactly the loop
        // that burned the window overnight. The integration push backstop owns
        // retrying the push; this recovery path must leave the card alone.
        if (lastMerge?.Status == PipelineStepStatus.Passed
            && status?.Status == IntegrationStatuses.ConflictSkipped
            && status.Failure?.Code == AcceptedIntegrationFailureCodes.IntegrationPushBlocked)
        {
            return new AcceptedIntegrationRecoveryDecision(
                AcceptedIntegrationRecoveryAction.Ignore,
                "The merge already succeeded; only the deferred push is blocked and is retried by the integration push backstop.",
                lastMerge);
        }

        // BP-02: a crash can leave the merge commit in local ancestry while the
        // exact-SHA gate verdict is still pending. That state must resume the
        // runner rather than treating ancestry as proof that the gate ran.

        // AGT-3461: no attributed commit and no task branch - nothing to
        // integrate. Replaying the merge or returning the card cannot change
        // that, so the acceptance stands without an integration.
        if (status?.Status == IntegrationStatuses.NoBranch && AnchorFor(job) is null)
        {
            return new AcceptedIntegrationRecoveryDecision(
                AcceptedIntegrationRecoveryAction.Ignore,
                "The card has no attributed commit and no task branch; there is nothing to integrate.",
                lastMerge);
        }

        if (IsDecidedIntegrationAttempt(lastMerge))
        {
            return new AcceptedIntegrationRecoveryDecision(
                AcceptedIntegrationRecoveryAction.ReturnToReview,
                "The latest integration attempt requires an operator or steer round.",
                lastMerge);
        }

        return new AcceptedIntegrationRecoveryDecision(
            AcceptedIntegrationRecoveryAction.Retry,
            lastMerge?.Status == PipelineStepStatus.Passed
                ? "The Passed step contradicts current Git truth and must be revalidated."
                : "The accepted integration has no terminal recovery decision.",
            lastMerge);
    }

    /// <summary>
    /// AGT-3002 - a merged card finalizes only when its verification permits
    /// completion. A contained delivery without gate evidence goes back
    /// through the merge runner, which applies the lane's rule: evidence for
    /// the exact tree, or one gate run on the current tip. Once that gate has
    /// failed on the tree, the card returns to Human Review instead of
    /// running it again. Archived cards are history and are left alone,
    /// whatever their evidence says: no recovery action may reopen them.
    /// </summary>
    internal static AcceptedIntegrationRecoveryDecision ResolveMergedRecovery(
        TaskInfo job,
        TaskIntegrationVerification? verification,
        PipelineStepExecution? lastMerge)
    {
        // Finalize never moves an archived card (it only settles Human Review
        // and clears the pending tag), so a verified archived card keeps that
        // bookkeeping. Every other action is guarded before it is chosen.
        var permitsCompletion = IntegrationVerificationStates.PermitsCompletion(verification);
        if (job.State == TaskStates.Archive && !permitsCompletion)
        {
            return new AcceptedIntegrationRecoveryDecision(
                AcceptedIntegrationRecoveryAction.Ignore,
                "An archived card is not re-verified or reopened.",
                lastMerge);
        }

        if (permitsCompletion)
        {
            return new AcceptedIntegrationRecoveryDecision(
                AcceptedIntegrationRecoveryAction.Finalize,
                "Git proves that the attributed delivery is merged into the integration branch; "
                + "no merge replay is required (a missing push is the push backstop's work).",
                lastMerge);
        }

        if (verification?.GateFailed == true)
        {
            return new AcceptedIntegrationRecoveryDecision(
                AcceptedIntegrationRecoveryAction.ReturnToReview,
                "The delivery is contained but integrated-unverified: a gate already failed on its tree. "
                + (verification.Reason ?? string.Empty),
                lastMerge);
        }

        // AGT-5338: a gate that stopped without a verdict (timeout, host,
        // budget) on the current tip spends that tip's one run. Retrying it
        // took the lane every sweep without end. The projection keeps the
        // lane's record only while the tip is unchanged, so a new tip reads
        // as unverified without gate evidence and gets one new run.
        if (IsUnresolvedGateOnCurrentTip(verification))
        {
            return new AcceptedIntegrationRecoveryDecision(
                AcceptedIntegrationRecoveryAction.AwaitBranchChange,
                $"The integration gate already ran once on the current branch tip {verification!.Sha} and stopped "
                + $"without a verdict ({verification.GateVerdict}). It runs again only when the branch advances; "
                + "an operator can verify the tip or override the integration. "
                + (verification.Reason ?? string.Empty),
                lastMerge);
        }

        return new AcceptedIntegrationRecoveryDecision(
            AcceptedIntegrationRecoveryAction.Retry,
            "The delivery is contained but integrated-unverified; the merge runner verifies the exact tree once.",
            lastMerge);
    }

    /// <summary>
    /// AGT-5338: the lane's own record of a gate run on the exact tip the
    /// card is projected against, with a verdict that says nothing about the
    /// tree. A record about another tip never reaches here as gate-run evidence.
    /// </summary>
    internal static bool IsUnresolvedGateOnCurrentTip(TaskIntegrationVerification? verification)
        => verification is { State: IntegrationVerificationStates.Unverified, GateFailed: false }
           && string.Equals(verification.Evidence, IntegrationVerificationEvidence.GateRun, StringComparison.Ordinal)
           && !string.IsNullOrWhiteSpace(verification.GateVerdict)
           && ReviewSubjectStore.IsValidResultSha(verification.Sha);

    /// <summary>
    /// AGT-3002 - the card's gate evidence for its merged delivery: the lane's
    /// own verification record, else what the last merge step implies. Local
    /// file reads only; never throws.
    /// </summary>
    private static string? CurrentIntegrationSha(
        TaskIntegrationStatus classified,
        CardIntegrationWork card,
        IReadOnlyDictionary<RepoBranchKey, RepoIntegration> reaches)
    {
        var key = card.PrimaryKey ?? card.Groups.Select(group => group.Key).FirstOrDefault(group => group is not null);
        if (key is null || !reaches.TryGetValue(key, out var reach)) return null;
        return classified.Status == IntegrationStatuses.MergedLocally
            ? reach.LocalHead
            : reach.PublishedHead;
    }

    /// <summary>
    /// The cached ancestor set of the published ref <see cref="CurrentIntegrationSha"/>
    /// reads, so a verified tree the branch still carries is recognised
    /// without a Git spawn per card. A local-only merge has no cached set for
    /// the local ref alone, so it matches its exact tip only.
    /// </summary>
    private static Func<string, bool>? BranchHistory(
        TaskIntegrationStatus classified,
        CardIntegrationWork card,
        IReadOnlyDictionary<RepoBranchKey, RepoIntegration> reaches)
    {
        if (classified.Status != IntegrationStatuses.Integrated) return null;
        var key = card.PrimaryKey ?? card.Groups.Select(group => group.Key).FirstOrDefault(group => group is not null);
        if (key is null || !reaches.TryGetValue(key, out var reach) || !reach.IntegrationReachSucceeded) return null;
        var ancestors = reach.PublishedAncestors;
        return sha => AncestorSetContains(ancestors, sha);
    }

    private TaskIntegrationVerification? ResolveVerification(
        TaskInfo job,
        TaskIntegrationStatus classified,
        string? currentIntegrationSha,
        string currentIntegrationBranch,
        string? currentDeliverySha,
        Func<string, bool>? branchHistory,
        string? root,
        VerificationEvidenceReads evidence)
    {
        try
        {
            currentDeliverySha = DeliveryContainmentPolicy.FullDeliverySha(classified, currentDeliverySha);
            var ownRecord = IntegrationVerificationStore.Read(job.FolderPath);
            bool Published(string sha) => branchHistory?.Invoke(sha) == true && root is not null
                && currentIntegrationSha is not null && VerificationGraph(root, currentIntegrationSha).IsPublication(sha);
            var subject = CurrentReviewSubject(job);
            var records = job.IntegrationRecords.Where(record => !record.IsSupersedingRepair
                || subject is not null && record.DeliveryEpoch == subject.RunAttemptId
                && ReviewSubjectStore.IsValidResultSha(record.IntegrationSha)
                && Published(record.IntegrationSha!)).ToArray();
            var projected = IntegrationVerificationProjection.Resolve(
                ownRecord,
                ReadLatestMergeStep(job),
                records,
                currentIntegrationSha,
                currentIntegrationBranch,
                currentDeliverySha,
                Published,
                sha => root is not null
                    ? _git.GetNetChangeSource(root, sha) : null);
            if (IntegrationVerificationStates.PermitsCompletion(projected)
                || branchHistory is null
                || !ReviewSubjectStore.IsValidResultSha(currentDeliverySha)) return projected;
            if (root is null || currentIntegrationSha is null) return projected;
            // Every verification tree below is checked against branchHistory,
            // so the published tip covers it. Keep this graph by tip SHA across
            // index runs, including runs that later reach their deadline.
            GitAncestryGraph Graph() => VerificationGraph(root, currentIntegrationSha);
            bool ContainsInTree(string ancestor, string tree) => Graph().IsAncestor(ancestor, tree);

            // A managed metadata commit can inherit a receipt from its parent.
            // Walk back only from this delivery, stopping at the first product change.
            var inheritedCommits = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            var inspected = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            string? NeutralParent(string sha)
            {
                if (!inspected.TryGetValue(sha, out var parent))
                    inspected[sha] = parent = Graph().SingleParent(sha) is { } first
                        && _git.IsVerificationNeutralCommit(root, sha, first) ? first : null;
                return parent;
            }
            bool Covers(string tree)
            {
                if (!ReviewSubjectStore.IsValidResultSha(tree) || !Published(tree)) return false;
                if (DeliveryContainmentPolicy.TreeContainsDelivery(classified, currentDeliverySha!, ContainsInTree, tree)) return true;
                if (!Graph().IsPublication(currentDeliverySha!) || !ContainsInTree(tree, currentDeliverySha!))
                    return false;
                var inherited = IntegrationPublicationGatePolicy.InheritedReceipt(currentDeliverySha!, tree, NeutralParent);
                if (inherited is null) return false;
                inheritedCommits[tree] = inherited;
                return true;
            }

            TaskIntegrationVerification WithInheritance(TaskIntegrationVerification receipt)
                => !inheritedCommits.TryGetValue(receipt.Sha!, out var neutral) ? receipt : receipt with
                {
                    GateNeutralCommits = neutral,
                    Reason = $"{receipt.Reason} The managed delivery inherits its parent's verification.",
                };

            if (ownRecord is { State: IntegrationVerificationStates.Verified, Sha: { } ownTree }
                && IntegrationVerificationProjection.HasPassingGate(ownRecord)
                && IntegrationVerificationProjection.SameBranch(ownRecord.IntegrationBranch, currentIntegrationBranch)
                && Covers(ownTree))
                return WithInheritance(ownRecord.ToProjection() with
                {
                    Reason = $"{ownRecord.Reason} The published branch carries verified tree {ownTree} "
                        + $"at {currentIntegrationSha}, covering the current delivery's effective commits.",
                });
            var legacy = job.IntegrationRecords.FirstOrDefault(record =>
                record.Classification == IntegrationRecordClasses.IntegratedVerified && record.SourceSha is null
                && IntegrationVerificationProjection.SameBranch(record.IntegrationBranch, currentIntegrationBranch)
                && record.IntegrationSha is { } tree && Covers(tree));
            if (legacy is not null)
                return WithInheritance(PassedPublication(legacy.IntegrationSha!,
                    $"Integration record {legacy.Id} verified published tree {legacy.IntegrationSha}."));
            evidence.Stage = VerificationEvidenceStage.External;
            var external = evidence.External(job.WatchPath)
                .FirstOrDefault(record => IntegrationVerificationProjection.SameBranch(record.IntegrationBranch, currentIntegrationBranch)
                    && Covers(record.CandidateSha));
            if (external is not null)
                return WithInheritance(new TaskIntegrationVerification
                {
                    State = IntegrationVerificationStates.Verified,
                    Sha = external.CandidateSha,
                    Evidence = IntegrationVerificationEvidence.IntegrationRecord,
                    Reason = $"External suite verification on {external.VerificationHost} covered published tree {external.CandidateSha}.",
                });
            evidence.Stage = VerificationEvidenceStage.Published;
            var publishedGate = IntegrationVerificationProjection.FindPublishedGate(
                evidence.Published(job.WatchPath).Where(gate => gate.TestLevel is null or TestExecutionLevels.Full
                    || gate.SourceJobId == job.Id || gate.TreeSha == currentDeliverySha),
                currentIntegrationBranch, Published, Covers);
            if (publishedGate is not null)
                return WithInheritance(IntegrationVerificationProjection.FromPublishedGate(
                    publishedGate, currentIntegrationBranch, currentIntegrationSha));

            evidence.Stage = VerificationEvidenceStage.PostMerge;
            var postMerge = evidence.PostMerge(job.ProjectName);
            var green = postMerge?.GreenReceipts.FirstOrDefault(receipt => Covers(receipt.TipSha));
            if (green is not null)
                return WithInheritance(PassedPublication(green.TipSha,
                    $"Post-merge verification passed on {green.TipSha} at {green.AtUtc:O}."));
            // The store retains its last green SHA even after the bounded run history rolls over.
            if (postMerge?.LastGreenSha is { } retained && Covers(retained))
                return WithInheritance(PassedPublication(retained, $"Post-merge verification passed on {retained}."));

            evidence.Stage = VerificationEvidenceStage.BatchBase;
            var baseVerdicts = evidence.BaseVerdicts(job.ProjectName);
            var batch = IntegrationVerificationProjection.FindPublishedBatchBaseVerdict(baseVerdicts, Published, Covers);
            if (batch is not null)
                return WithInheritance(IntegrationVerificationProjection.FromPublishedBatchBaseVerdict(
                    batch, currentIntegrationBranch, currentIntegrationSha));
            foreach (var verdict in baseVerdicts)
                if (verdict.Outcome == "pass" && !verdict.Provisional
                    && verdict.Source is BatchGateBaseCheckSources.FullSuite or null
                    && (verdict.VerifiedSha is null || verdict.VerifiedSha == verdict.BaseSha)
                    && evidence.Exists(verdict.EvidencePath) && Covers(verdict.BaseSha)
                    && verdict.GateProfileDigest == evidence.Profile(job.ProjectName, root))
                    return WithInheritance(PassedPublication(verdict.BaseSha,
                        $"Full-suite batch base gate passed on {verdict.BaseSha} at {verdict.RecordedAtUtc:O}."));
            evidence.Stage = VerificationEvidenceStage.BatchPublication;
            foreach (var manifest in evidence.Manifests)
            {
                if (manifest.Scope.Project != job.ProjectName
                    || !IntegrationVerificationProjection.SameBranch(manifest.Scope.IntegrationBranch, currentIntegrationBranch)
                    || evidence.Publication(manifest.BatchId) is not { } publication
                    || publication.MembershipDigest != manifest.MembershipDigest || publication.PreTipSha != manifest.BaseSha
                    || publication.VerifiedRemoteSha != publication.TestedCandidateSha || !Covers(publication.TestedCandidateSha))
                    continue;
                var verdict = evidence.Verdict(manifest.BatchId, publication.BatchRunId);
                if (verdict?.Outcome == "pass" && verdict.BatchRunId == publication.BatchRunId
                    && verdict.MembershipDigest == manifest.MembershipDigest
                    && verdict.TestedCandidateSha == publication.TestedCandidateSha && evidence.Exists(verdict.EvidencePath))
                    return WithInheritance(PassedPublication(verdict.TestedCandidateSha,
                        $"Batch gate {manifest.BatchId} run {verdict.BatchRunId} passed on {verdict.TestedCandidateSha} at {verdict.CompletedAtUtc:O}."));
            }
            return postMerge?.ActiveRun is { } active && Covers(active.TipSha)
                ? projected with { CoveringPostMergeRun = active }
                : projected;
        }
        catch (OperationCanceledException) when (GitProcessBudget.Token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            evidence.Stage = VerificationEvidenceStage.Unreadable;
            SilentCatch.Note(ex, "TaskIntegrationStatusService: integration verification is best-effort");
            return new TaskIntegrationVerification
            {
                State = IntegrationVerificationStates.Unverified,
                Sha = currentIntegrationSha,
                Evidence = IntegrationVerificationEvidence.None,
                Reason = "The integration verification evidence could not be read for the current tree.",
            };
        }
    }

    private sealed partial class VerificationEvidenceReads
    {
        private readonly TaskIntegrationStatusService owner;

        public VerificationEvidenceReads(TaskIntegrationStatusService owner) => this.owner = owner;

        private readonly Dictionary<string, IReadOnlyList<ExternalPublishedVerification>> _external
            = new(FileSystemPathComparer.Instance);
        private readonly Dictionary<string, IReadOnlyList<PublishedGateEvidence>> _published
            = new(FileSystemPathComparer.Instance);
        private readonly Dictionary<string, IReadOnlyList<BatchGateBaseVerdict>> _baseVerdicts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, PostMergeAcceptanceEvidence?> _postMerge = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Root, string Tip, string Project, string Branch), BatchGateRunRecord?> _pending
            = new();
        private IReadOnlyList<BatchGateManifest>? _manifests;
        public VerificationEvidenceStage Stage { get; set; }

        public IReadOnlyList<BatchGateManifest> Manifests => _manifests ??= owner._batchGates.ListManifests();
        public BatchGateRunRecord? PendingBatch(string root, string tip, string project, string branch)
        {
            var key = (root, tip, project, branch);
            return _pending.TryGetValue(key, out var found) ? found
                : _pending[key] = owner.PendingBatchContaining(root, tip, project, branch, () => Manifests);
        }
        public IReadOnlyList<ExternalPublishedVerification> External(string path)
            => _external.TryGetValue(path, out var found) ? found : _external[path] = ExternalPublishedVerificationStore.Read(path);
        public IReadOnlyList<PublishedGateEvidence> Published(string path)
            => _published.TryGetValue(path, out var found) ? found : _published[path] = PublishedGateEvidenceStore.Read(path);
        public IReadOnlyList<BatchGateBaseVerdict> BaseVerdicts(string project)
            => _baseVerdicts.TryGetValue(project, out var found) ? found : _baseVerdicts[project] = owner._batchGates.ListBaseVerdicts(project);
        public PostMergeAcceptanceEvidence? PostMerge(string project)
            => _postMerge.TryGetValue(project, out var found) ? found : _postMerge[project] = owner.PostMergeEvidence(project);
    }

    private static TaskIntegrationVerification PassedPublication(string tree, string reason) => new()
    {
        State = IntegrationVerificationStates.Verified,
        Sha = tree,
        Evidence = IntegrationVerificationEvidence.PublishedGate,
        GateVerdict = nameof(BuildTestGateVerdict.Ok),
        Reason = reason,
    };

    internal IntegrationVerificationRecord? ReadVerificationRecord(string folder)
    {
        var path = IntegrationVerificationStore.PathFor(folder);
        var version = SidecarFileGeneration.Observe(path).Version;
        if (_verificationRecords.TryGetValue(path, out var cached) && cached.Version == version)
            return cached.Record;
        var record = IntegrationVerificationStore.Read(folder);
        if (_verificationRecords.Count >= 8192) _verificationRecords.Clear();
        _verificationRecords[path] = (version, record);
        return record;
    }

    private static bool IsPrimaryDelivery(RepositoryCommitGroup group, RepoBranchKey? primary, ReviewSubjectRecord subject)
    {
        if (group.Key is not null) return group.Key == primary;
        // Remote runners can name the reviewed checkout by an opaque repository ID.
        return !string.IsNullOrWhiteSpace(subject.Repository) && group.Commits.Any(commit =>
            string.Equals(commit.Repository, subject.Repository, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The verdict for one card given its repo's cached integration facts. A
    /// verdict is derived entirely from the target-branch ancestry of the card's attributed
    /// <c>commits[]</c> (the same list the commit widget shows): all landed →
    /// integrated, some → partial, none → pending/conflict, and no attributed
    /// commit plus no delivery ref → no-branch. The branch tip is deliberately
    /// NOT an ancestry anchor - it is a WIP snapshot the widget never shows,
    /// whose use was the AGT-2171 badge/widget self-contradiction. It remains
    /// valid evidence that a local delivery ref exists.
    /// </summary>
    private TaskIntegrationStatus ClassifyRepositories(
        TaskInfo job,
        CardIntegrationWork card,
        IReadOnlyDictionary<RepoBranchKey, RepoIntegration> reaches)
    {
        var groups = card.Groups;
        var primaryBranch = card.PrimaryBranch;
        var subject = CurrentReviewSubject(job);
        // The immutable result of the current epoch is the first proof. A
        // failed merge attempt cannot override reachability on the published
        // target ref; an older attributed commit cannot prove this epoch.
        TaskIntegrationStatus? CurrentResultStatus(ReviewSubjectRecord subject)
        {
            var subjectKey = card.PrimaryKey;
            if (subjectKey is not null && reaches.TryGetValue(subjectKey, out var subjectReach))
            {
                // AGT-3097: released is answered for the commit the verdict
                // anchors on, from the same cached reach; a curated source
                // commit never reaches main, its mapped integration commit does.
                if (AncestorSetContains(subjectReach.PublishedAncestors, subject.ResultSha))
                    return Integrated(Short(subject.ResultSha), subjectReach.IntegrationBranch,
                        DeliveryRefFor(job), "current-result-ancestor")
                        with
                        {
                            Repositories = CurrentResultRepositories(job, card, reaches, subject),
                            CurrentResultReleased = AncestorSetContains(subjectReach.ReleaseAncestors, subject.ResultSha),
                        };
                var mapped = CuratedMappingIntegrationShas(job, subject.ResultSha, subject.RunAttemptId,
                    subjectReach.IntegrationBranch, subjectReach.PublishedAncestors).ToList();
                if (mapped.Count > 0)
                {
                    var entries = CurrentResultRepositories(job, card, reaches, subject);
                    var curatedMapping = CuratedMappingIntegrationShas(job, subject.ResultSha,
                        subject.RunAttemptId, subjectReach.IntegrationBranch,
                        subjectReach.PublishedAncestors, includeOperatorCandidates: false).Any();
                    if (curatedMapping || entries.Count == groups.Count
                        && entries.All(entry => entry.OnIntegrationBranch))
                        return Integrated(Short(subject.ResultSha), subjectReach.IntegrationBranch,
                            DeliveryRefFor(job), "current-result-curated-mapping")
                            with
                            {
                                Repositories = entries,
                                PublishedResultShas = mapped,
                                CurrentResultReleased = mapped.Any(sha =>
                                    AncestorSetContains(subjectReach.ReleaseAncestors, sha)),
                            };
                }
                // AGT-3883: develop carries a net-change publication of the
                // result, not the result itself, and stays integrated when
                // develop moves on. Integrating it again would publish a
                // second, empty net change.
                if (NetChangePublication(job, subject.ResultSha, subjectKey.Root, subjectReach) is { } netChange)
                    return Integrated(Short(subject.ResultSha), subjectReach.IntegrationBranch,
                        DeliveryRefFor(job), $"current-result-net-change via {Short(netChange)}")
                        with
                        {
                            Repositories = CurrentResultRepositories(job, card, reaches, subject),
                            PublishedResultShas = [netChange],
                            CurrentResultReleased = AncestorSetContains(subjectReach.ReleaseAncestors, netChange),
                        };
                if (AncestorSetContains(subjectReach.DevelopAncestors, subject.ResultSha))
                    return MergedLocally(subjectReach.IntegrationBranch, DeliveryRefFor(job),
                        "current result is present locally", [Short(subject.ResultSha)]);
            }
            return null;
        }

        var reviewedPrimary = subject is not null && ReviewSubjectStore.IsValidResultSha(subject.ResultSha)
            ? subject : null;
        if (reviewedPrimary is not null
            && (groups.Count == 0 || groups.Count == 1 && IsPrimaryDelivery(groups[0], card.PrimaryKey, reviewedPrimary))
            && CurrentResultStatus(reviewedPrimary) is { } result)
            return result;

        if (groups.Count == 0)
        {
            return card.PrimaryKey is not null
                   && reaches.TryGetValue(card.PrimaryKey, out var primaryReach)
                ? ClassifyWithRepo(job, primaryReach)
                : UnavailableIfDelivered(ClassifyNotIntegrated(job, primaryBranch));
        }

        var repositoryEntries = new List<TaskRepositoryIntegrationStatus>(groups.Count);
        var missingByRepository = new List<string>();
        var unpublished = new List<string>();
        var integratedTotal = 0;
        var currentTotal = 0;
        var superseded = new List<TaskRepositoryCommitMembership>();
        var integratedCommits = new List<TaskCommitInfo>();
        var reachUnavailable = false;
        foreach (var group in groups)
        {
            var reach = group.Key is not null && reaches.TryGetValue(group.Key, out var found)
                ? found : null;
            reachUnavailable |= reach is null || !reach.IntegrationReachSucceeded;
            var memberships = EvaluateMemberships(job, group, LegacyPathEvidence(group, reach), reach, subject);
            var current = CurrentCommits(memberships);
            superseded.AddRange(memberships.Where(commit => commit.IntegrationRule == CommitIntegrationRules.Superseded));
            var missing = MissingCommits(current);
            var landed = current.Where(commit => commit.OnIntegrationBranch).ToList();
            integratedTotal += landed.Count;
            currentTotal += current.Count;
            integratedCommits.AddRange(group.Commits.Where(commit => landed.Any(member => member.Sha == commit.Sha)));
            if (missing.Count > 0)
                missingByRepository.Add($"{group.Repository}: {string.Join(", ", missing)}");
            if (reach is not null)
            {
                unpublished.AddRange(landed.Where(commit =>
                    commit.IntegrationRule != CommitIntegrationRules.IntegratedByContent
                    && !AncestorSetContains(reach.PublishedAncestors, commit.Sha))
                    .Select(commit => $"{group.Repository} {Short(commit.Sha)}"));
            }
            repositoryEntries.Add(RepositoryEntry(group, memberships, current, missing, reach));
        }

        var projectedBranch = repositoryEntries.FirstOrDefault()?.IntegrationBranch ?? primaryBranch;
        var delivery = integratedCommits.OrderBy(commit => commit.DeliveryGeneration ?? 0)
            .ThenBy(commit => commit.At).LastOrDefault();
        var deliveryRef = DeliveryRefFor(job);
        if (reachUnavailable)
        {
            return UnavailableIfDelivered(ClassifyNotIntegrated(
                job, projectedBranch, deliveryRef, repositoryEntries));
        }
        // A reconciled history can still carry the first run's result envelope.
        // Select a landed, current delivery ref when supersession proves it stale.
        if (superseded.Count > 0 && delivery is not null
            && !string.IsNullOrWhiteSpace(delivery.DeliveryRef ?? delivery.Branch))
            deliveryRef = TaskIntegrationBranch.Name(delivery.DeliveryRef ?? delivery.Branch, deliveryRef ?? "");
        if (currentTotal > 0 && missingByRepository.Count == 0
            && repositoryEntries.All(entry => entry.OnIntegrationBranch))
        {
            // Secondary attributions cannot prove the reviewed result in the primary checkout.
            if (reviewedPrimary is not null && !groups.Any(group => IsPrimaryDelivery(group, card.PrimaryKey, reviewedPrimary)))
            {
                if (card.PrimaryKey is null || !reaches.TryGetValue(card.PrimaryKey, out var primary)
                    || !primary.IntegrationReachSucceeded)
                    return UnavailableIfDelivered(ClassifyNotIntegrated(job, primaryBranch, deliveryRef, repositoryEntries));

                var proof = CurrentResultStatus(reviewedPrimary);
                if (proof is null)
                {
                    var repository = RepositoryLabel(reviewedPrimary.Repository, card.PrimaryKey.Root);
                    return new TaskIntegrationStatus
                    {
                        Status = IntegrationStatuses.Partial,
                        DeliveryRef = deliveryRef,
                        IntegrationBranch = primaryBranch,
                        Detail = $"missing by repository: {repository}: {Short(reviewedPrimary.ResultSha)}",
                        Repositories = repositoryEntries,
                    };
                }
                if (proof.Status == IntegrationStatuses.MergedLocally)
                    return proof with { Repositories = repositoryEntries };
            }

            var anchor = delivery!.Sha;
            var hasContentProof = repositoryEntries.SelectMany(entry => entry.Commits)
                .Any(commit => commit.IntegrationRule == CommitIntegrationRules.IntegratedByContent);
            var detail = superseded.Count == 0 && delivery.DeliveryGeneration is null && !hasContentProof
                ? "anchor-ancestor"
                : $"integrated via {Short(anchor)}"
                  + (delivery.DeliveryGeneration is { } generation ? $" (generation {generation})" : "")
                  + (hasContentProof ? "; integrated-by-content" : "")
                  + (superseded.Count == 0 ? "" : $"; {superseded.Count} earlier generation commits superseded ("
                      + string.Join("; ", superseded.Select(commit => $"{Short(commit.Sha)} superseded by {Short(commit.SupersededBySha ?? anchor)}")) + ")");
            var verdict = unpublished.Count == 0
                ? Integrated(Short(anchor), projectedBranch, deliveryRef, detail)
                : MergedLocally(projectedBranch, deliveryRef, detail, unpublished);
            return verdict with { Repositories = repositoryEntries };
        }

        if (integratedTotal > 0)
        {
            return new TaskIntegrationStatus
            {
                Status = IntegrationStatuses.Partial,
                DeliveryRef = deliveryRef,
                IntegrationBranch = projectedBranch,
                Detail = $"{integratedTotal}/{currentTotal} attributed commits integrated; "
                         + $"missing by repository: {string.Join("; ", missingByRepository)}",
                Repositories = repositoryEntries,
            };
        }

        return ClassifyNotIntegrated(job, projectedBranch, repositories: repositoryEntries);
    }

    /// <summary>
    /// AGT-2817 - per-commit membership for a verdict the current result
    /// already proved. The delivery-claim answer and the release rollup read
    /// containment from these lines, so an integrated shortcut verdict without
    /// them read as "not on the integration branch" and "release unknown".
    /// Built from the batch's cached ancestor sets only; no git process is
    /// spawned here, which is why legacy path evidence is not consulted.
    /// </summary>
    private List<TaskRepositoryIntegrationStatus> CurrentResultRepositories(
        TaskInfo job,
        CardIntegrationWork card,
        IReadOnlyDictionary<RepoBranchKey, RepoIntegration> reaches,
        ReviewSubjectRecord subject)
    {
        var entries = new List<TaskRepositoryIntegrationStatus>(card.Groups.Count);
        foreach (var group in card.Groups)
        {
            if (group.Key is null || !reaches.TryGetValue(group.Key, out var reach)
                || !reach.IntegrationReachSucceeded)
                continue;
            var memberships = EvaluateMemberships(job, group, group.Commits, reach, subject);
            var current = CurrentCommits(memberships);
            entries.Add(RepositoryEntry(group, memberships, current, MissingCommits(current), reach));
        }
        return entries;
    }

    private List<TaskRepositoryCommitMembership> EvaluateMemberships(
        TaskInfo job,
        RepositoryCommitGroup group,
        IReadOnlyList<TaskCommitInfo> commits,
        RepoIntegration? reach,
        ReviewSubjectRecord? subject)
    {
        IEnumerable<string> MappedIntegrationShas(string sha)
            => group.Commits
                .Where(commit => string.Equals(commit.Sha, sha, StringComparison.OrdinalIgnoreCase))
                .SelectMany(commit => CuratedMappingIntegrationShas(job, sha,
                    subject?.RunAttemptId ?? commit.RunAttemptId
                        ?? commit.DeliveryGeneration?.ToString(),
                    reach?.IntegrationBranch ?? group.IntegrationBranch,
                    reach?.PublishedAncestors, group.Key?.Root));

        return DeliveryGenerationPolicy.Evaluate(
            commits,
            sha => reach is not null && AncestorSetContains(reach.DevelopAncestors, sha),
            // AGT-3097: a curated-mapped source commit is released when its
            // mapped integration commit is on the release branch.
            sha => reach is not null && (AncestorSetContains(reach.ReleaseAncestors, sha)
                || MappedIntegrationShas(sha).Any(mapped => AncestorSetContains(reach.ReleaseAncestors, mapped))),
            // Content equivalence alone cannot establish delivery identity.
            // Only an explicit, epoch-bound mapping to a published SHA can.
            sha => false,
            sha => MappedIntegrationShas(sha).Any()).ToList();
    }

    private static List<TaskRepositoryCommitMembership> CurrentCommits(
        IEnumerable<TaskRepositoryCommitMembership> memberships)
        => memberships.Where(commit => commit.IntegrationRule
            is not (CommitIntegrationRules.Superseded or CommitIntegrationRules.LifecycleMarker)).ToList();

    private static List<string> MissingCommits(IEnumerable<TaskRepositoryCommitMembership> current)
        => current.Where(commit => !commit.OnIntegrationBranch).Select(commit => Short(commit.Sha)).ToList();

    /// <summary>
    /// Projects one repository line from the caller's own partition, so the
    /// line and the verdict built from the same lists cannot disagree.
    /// </summary>
    private static TaskRepositoryIntegrationStatus RepositoryEntry(
        RepositoryCommitGroup group,
        List<TaskRepositoryCommitMembership> memberships,
        IReadOnlyList<TaskRepositoryCommitMembership> current,
        IReadOnlyList<string> missing,
        RepoIntegration? reach)
    {
        var branch = reach?.IntegrationBranch ?? group.IntegrationBranch;
        return new TaskRepositoryIntegrationStatus
        {
            Repository = group.Repository,
            Commits = memberships,
            IntegrationBranch = branch,
            ReleaseBranch = BoardMergeStatusService.ReleaseBranch,
            OnIntegrationBranch = missing.Count == 0,
            OnReleaseBranch = current.All(commit => commit.OnReleaseBranch),
            Detail = reach is null
                ? $"Repository checkout is unavailable; {current.Count} current commit(s) could not be evaluated."
                : $"{current.Count - missing.Count}/{current.Count} current commits on {branch}"
                  + (missing.Count == 0 ? "." : $"; missing: {string.Join(", ", missing)}."),
        };
    }

    private IReadOnlyList<TaskCommitInfo> LegacyPathEvidence(RepositoryCommitGroup group, RepoIntegration? reach)
    {
        if (group.Key is null || reach is null || group.Commits.Count < 2
            || !group.Commits.Any(commit => commit.DeliveryGeneration is null
                && !TaskCommitSupersession.IsReplaced(commit)
                && !IsZeroFileLifecycleMarker(commit)
                && !AncestorSetContains(reach.DevelopAncestors, commit.Sha))) return group.Commits;
        return group.Commits.Select(commit =>
        {
            if (commit.Files.Count > 0 || IsZeroFileLifecycleMarker(commit)) return commit;
            var paths = _pathCache.GetOrCreateVersioned($"{group.Key.Root}\0{commit.Sha}", reach.PublishedHead ?? "",
                value => value.Count > 0 ? CacheTtl : FailureCacheTtl,
                () => ReadOnlyGitConcurrencyLimiter.Run(() => _git.GetCommitPathsAtRoot(group.Key.Root, commit.Sha)));
            return commit with { Files = paths.ToList() };
        }).ToList();
    }

    /// <summary>
    /// AGT-3883: the published commit whose <c>Agent-Studio-Net-Change-Of</c>
    /// trailer names <paramref name="resultSha"/>. Only commits the card itself
    /// recorded are candidates: its verified tree and the commit its mechanical
    /// attribution replaced the result with. Ancestry is answered from the
    /// cached published set; a trailer read is one immutable <c>git show</c>.
    /// </summary>
    private string? NetChangePublication(TaskInfo job, string resultSha, string root, RepoIntegration reach)
    {
        if (!reach.IntegrationReachSucceeded) return null;
        var record = IntegrationVerificationStore.Read(job.FolderPath);
        var candidates = new[] { record?.Sha }
            .Concat(record?.DeliveryShas ?? [])
            .Concat((job.Commits ?? [])
                .Where(commit => string.Equals(commit.Sha, resultSha, StringComparison.OrdinalIgnoreCase))
                .Select(commit => commit.SupersededBySha))
            .Where(sha => ReviewSubjectStore.IsValidResultSha(sha)
                && !string.Equals(sha, resultSha, StringComparison.OrdinalIgnoreCase)
                && AncestorSetContains(reach.PublishedAncestors, sha!))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return candidates.FirstOrDefault(sha => string.Equals(NetChangeSource(root, sha!), resultSha,
            StringComparison.OrdinalIgnoreCase));
    }

    private string? NetChangeSource(string root, string sha)
    {
        var key = root + "\0" + sha;
        if (_netChangeSources.TryGetValue(key, out var known)) return known;
        var source = ReadOnlyGitConcurrencyLimiter.Run(() => _git.GetNetChangeSource(root, sha));
        // A trailer never changes; a failed read is asked again next time.
        if (source is null) return null;
        if (_netChangeSources.Count > 4096) _netChangeSources.Clear();
        _netChangeSources[key] = source;
        return source;
    }

    private bool IsIntegratedByContent(string root, RepoIntegration reach, string sha)
    {
        if (reach.PublishedHead is null) return false;
        return _contentCache.GetOrCreateVersioned(
            $"{root}\0{reach.IntegrationBranch}\0{sha}",
            reach.PublishedHead,
            value => value is null ? FailureCacheTtl : CacheTtl,
            () => ReadOnlyGitConcurrencyLimiter.Run(() => _git.IsIntegratedByContent(root, reach.PublishedHead, sha))) == true;
    }

    /// <summary>
    /// The published integration SHAs an explicit, epoch-bound curated mapping
    /// names for <paramref name="sourceSha"/>. Empty when no mapping proves it.
    /// </summary>
    private IEnumerable<string> CuratedMappingIntegrationShas(TaskInfo job, string sourceSha,
        string? deliveryEpoch, string branch, HashSet<string>? publishedAncestors, string? root = null,
        bool includeOperatorCandidates = true)
    {
        if (publishedAncestors is null || string.IsNullOrWhiteSpace(deliveryEpoch)) return [];
        var subject = CurrentReviewSubject(job);
        return job.IntegrationRecords.Where(record =>
                (record.Classification == IntegrationRecordClasses.CuratedMapping
                    && string.Equals(record.SourceSha, sourceSha, StringComparison.OrdinalIgnoreCase)
                    || record.IsSupersedingRepair && subject is not null
                    && string.Equals(record.SourceSha, subject.ResultSha, StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(sourceSha, subject.ResultSha, StringComparison.OrdinalIgnoreCase)
                        || record.CommitShas.Contains(sourceSha, StringComparer.OrdinalIgnoreCase))
                    || includeOperatorCandidates
                    && record.Classification == IntegrationRecordClasses.IntegratedVerified
                    && record.Id.StartsWith("operator-candidate-", StringComparison.Ordinal)
                    && subject is not null
                    && string.Equals(record.SourceSha, subject.ResultSha, StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(sourceSha, subject.ResultSha, StringComparison.OrdinalIgnoreCase)
                        || record.CommitShas.Contains(sourceSha, StringComparer.OrdinalIgnoreCase)))
                && string.Equals(record.DeliveryEpoch, deliveryEpoch, StringComparison.Ordinal)
                && IntegrationVerificationProjection.SameBranch(record.IntegrationBranch, branch)
                && record.IntegrationSha?.Length == 40
                && AncestorSetContains(publishedAncestors, record.IntegrationSha))
            .Select(record => record.IntegrationSha!);
    }

    internal static ReviewSubjectRecord? CurrentReviewSubject(TaskInfo job)
    {
        var subject = ReviewSubjectStore.Read(job.FolderPath);
        if (subject is null) return null;
        var attributed = AttributedCommitRecords(job, includeSuperseded: true);
        var latestGeneration = attributed.Where(commit => commit.DeliveryGeneration.HasValue)
            .Select(commit => commit.DeliveryGeneration!.Value)
            .DefaultIfEmpty(0).Max();
        var matching = attributed.Where(commit =>
            string.Equals(commit.RunAttemptId, subject.RunAttemptId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(commit.ResultSha, subject.ResultSha, StringComparison.OrdinalIgnoreCase)).ToArray();
        // A retained earlier envelope is history once a newer attributed
        // generation exists. It cannot prove the current delivery. Commits that
        // the integration of this delivery rewrote do not retire it (AGT-5873).
        return matching.Length > 0 && matching.All(commit =>
            TaskCommitSupersession.IsReplacedByLaterDelivery(commit)
            || (commit.DeliveryGeneration ?? 0) < latestGeneration) ? null : subject;
    }

    private List<RepositoryCommitGroup> BuildRepositoryGroups(
        TaskInfo job, Dictionary<string, string?> origins, string? primaryRoot,
        string primaryBranch, RepositoryLookup repositories, Func<string, string> branchFor)
    {
        var commits = AttributedCommitRecords(job, includeSuperseded: true);
        if (commits.Count == 0) return [];

        var subject = CurrentReviewSubject(job);
        List<TaskCommitInfo> RepositoryDelivery(IEnumerable<TaskCommitInfo> group)
        {
            // A review in one repository cannot retire a different repository's delivery.
            if (subject is null || string.IsNullOrWhiteSpace(subject.RunAttemptId)) return group.ToList();
            var epochCommits = group.Where(commit =>
                string.Equals(commit.RunAttemptId, subject.RunAttemptId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(commit.ResultSha, subject.ResultSha, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (epochCommits.Count == 0) return group.ToList();
            // AGT-5873: the published commit of a net-change integration keeps the
            // producer of the oldest commit it replaced, often an earlier round.
            // It carries this delivery, so it is checked as part of it.
            var published = epochCommits
                .Where(commit => !TaskCommitSupersession.IsReplacedByLaterDelivery(commit))
                .Select(commit => commit.SupersededBySha)
                .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var generation = epochCommits.Max(commit => commit.DeliveryGeneration);
            epochCommits.AddRange(group
                .Where(commit => published.Contains(commit.Sha) && !epochCommits.Any(epoch =>
                    string.Equals(epoch.Sha, commit.Sha, StringComparison.OrdinalIgnoreCase)))
                .Select(commit => commit with { DeliveryGeneration = generation }).ToList());
            return epochCommits;
        }

        string? primaryOrigin = null;
        if (!string.IsNullOrWhiteSpace(primaryRoot)
            && !origins.TryGetValue(primaryRoot, out primaryOrigin))
        {
            primaryOrigin = _readOriginUrl(primaryRoot);
            origins[primaryRoot] = primaryOrigin;
        }
        return commits
            .GroupBy(commit => repositories.Canonical(RepositoryIdentity(commit, primaryOrigin)),
                StringComparer.OrdinalIgnoreCase)
            .Select(group => ResolveRepositoryGroup(group.Key, RepositoryDelivery(group), primaryRoot, primaryOrigin,
                primaryBranch, repositories, branchFor))
            .ToList();
    }

    private static RepositoryCommitGroup ResolveRepositoryGroup(
        string repository,
        List<TaskCommitInfo> commits,
        string? primaryRoot,
        string? primaryOrigin,
        string primaryBranch,
        RepositoryLookup repositories,
        Func<string, string> branchFor)
    {
        if (repositories.Registered(repository) is { } registered)
        {
            var branch = branchFor(registered.Project);
            return new RepositoryCommitGroup(registered.Label, commits,
                registered.Root is null ? null : new RepoBranchKey(registered.Root, branch), branch);
        }

        if (!string.IsNullOrWhiteSpace(primaryRoot)
            && (string.IsNullOrWhiteSpace(commits[0].Repository)
                || SameRepository(repository, primaryOrigin)
                || string.Equals(repository, RepositoryLabel(primaryOrigin, primaryRoot), StringComparison.OrdinalIgnoreCase)))
        {
            return new RepositoryCommitGroup(
                RepositoryLabel(repository, primaryRoot),
                commits,
                new RepoBranchKey(primaryRoot, primaryBranch),
                primaryBranch);
        }

        if (Directory.Exists(repository))
        {
            var branch = commits.Select(commit => commit.Branch)
                .FirstOrDefault(value => string.Equals(value, "develop", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, "main", StringComparison.OrdinalIgnoreCase))
                ?? "main";
            return new RepositoryCommitGroup(
                RepositoryLabel(repository, repository),
                commits,
                new RepoBranchKey(repository, branch),
                branch, repository);
        }

        return new RepositoryCommitGroup(
            RepositoryLabel(repository, repository),
            commits,
            null,
            commits.Select(commit => commit.Branch).FirstOrDefault(branch => branch is "develop" or "main") ?? "main",
            repository);
    }

    private static IReadOnlyList<string> RepositoryAliases(ProjectRecord project)
    {
        var values = new List<string> { project.Id, project.DisplayName };
        if (!string.IsNullOrWhiteSpace(project.RepositoryPath))
        {
            values.Add(project.RepositoryPath);
            values.Add(RepositoryLabel(project.RepositoryPath, project.RepositoryPath));
        }
        foreach (var url in project.Urls.Where(url =>
                     string.Equals(url.Id, "repo", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(url.Label, "repository", StringComparison.OrdinalIgnoreCase)))
        {
            values.Add(url.Url);
            values.Add(RepositoryLabel(url.Url, url.Url));
            var id = RepositoryIdentityContract.FromUrl(url.Url);
            if (id is not null) values.Add(id);
        }
        return values;
    }

    // One registry snapshot and one resolution per repository identity per lookup.
    // The next lookup still reads current settings and checkout state.
    private sealed class RepositoryLookup(TaskIntegrationStatusService owner)
    {
        private IReadOnlyList<(ProjectRecord Project, IReadOnlyList<string> Aliases)>? _projects;
        private readonly Dictionary<string, string> _canonical = new(StringComparer.Ordinal);
        private readonly Dictionary<string, RegisteredRepository?> _registered = new(StringComparer.OrdinalIgnoreCase);
        private string? _version;

        public string Version(Func<string, string> branchFor)
            => _version ??= CanonicalFields.Sha256Hex(Projects.SelectMany(entry => new[]
            {
                entry.Project.Id, entry.Project.DisplayName, RegisteredRepositoryLabel(entry.Project),
                FirstExistingDirectory(entry.Project.RepositoryPath, entry.Project.RootPath),
                branchFor(entry.Project.DisplayName), string.Join("\0", entry.Aliases),
            }).ToArray());

        private IReadOnlyList<(ProjectRecord Project, IReadOnlyList<string> Aliases)> Projects
            => _projects ??= ReadProjects();

        private IReadOnlyList<(ProjectRecord Project, IReadOnlyList<string> Aliases)> ReadProjects()
        {
            try
            {
                return owner._registry?.List().Select(project => (project, RepositoryAliases(project))).ToArray() ?? [];
            }
            catch (Exception ex)
            {
                SilentCatch.Note(ex, "TaskIntegrationStatusService: registry repository lookup is best-effort");
                return [];
            }
        }

        public string Canonical(string repository)
        {
            if (_canonical.TryGetValue(repository, out var found)) return found;
            var id = RepositoryIdentityContract.FromUrl(repository);
            var project = Projects.FirstOrDefault(entry =>
                entry.Aliases.Contains(repository, StringComparer.OrdinalIgnoreCase)
                || (id is not null && entry.Aliases.Contains(id, StringComparer.OrdinalIgnoreCase))).Project;
            return _canonical[repository] = project?.Id ?? repository.Trim().TrimEnd('/', '\\');
        }

        public RegisteredRepository? Registered(string repository)
        {
            if (_registered.TryGetValue(repository, out var found)) return found;
            var project = Projects.FirstOrDefault(entry =>
                entry.Aliases.Contains(repository, StringComparer.OrdinalIgnoreCase)).Project;
            return _registered[repository] = project is null ? null : new RegisteredRepository(
                project.DisplayName, RegisteredRepositoryLabel(project),
                FirstExistingDirectory(project.RepositoryPath, project.RootPath));
        }
    }

    private sealed record RegisteredRepository(string Project, string Label, string? Root);

    private static string RepositoryIdentity(TaskCommitInfo commit, string? primaryOrigin)
        => commit.Repository?.Trim()
            ?? primaryOrigin?.Trim()
            ?? "repository";

    private static bool SameRepository(string value, string? other)
        => !string.IsNullOrWhiteSpace(other)
            && (string.Equals(value.Trim().TrimEnd('/', '\\'), other.Trim().TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase)
                || string.Equals(RepositoryIdentityContract.FromUrl(value), RepositoryIdentityContract.FromUrl(other), StringComparison.Ordinal));

    private static string RepositoryLabel(string? identity, string? fallback)
    {
        var source = string.IsNullOrWhiteSpace(identity) ? fallback : identity;
        if (string.IsNullOrWhiteSpace(source)) return "repository";
        var trimmed = source.Trim().TrimEnd('/', '\\');
        var separator = Math.Max(trimmed.LastIndexOf('/'), Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf(':')));
        var label = separator >= 0 ? trimmed[(separator + 1)..] : trimmed;
        return label.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? label[..^4] : label;
    }

    private static string RegisteredRepositoryLabel(ProjectRecord project)
    {
        var repositoryUrl = project.Urls.FirstOrDefault(url =>
            string.Equals(url.Id, "repo", StringComparison.OrdinalIgnoreCase)
            || string.Equals(url.Label, "repository", StringComparison.OrdinalIgnoreCase))?.Url;
        return RepositoryLabel(repositoryUrl, project.RepositoryPath ?? project.DisplayName);
    }

    private static string? FirstExistingDirectory(params string?[] candidates)
        => candidates.FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate));

    private TaskIntegrationStatus ClassifyWithRepo(TaskInfo job, RepoIntegration reach)
    {
        var branchName = reach.IntegrationBranch;
        var deliveryRef = DeliveryRefFor(job);
        if (!reach.IntegrationReachSucceeded)
            return UnavailableIfDelivered(ClassifyNotIntegrated(job, branchName, deliveryRef));

        var reviewedResultSha = ReviewSubjectStore.Read(job.FolderPath)?.ResultSha;
        if (AttributedCommitRecords(job, includeSuperseded: true).Count == 0
            && !string.IsNullOrWhiteSpace(reviewedResultSha)
            && AncestorSetContains(reach.DevelopAncestors, reviewedResultSha))
        {
            return IntegratedOrLocal(reach, [reviewedResultSha], branchName, deliveryRef,
                Short(reviewedResultSha), "reviewed-result-ancestor");
        }
        return ClassifyNotIntegrated(job, branchName, deliveryRef);
    }

    private static TaskIntegrationStatus UnavailableIfDelivered(TaskIntegrationStatus status)
        => status.Status == IntegrationStatuses.NoBranch
            ? status
            : status with
            {
                ReachUnavailable = true,
                Detail = "Git reach to the integration branch is unavailable. Re-check when the repository is reachable.",
            };

    /// <summary>
    /// Splits a not-integrated card into conflict-skipped / pending / no-branch. A
    /// recorded merge-into-develop conflict / error wins (the work was NOT merged
    /// and needs a human); only a card with neither an attributed commit nor an
    /// evidenced delivery ref is no-branch; otherwise the work simply has not
    /// landed yet - pending.
    /// </summary>
    private TaskIntegrationStatus ClassifyNotIntegrated(
        TaskInfo job,
        string branchName,
        string? deliveryRef = null,
        List<TaskRepositoryIntegrationStatus>? repositories = null)
    {
        deliveryRef ??= DeliveryRefFor(job);
        var anchor = AnchorFor(job);
        var recordedFailure = ReadIntegrationFailure(job);

        // AGT-3461: a card with no attributed commit whose task branch the merge
        // runner found missing (typically a parent card whose work landed through its
        // child cards) has nothing to integrate. The NoTaskBranch attempt is
        // not a conflict; it settles on the terminal no-branch status.
        if (anchor == null
            && (deliveryRef == null
                || recordedFailure?.Code == AcceptedIntegrationFailureCodes.NoTaskBranch)
            && (recordedFailure is null
                || recordedFailure.Code == AcceptedIntegrationFailureCodes.NoTaskBranch))
        {
            return new TaskIntegrationStatus
            {
                Status = IntegrationStatuses.NoBranch,
                DeliveryRef = null,
                IntegrationBranch = branchName,
                Detail = "No delivery ref or attributed commit to integrate.",
                Repositories = repositories ?? [],
            };
        }

        if (recordedFailure is { } failure)
        {
            var visibleReason = VisibleFailureReason(job, branchName, failure);
            var failedStep = failure.Code == AcceptedIntegrationFailureCodes.IntegrationPushBlocked
                ? ReadLatestPushStep(job) : ReadLatestMergeStep(job);
            var hostWait = failure.Code == AcceptedIntegrationFailureCodes.GateEnvironmentFailure
                && job.State == TaskStates.AutoReview
                ? GateFailureRouter.ReadHostWait(job, failedStep) : null;
            if (hostWait?.ParkReason is { } waitingReason)
                visibleReason = $"{waitingReason} {visibleReason}";
            var evidenceExcerpt = ReadFailureEvidence(job.FolderPath, failedStep);
            // CAC-18: a gate environment failure (toolchain/bundler crash before
            // test discovery) is never a product failure. It must not read as a
            // conflict or a partial delivery - the card stays Pending with the
            // gate-environment reason visible on the chip and Evidence tab, and
            // is eligible to be accepted again instead of needing a steer round.
            // AGT-2849 joins the same family: a gate that was killed before it
            // could answer is a host fault, not a verdict on the delivery.
            // 2 November 2026: a fetch refused for a missing credential is the
            // same kind of host fault and waits on the same bounded replay.
            // Integration command timeouts already spent their automatic retries.
            // AGT-4802: a rolled-back attribution write is a store fault too.
            if (failure.Code is AcceptedIntegrationFailureCodes.GateEnvironmentFailure
                or AcceptedIntegrationFailureCodes.GateInterrupted
                or AcceptedIntegrationFailureCodes.GitCredentialUnavailable
                or AcceptedIntegrationFailureCodes.GitCommandTimeout
                or AcceptedIntegrationFailureCodes.ReviewedAttributionPending
                || failure is { Code: AcceptedIntegrationFailureCodes.RebaseAttributionFailed, ReplayAvailable: true })
            {
                var prefix = failure.Code switch
                {
                    AcceptedIntegrationFailureCodes.GateInterrupted => "gate interrupted",
                    AcceptedIntegrationFailureCodes.GitCredentialUnavailable => "git credential unavailable",
                    AcceptedIntegrationFailureCodes.GitCommandTimeout => "integration environment",
                    AcceptedIntegrationFailureCodes.RebaseAttributionFailed => "rebase attribution",
                    AcceptedIntegrationFailureCodes.ReviewedAttributionPending => "reviewed attribution pending",
                    _ => "gate environment",
                };
                return new TaskIntegrationStatus
                {
                    Status = IntegrationStatuses.Pending,
                    DeliveryRef = deliveryRef,
                    IntegrationBranch = branchName,
                    Detail = hostWait is null ? $"{prefix}: {visibleReason}" : visibleReason,
                    Repositories = repositories ?? [],
                    Failure = new TaskIntegrationFailure
                    {
                        Code = failure.Code,
                        Label = hostWait is null ? failure.Label : "Waiting for the gate host",
                        Reason = visibleReason,
                        Stage = failedStep?.StepId,
                        EvidenceExcerpt = evidenceExcerpt,
                        RebaseRecoveryAvailable = failure.RebaseRecoveryAvailable,
                        ReplayAvailable = failure.ReplayAvailable,
                        FailureClass = failure.FailureClass,
                        FailureSignature = failure.FailureSignature,
                    },
                };
            }

            return new TaskIntegrationStatus
            {
                Status = IntegrationStatuses.ConflictSkipped,
                DeliveryRef = deliveryRef,
                IntegrationBranch = branchName,
                Detail = visibleReason,
                Repositories = repositories ?? [],
                Failure = new TaskIntegrationFailure
                {
                    Code = failure.Code,
                    Label = failure.Label,
                    Reason = visibleReason,
                    Stage = failedStep?.StepId,
                    EvidenceExcerpt = evidenceExcerpt,
                    RebaseRecoveryAvailable = failure.RebaseRecoveryAvailable,
                    ReplayAvailable = failure.ReplayAvailable,
                    FailureClass = failure.FailureClass,
                    FailureSignature = failure.FailureSignature,
                    ConflictReport = failure.ConflictReport,
                },
            };
        }

        return new TaskIntegrationStatus
        {
            Status = IntegrationStatuses.Pending,
            DeliveryRef = deliveryRef,
            IntegrationBranch = branchName,
            Detail = deliveryRef is null
                ? $"Accepted work is not yet in {branchName}."
                : $"Delivery ref '{deliveryRef}' is not yet integrated into {branchName}.",
            Repositories = repositories ?? [],
        };
    }

    /// <summary>
    /// AGT-2849 - the publication boundary. Ancestry in the repository's graph
    /// proves the delivery is present; only the pushed <c>origin/&lt;branch&gt;</c>
    /// proves it is integrated. A merge that lives in a local branch or in the
    /// Studio-owned integration worktree survives exactly as long as the next
    /// rollback lets it, and no other machine can see it at all, so it is
    /// reported as <see cref="IntegrationStatuses.MergedLocally"/> and names the
    /// commits the remote branch cannot reach.
    /// </summary>
    private static TaskIntegrationStatus IntegratedOrLocal(
        RepoIntegration reach,
        IEnumerable<string> proving,
        string branchName,
        string? deliveryRef,
        string sha,
        string detail)
    {
        var unpublished = proving
            .Where(candidate => !AncestorSetContains(reach.PublishedAncestors, candidate))
            .Select(Short)
            .ToList();
        return unpublished.Count == 0
            ? Integrated(sha, branchName, deliveryRef, detail)
            : MergedLocally(branchName, deliveryRef, detail, unpublished);
    }

    private static TaskIntegrationStatus MergedLocally(
        string branchName,
        string? deliveryRef,
        string detail,
        IReadOnlyList<string> unpublished) => new()
    {
        Status = IntegrationStatuses.MergedLocally,
        DeliveryRef = deliveryRef,
        IntegrationBranch = branchName,
        Detail = $"{detail}; merged into {branchName} locally only - "
                 + $"not reachable from origin/{branchName}: {string.Join(", ", unpublished)}",
    };

    private static TaskIntegrationStatus Integrated(
        string sha,
        string branchName,
        string? deliveryRef,
        string detail) => new()
    {
        Status = IntegrationStatuses.Integrated,
        Sha = sha,
        DeliveryRef = deliveryRef,
        IntegrationBranch = branchName,
        Detail = detail,
    };

    /// <summary>
    /// Projects the same delivery-ref resolution used by acceptance onto the
    /// card. Immutable result refs, attributed commit branches, and canonical
    /// runner refs are durable card truth. The resolver's final
    /// <c>task/&lt;slug&gt;</c> compatibility value is only surfaced when
    /// provenance proves that a local task branch actually existed; otherwise
    /// it would recreate the ghost badge this projection is meant to remove.
    /// </summary>
    internal static string? DeliveryRefFor(TaskInfo job)
    {
        var resolved = DeliveryRefResolver.Resolve(job.Id, job.FolderPath);
        if (resolved.Source != DeliveryRefSource.LocalTaskFallback)
            return resolved.Ref;

        var attributedBranch = job.Commits
            .LastOrDefault(commit => !string.IsNullOrWhiteSpace(commit.Branch))
            ?.Branch
            ?? job.Commit?.Branch;
        if (!string.IsNullOrWhiteSpace(attributedBranch))
            return TaskIntegrationBranch.Name(attributedBranch, resolved.Ref);

        var hasLocalBranchEvidence = job.Provenance?.Transitions.Any(transition =>
            !string.IsNullOrWhiteSpace(transition.BranchTip)) == true;
        if (!hasLocalBranchEvidence)
            return null;

        return string.IsNullOrWhiteSpace(job.Provenance?.Branch)
            ? resolved.Ref
            : TaskIntegrationBranch.Name(job.Provenance!.Branch, resolved.Ref);
    }

    internal TaskIntegrationFailure? ReadRuntimeCatalogStatus(TaskInfo job)
    {
        if (!GateEnvironmentRetryFactsReader.Lanes.Contains(job.State)) return null;
        var record = _pipelineLog.Read(job.FolderPath);
        var subject = ReviewSubjectStore.Read(job.FolderPath);
        var wait = MergeIntoDevelopRunner.ReadRuntimeCatalogWait(record, subject?.ResultSha);
        var merge = record?.Steps.LastOrDefault(step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        var push = record?.Steps.LastOrDefault(step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId);
        var legacy = merge is { Status: PipelineStepStatus.Failed } && LegacyRuntimeCatalogRefusal(merge)
            ? merge
            : push is { Status: PipelineStepStatus.Failed } && LegacyRuntimeCatalogRefusal(push)
                && (merge?.CompletedAt is not { } latest || latest <= push.CompletedAt
                    || LegacyRuntimeCatalogRefusal(merge))
                ? push : null;
        if ((wait ?? legacy) is not { } evidence) return null;
        var code = wait?.Verdict ?? RuntimeAssetPublicationPolicy.CatalogWaiting;
        return new TaskIntegrationFailure
        {
            Code = code,
            Label = wait is null ? "Runtime catalog blocked publication"
                : code == RuntimeAssetPublicationPolicy.CatalogTimedOut
                    ? "Runtime catalog wait expired" : "Waiting for the runtime catalog",
            Reason = (ReferenceEquals(evidence, push) && wait is null ? evidence.VerdictSummary : null)
                ?? evidence.Reason ?? evidence.VerdictSummary ?? "Runtime compatibility evidence is unavailable.",
            Stage = evidence.StepId,
            ReplayAvailable = true,
        };
    }

    private static bool LegacyRuntimeCatalogRefusal(PipelineStepExecution step)
        => MonolithTransitionAdapter.PublicationAwaitsCatalog(step.Verdict)
            || MonolithTransitionAdapter.PublicationAwaitsCatalog(step.FailureCode)
            || new[] { RuntimeAssetPublicationPolicy.EvidenceUnavailable, RuntimeAssetPublicationPolicy.EvidenceChanged }
                .Any(status => step.Reason?.StartsWith($"Publication failed ({status});", StringComparison.Ordinal) == true
                    || step.Reason?.StartsWith($"Publication refused ({status}).", StringComparison.Ordinal) == true
                    || step.Reason == $"Push of the integration branch to origin failed ({status}).");

    /// <summary>
    /// Reads and classifies the deferred merge-into-develop step outcome from
    /// the card's local <c>pipeline-execution.json</c>. Local file read only (no
    /// git spawn); best-effort. Legacy steps without a persisted failure code
    /// are classified from their stable verdict and reason vocabulary.
    /// </summary>
    private AcceptedIntegrationFailure? ReadIntegrationFailure(TaskInfo job)
    {
        if (!AcceptanceIntegrationPolicy.IsIntegrationRequired(job)) return null;

        var step = ReadLatestMergeStep(job);
        if (string.Equals(step?.Verdict, "operator-override", StringComparison.OrdinalIgnoreCase))
            return null;

        if (step is not null)
        {
            var mergeFailure = AcceptedIntegrationFailurePolicy.Classify(
                step.Status,
                step.Verdict,
                step.Reason,
                step.VerdictSummary,
                step.FailureCode);
            if (mergeFailure?.Code == AcceptedIntegrationFailureCodes.BuildGateFailed
                && job.State == TaskStates.Escalated
                && job.ParkedBlocker is { BlockerType: GateFailureParkCategories.Undecidable,
                    Cause: LaneChangeCauses.AcceptanceIntegrationFailed })
            {
                // Older parks predate the replayable failure code.
                var triage = GateFailureRouter.Classify(mergeFailure.Code,
                    GateFailureRouter.DeliverySha(job) is { } sha ? GateFailureRouter.NewestGateLog(job.FolderPath, sha) : null, step);
                var previous = GateFailureRouter.ReadReceipt(job.FolderPath);
                var repeatsRetryablePark = previous is { Triage.CanReplayEvidence: true,
                    Route.Action: GateFailureRouteAction.ParkUndecidable, DeliverySha: not null }
                    && string.Equals(previous.DeliverySha, ReviewSubjectStore.Read(job.FolderPath)?.ResultSha,
                        StringComparison.OrdinalIgnoreCase);
                if ((triage.CanReplayEvidence || (triage.Class == Gates.GateFailureClasses.Undecidable && repeatsRetryablePark))
                    && AcceptedIntegrationFailurePolicy.Classify(step.Status, step.Verdict, triage.ReasonLine,
                        step.VerdictSummary, AcceptedIntegrationFailureCodes.GateEvidenceUndecidable) is { } evidenceFailure)
                    mergeFailure = evidenceFailure;
            }
            if (mergeFailure is not null)
            {
                if (mergeFailure.Code == AcceptedIntegrationFailureCodes.GateEvidenceUndecidable
                    && job.State == TaskStates.Escalated)
                {
                    // The park receipt records the review lookup at the time of routing.
                    // A recovered lookup or a newer review can change the answer.
                    mergeFailure = mergeFailure with { ReplayAvailable = HasCurrentPassedReview(job) };
                }
                return mergeFailure with { ConflictReport = step.ConflictReport };
            }
        }

        // AGT-2688: the merge into the integration branch can succeed locally
        // while the deferred push to origin does not (main/develop lineage
        // block, or a genuinely diverged remote). That must not fall through to
        // plain "pending" - surface the push step's own terminal failure so
        // acceptance alarms instead of looping.
        var pushStep = ReadLatestPushStep(job);
        if (pushStep is null) return null;
        return AcceptedIntegrationFailurePolicy.Classify(
            pushStep.Status,
            pushStep.Verdict,
            pushStep.Reason,
            pushStep.VerdictSummary,
            pushStep.FailureCode);
    }

    internal bool HasCurrentPassedReview(TaskInfo job)
        => _attemptAuthority is not null
            && GateEnvironmentRetryService.HasPassedReview(_attemptAuthority, _logger,
                job.Key ?? job.TaskKey, GateFailureRouter.DeliverySha(job)).Passed;

    private static string? ReadFailureEvidence(string folder, PipelineStepExecution? step)
    {
        if (step is null) return null;
        if (string.IsNullOrWhiteSpace(step.EvidenceRef)) return step.VerdictSummary;
        try
        {
            if (Path.IsPathRooted(step.EvidenceRef)) return step.VerdictSummary;
            var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
            var path = Path.GetFullPath(Path.Combine(folder, step.EvidenceRef));
            if (!path.StartsWith(root, StringComparison.Ordinal) || !File.Exists(path))
                return step.VerdictSummary;
            using var stream = File.OpenRead(path);
            var bytes = new byte[Math.Min(2048, (int)Math.Min(stream.Length, int.MaxValue))];
            var count = stream.Read(bytes);
            return System.Text.Encoding.UTF8.GetString(bytes, 0, count);
        }
        catch (IOException) { return step.VerdictSummary; }
        catch (UnauthorizedAccessException) { return step.VerdictSummary; }
    }

    private static string VisibleFailureReason(
        TaskInfo job,
        string branchName,
        AcceptedIntegrationFailure failure)
    {
        if (failure.Code != AcceptedIntegrationFailureCodes.MergeConflict)
            return failure.Reason;

        var delivery = ReviewSubjectStore.Read(job.FolderPath)?.ResultRef
            ?? WorktreeTaskLifecycle.BranchFor(job.Id);
        return $"{failure.Reason} Start the integration recovery action to run a steer round: "
               + $"rebase '{delivery}' onto the current integration branch '{branchName}', "
               + "resolve the conflicts, and deliver the updated branch.";
    }

    /// <summary>
    /// AGT-5873: the card's own records say that its current delivery was
    /// integrated. Independent of the computed status, so the reconciler can
    /// recognise a verdict that contradicts the recorded outcome.
    /// </summary>
    internal bool HasRecordedIntegration(TaskInfo job)
    {
        var subject = ReviewSubjectStore.Read(job.FolderPath);
        if (subject is null || !ReviewSubjectStore.IsValidResultSha(subject.ResultSha)) return false;
        var latestAttempt = job.Commits.Where(commit => commit.DeliveryGeneration.HasValue)
            .MaxBy(commit => commit.DeliveryGeneration)?.DeliveryAttemptId;
        if (!string.IsNullOrWhiteSpace(latestAttempt)
            && !string.Equals(latestAttempt, subject.RunAttemptId, StringComparison.OrdinalIgnoreCase)) return false;

        if (ReadVerificationRecord(job.FolderPath) is
                { State: IntegrationVerificationStates.Verified, GateFailed: false } verified
            && verified.DeliveryShas.Contains(subject.ResultSha, StringComparer.OrdinalIgnoreCase)) return true;
        if (job.IntegrationRecords.Any(record =>
                record.Classification is IntegrationRecordClasses.CuratedMapping or IntegrationRecordClasses.IntegratedVerified
                && ReviewSubjectStore.IsValidResultSha(record.IntegrationSha)
                && string.Equals(record.SourceSha, subject.ResultSha, StringComparison.OrdinalIgnoreCase))) return true;
        // The merge step names no delivery; it belongs to this one when it
        // finished after the delivery was completed.
        return subject.CompletedAtUtc != default
            && ReadLatestMergeStep(job) is { Status: PipelineStepStatus.Passed, CompletedAt: { } mergedAt,
                Verdict: "merged" or "merged-after-rebase" or "already-merged" or "already-on-integration-branch" }
            && mergedAt.ToUniversalTime() >= subject.CompletedAtUtc.UtcDateTime;
    }

    internal PipelineStepExecution? ReadLatestMergeStep(TaskInfo job)
    {
        try
        {
            return _pipelineLog.Read(job.FolderPath)?.Steps.LastOrDefault(step =>
                string.Equals(
                    step.StepId,
                    PipelineCatalogue.MergeIntoDevelopStepId,
                    StringComparison.Ordinal));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "integration-status pipeline read failed for project={Project} job={JobId}",
                job.ProjectName,
                job.Id);
            return null;
        }
    }

    private PipelineStepExecution? ReadLatestPushStep(TaskInfo job)
    {
        try
        {
            return _pipelineLog.Read(job.FolderPath)?.Steps.LastOrDefault(step =>
                string.Equals(
                    step.StepId,
                    PipelineCatalogue.MergeIntoDevelopPushStepId,
                    StringComparison.Ordinal));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "integration-status push-step read failed for project={Project} job={JobId}",
                job.ProjectName,
                job.Id);
            return null;
        }
    }

    /// <summary>
    /// A "decided" attempt needs an operator or a steer round to move forward.
    /// Deliberately excludes <c>gate-environment-failure</c> (CAC-18): a
    /// toolchain/bundler crash before test discovery is not something the
    /// delivery can fix, so <see cref="ResolveAcceptedIntegrationRecovery"/>
    /// falls through to its plain <c>Retry</c> decision instead, and the next
    /// recovery sweep re-runs the gate automatically.
    /// </summary>
    private static bool IsDecidedIntegrationAttempt(PipelineStepExecution? step)
    {
        if (step is null) return false;
        if (string.Equals(step.Verdict, "conflict", StringComparison.OrdinalIgnoreCase)
            || string.Equals(step.Verdict, "pushed-for-review", StringComparison.OrdinalIgnoreCase)
            || string.Equals(step.Verdict, "gate-failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(step.Verdict, "error", StringComparison.OrdinalIgnoreCase)
            || string.Equals(step.Verdict, "no-branch", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// The card anchor read entirely from the persisted board payload (no git
    /// spawn): the latest attributed TASK commit SHA. Null when the card committed
    /// nothing. Mirrors <see cref="BoardMergeStatusService.AnchorFor"/>.
    /// </summary>
    internal static string? AnchorFor(TaskInfo job)
    {
        var attributed = AttributedCommits(job);
        return attributed.Count == 0 ? null : attributed[^1];
    }

    /// <summary>
    /// The attributed commit SHAs the card's commit widget renders (oldest →
    /// newest), read entirely from the persisted board payload (no git spawn).
    /// Falls back to the legacy single <see cref="TaskInfo.Commit"/> when the list
    /// is empty, and drops blank SHAs plus zero-file platform lifecycle markers.
    /// A marker-shaped commit with changed files remains integrable work unless
    /// a later delivery attempt explicitly superseded it. Superseded entries
    /// remain in <c>commits[]</c> as history but are not current integration
    /// expectations. Empty when the card committed nothing.
    /// </summary>
    internal static IReadOnlyList<string> AttributedCommits(TaskInfo job)
        => AttributedCommits(job, null);

    internal static IReadOnlyList<TaskCommitInfo> AttributedCommitRecords(TaskInfo job, bool includeSuperseded = false)
    {
        var source = job.Commits.Count > 0
            ? job.Commits
            : job.Commit is null ? [] : [job.Commit];
        return source
            .Where(commit => !string.IsNullOrWhiteSpace(commit.Sha)
                && (includeSuperseded || !TaskCommitSupersession.IsSuperseded(commit)))
            .Select(TaskCommitRepository.NormalizeLegacy)
            .ToList();
    }

    /// <summary>
    /// Target-aware attribution filter. A reachable SHA is delivery truth even
    /// when stale persisted metadata makes it look like an empty lifecycle
    /// marker. The ancestry proof therefore outranks the marker heuristic.
    /// </summary>
    internal static IReadOnlyList<string> AttributedCommits(
        TaskInfo job,
        IReadOnlySet<string>? integrationAncestors)
    {
        var result = new List<string>(job.Commits.Count);
        if (job.Commits.Count > 0)
        {
            foreach (var c in job.Commits)
                if (!string.IsNullOrWhiteSpace(c.Sha)
                    && !TaskCommitSupersession.IsSuperseded(c)
                    && (!IsZeroFileLifecycleMarker(c)
                        || integrationAncestors is not null
                        && AncestorSetContains(integrationAncestors, c.Sha)))
                    result.Add(c.Sha);
        }
        else if (!string.IsNullOrWhiteSpace(job.Commit?.Sha)
                 && !TaskCommitSupersession.IsSuperseded(job.Commit!)
                 && (!IsZeroFileLifecycleMarker(job.Commit!)
                     || integrationAncestors is not null
                     && AncestorSetContains(integrationAncestors, job.Commit!.Sha)))
        {
            result.Add(job.Commit!.Sha);
        }
        return result;
    }

    /// <summary>
    /// Membership check for persisted task SHAs. Older task records can contain
    /// the seven-character display SHA rather than the full object id returned by
    /// <c>rev-list</c>. Treat a valid abbreviated SHA as landed when it prefixes a
    /// reachable full SHA; full SHAs still use exact membership.
    /// </summary>
    internal static bool AncestorSetContains(IReadOnlySet<string> ancestors, string sha)
    {
        if (string.IsNullOrWhiteSpace(sha)) return false;
        var candidate = sha.Trim();
        if (ancestors.Contains(candidate)) return true;
        if (candidate.Length is < 7 or >= 40 || !candidate.All(Uri.IsHexDigit))
            return false;

        return ancestors.Any(ancestor =>
            ancestor.StartsWith(candidate, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsZeroFileLifecycleMarker(TaskCommitInfo commit)
    {
        if (commit.FilesChanged != 0 || commit.Files.Count != 0)
            return false;

        var subject = commit.Message
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()
            ?.Trim() ?? "";
        return RunnerSalvageCommit.IsTeardown(commit.Message)
               || subject.StartsWith("chore: snapshot for review", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The target-branch ancestor SHA set for one repository, cached per target
    /// HEAD fingerprint and computed under the read-only concurrency limiter.
    /// </summary>
    private RepoIntegration ComputeRepoIntegration(string root, string configuredBranch)
    {
        Interlocked.Increment(ref _computationCount);
        return ReadOnlyGitConcurrencyLimiter.Run(() =>
        {
            var integrationRef = _git.ResolveIntegrationReadRef(root, configuredBranch);
            var integrationBranch = integrationRef.StartsWith("origin/", StringComparison.Ordinal)
                ? integrationRef["origin/".Length..]
                : integrationRef;

            // AGT-2996: a merge waiting for its push lives on the integration
            // lane, not on the local branch; it is present locally all the same.
            var succeeded = TryGetAncestors(
                root,
                [integrationBranch, "origin/" + integrationBranch, GitService.IntegrationLaneRef(integrationBranch)],
                out var ancestors);

            var releaseSucceeded = TryGetAncestors(
                root,
                [BoardMergeStatusService.ReleaseBranch, "origin/" + BoardMergeStatusService.ReleaseBranch],
                out var releaseAncestors);

            // AGT-2849: the union above answers "is the delivery in this
            // repository's graph". It cannot answer "has the delivery been
            // published", and a merge that a restart can still roll back is not
            // an integration. The origin mirror is therefore read on its own.
            // A repository without that mirror is its own publication, so its
            // local graph stays authoritative rather than reading as local-only.
            var hasPublishedBranch = _git.RemoteBranchExists(root, integrationBranch);
            var publishedAncestors = ancestors;
            var publishedSucceeded = true;
            if (hasPublishedBranch)
            {
                publishedSucceeded = TryGetAncestors(
                    root,
                    ["origin/" + integrationBranch],
                    out publishedAncestors);
            }

            var localHead = _git.GetRefShaFresh(root, GitService.IntegrationLaneRef(integrationBranch))
                ?? _git.GetRefShaFresh(root, integrationBranch);
            var publishedHead = _git.GetRefShaFresh(
                root, hasPublishedBranch ? "origin/" + integrationBranch : integrationBranch);
            return new RepoIntegration(
                integrationBranch,
                ancestors,
                releaseAncestors,
                succeeded && releaseSucceeded && publishedSucceeded,
                publishedAncestors,
                hasPublishedBranch,
                publishedHead,
                localHead,
                succeeded && publishedSucceeded && publishedHead is not null);
        });
    }

    /// <summary>
    /// The union of the commits reachable from <paramref name="refs"/>: from
    /// the shared reachability index when the refs are readable from files,
    /// else one <c>rev-list</c> as before.
    /// </summary>
    private bool TryGetAncestors(string root, IReadOnlyCollection<string> refs, out HashSet<string> ancestors)
        => _reachability is not null && _reachability.TryUnion(root, refs, out ancestors)
            || _git.TryGetAncestorShaSet(root, refs, out ancestors);

    private GitAncestryGraph VerificationGraph(string root, string tip)
        => _verificationGraphs.Get(root, tip);

    private string ConfiguredIntegrationBranch(TaskInfo task)
    {
        return _settings.Get(task.ProjectName).IntegrationBranch;
    }

    internal void InvalidateCache()
    {
        _cache.Invalidate();
        _contentCache.Invalidate();
        _pathCache.Invalidate();
    }
    internal int ComputationCount => Volatile.Read(ref _computationCount);
    /// <summary>Test hook: how many <see cref="BuildLookup"/> calls this service answered.</summary>
    internal int LookupCount => Volatile.Read(ref _lookupCount);

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    /// <param name="DevelopAncestors">
    /// Everything reachable from the local branch or its origin mirror. This is
    /// "present in the integration graph" and stays the per-commit membership
    /// evidence the card's repository lines render.
    /// </param>
    /// <param name="PublishedAncestors">
    /// Everything reachable from <c>origin/&lt;branch&gt;</c> alone, or the same
    /// set as <paramref name="DevelopAncestors"/> in a repository that has no
    /// origin mirror of the branch. This is what <c>integrated</c> requires
    /// (AGT-2849).
    /// </param>
    /// <param name="HasPublishedBranch">False when the branch exists only locally, which makes the local graph the publication.</param>
    private sealed record RepoIntegration(
        string IntegrationBranch,
        HashSet<string> DevelopAncestors,
        HashSet<string> ReleaseAncestors,
        bool Succeeded,
        HashSet<string> PublishedAncestors,
        bool HasPublishedBranch,
        string? PublishedHead,
        string? LocalHead,
        bool IntegrationReachSucceeded);

    private sealed record RepoBranchKey(string Root, string Branch);

    /// <summary>
    /// Everything one card needs from the batch's repository pass: its commit
    /// groups and, when it has none, the primary repository key its verdict is
    /// read from. Carrying the key makes the per-card verdict independent of
    /// the other cards in the batch (AGT-2856).
    /// </summary>
    private sealed record CardIntegrationWork(
        List<RepositoryCommitGroup> Groups,
        RepoBranchKey? PrimaryKey, string PrimaryBranch, RepoBranchKey[] Keys)
    {
        public bool CheckoutChanged()
        {
            foreach (var group in Groups)
                if (group.CheckoutPath is not null && Directory.Exists(group.CheckoutPath) != (group.Key is not null))
                    return true;
            return false;
        }
    }

    private sealed record RepositoryCommitGroup(
        string Repository,
        List<TaskCommitInfo> Commits,
        RepoBranchKey? Key,
        string IntegrationBranch, string? CheckoutPath = null);
}

internal enum AcceptedIntegrationRecoveryAction
{
    Ignore,
    Finalize,
    ReturnToReview,
    Retry,
    /// <summary>
    /// AGT-3098: the operator accepted the integrated delivery without a run
    /// attempt in the current authority epoch. The acceptance is the outcome;
    /// record it once instead of replaying the merge.
    /// </summary>
    RecordAcceptanceWithoutRunAttempt,
    /// <summary>
    /// AGT-5338: the lane's one gate run on the current tip stopped without a
    /// verdict. Nothing runs until the branch advances; the card says so once
    /// per tip and the accepted-integration alert lists it.
    /// </summary>
    AwaitBranchChange,
}

internal sealed record AcceptedIntegrationRecoveryDecision(
    AcceptedIntegrationRecoveryAction Action,
    string Reason,
    PipelineStepExecution? LastMergeAttempt);
