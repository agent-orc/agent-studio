namespace AgentStudio.Integration;

/// <param name="Branches">Integration branches that carried an in-flight gate record.</param>
/// <param name="RolledBack">Branches returned to their exact pre-merge tip.</param>
/// <param name="Requeued">Cards whose integration was handed back to the retry ladder.</param>
/// <param name="Escalated">Branches that could not be repaired without destroying work.</param>
public sealed record InterruptedIntegrationGateRecoveryReport(
    int Branches,
    int RolledBack,
    int Requeued,
    int Escalated);

/// <summary>
/// Startup recovery for a pre-develop build gate that never reached a verdict
/// (AGT-2849).
///
/// <para>
/// The gate publishes before it verifies: the merge commit is created first, and
/// only the verdict decides whether it stays. A process that dies inside that
/// window leaves an un-gated merge on the integration branch with nobody left to
/// judge it, and the next delivery merges on top of it - so one later gate ends
/// up testing, and on success publishing, a stack of merges nobody ever gated,
/// while a failure rolls back only to the previous un-gated tip.
/// </para>
/// <para>
/// This service closes that window at the only moment it can be closed safely:
/// before the merge gate opens for new work. It reads the durable journal
/// entries left behind, asks <see cref="InterruptedIntegrationGatePolicy"/> what
/// the branch needs, and performs exactly that - reset to the oldest unverified
/// pre-merge tip, or nothing when every interrupted merge turns out to carry a
/// durable verdict for its exact SHA. Either way the affected cards are handed
/// to the bounded retry ladder, which replays the integration for the unchanged
/// delivery SHA and never starts a new review.
/// </para>
/// <para>
/// Boundary validation, application coordination, pure decision, bounded side
/// effects: the git reads build the facts, the policy decides, and only then is
/// a ref moved.
/// </para>
/// </summary>
public sealed class InterruptedIntegrationGateRecoveryService
{
    private readonly RefMutationLeaseService _refMutationLeases;
    private readonly RemoteGateTransport? _remoteGate;
    private readonly AttemptAuthorityService? _attempts;
    private readonly IConfiguration? _configuration;
    private readonly WorkspaceArtifactPushQueue? _workspacePushes;
    internal Action? AfterRollbackForTesting { get; set; }
    internal Action<string, RefMutationLeaseService.Lease>? AfterJournalsReadForTesting { get; set; }
    private readonly object _admissionLock = new();
    private readonly TaskCompletionSource _startupInventory = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<(string RepoRoot, string IntegrationBranch), RepositoryRecovery> _startupBranches = new(TupleComparer);
    private int _startupRecoveryRequired;

    private readonly TaskScannerService _scanner;
    private readonly GitService _git;
    private readonly IntegrationWorktreeProvider _worktrees;
    private readonly PipelineExecutionLog _pipelineLog;
    private readonly TimelineLog _timeline;
    private readonly ILogger<InterruptedIntegrationGateRecoveryService> _logger;

    public InterruptedIntegrationGateRecoveryService(
        TaskScannerService scanner,
        GitService git,
        IntegrationWorktreeProvider worktrees,
        PipelineExecutionLog pipelineLog,
        TimelineLog timeline,
        ILogger<InterruptedIntegrationGateRecoveryService> logger,
        RefMutationLeaseService? refMutationLeases = null,
        RemoteGateTransport? remoteGate = null, AttemptAuthorityService? attempts = null,
        IConfiguration? configuration = null, WorkspaceArtifactPushQueue? workspacePushes = null)
    {
        _refMutationLeases = refMutationLeases ?? new RefMutationLeaseService();
        _remoteGate = remoteGate;
        _attempts = attempts;
        _configuration = configuration;
        _workspacePushes = workspacePushes;
        _scanner = scanner;
        _git = git;
        _worktrees = worktrees;
        _pipelineLog = pipelineLog;
        _timeline = timeline;
        _logger = logger;
    }

    private sealed class RepositoryRecovery
    {
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Status { get; set; } = "repairing";
    }

    // The hosted repair constructor closes admission before hosted services
    // start. Standalone repair tools can still run a pass without a host.
    internal InterruptedIntegrationGateRecoveryService RequireStartupRecovery()
    {
        Volatile.Write(ref _startupRecoveryRequired, 1);
        return this;
    }

    /// <summary>Await startup custody without cancelling other repository waiters.</summary>
    public async Task WaitForStartupRecoveryAsync(string? repoRoot, CancellationToken ct, string? branch = null)
    {
        if (Volatile.Read(ref _startupRecoveryRequired) == 0) return;
        await _startupInventory.Task.WaitAsync(ct).ConfigureAwait(false);
        Task ready;
        lock (_admissionLock)
            ready = Task.WhenAll(StartupBranches(repoRoot, branch).Select(item => item.Ready.Task));
        await ready.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Repository admission state and the latest repair failure, when held.</summary>
    public string GetStartupRecoveryStatus(string repoRoot, string? branch = null)
    {
        lock (_admissionLock)
        {
            if (Volatile.Read(ref _startupRecoveryRequired) != 0 && !_startupInventory.Task.IsCompleted)
                return "waiting-for-startup-inventory";
            return StartupBranches(repoRoot, branch)
                .FirstOrDefault(item => !item.Ready.Task.IsCompleted)?.Status ?? "ready";
        }
    }

    private IEnumerable<RepositoryRecovery> StartupBranches(string? repoRoot, string? branch)
        => _startupBranches.Where(item =>
                string.Equals(item.Key.RepoRoot, repoRoot, StringComparison.OrdinalIgnoreCase)
                && (branch is null || string.Equals(item.Key.IntegrationBranch, branch, StringComparison.OrdinalIgnoreCase)
                    || (branch is "main" or "master" && item.Key.IntegrationBranch == "develop")))
            .Select(item => item.Value);

    internal bool HasPendingStartupRecovery
    {
        get
        {
            lock (_admissionLock)
                return !_startupInventory.Task.IsCompleted
                    || _startupBranches.Values.Any(repository => !repository.Ready.Task.IsCompleted);
        }
    }

    private void InitializeStartupInventory(List<OpenJournal> journals)
    {
        if (Volatile.Read(ref _startupRecoveryRequired) == 0) return;
        lock (_admissionLock)
        {
            if (_startupInventory.Task.IsCompleted) return;
            foreach (var item in journals)
                _startupBranches.TryAdd((item.Journal.RepoRoot, item.Journal.IntegrationBranch), new RepositoryRecovery());
            _startupInventory.TrySetResult();
        }
    }

    private void CompleteStartupBranch((string RepoRoot, string IntegrationBranch) branch, string? failure)
    {
        lock (_admissionLock)
        {
            if (!_startupBranches.TryGetValue(branch, out var repository)) return;
            repository.Status = failure is null ? "ready" : "held: " + failure;
            if (failure is null) repository.Ready.TrySetResult();
        }
        if (failure is null)
            _logger.LogInformation("integration-recovery-ready repo={RepoRoot} branch={Branch}", branch.RepoRoot, branch.IntegrationBranch);
        else
            _logger.LogError("integration-recovery-held repo={RepoRoot} branch={Branch} reason={Reason}; repair will retry", branch.RepoRoot, branch.IntegrationBranch, failure);
    }

    /// <summary>
    /// One pass over interrupted journals. Hosted startup retries visit only
    /// held repositories; admitted repositories retain their live custody.
    /// One unrepairable branch must not stop repairs of the others.
    /// </summary>
    public InterruptedIntegrationGateRecoveryReport RunOnce(CancellationToken ct = default)
    {
        var open = ReadOpenJournals();
        InitializeStartupInventory(open);
        var groups = open.GroupBy(item => (item.Journal.RepoRoot, item.Journal.IntegrationBranch), TupleComparer)
            .ToDictionary(group => group.Key, group => group.ToList(), TupleComparer);
        List<(string RepoRoot, string IntegrationBranch)> pending;
        lock (_admissionLock)
            pending = Volatile.Read(ref _startupRecoveryRequired) != 0
                ? _startupBranches.Where(item => !item.Value.Ready.Task.IsCompleted).Select(item => item.Key).ToList()
                : groups.Keys.ToList();

        var branches = 0;
        var rolledBack = 0;
        var requeued = 0;
        var escalated = 0;
        foreach (var branch in pending)
        {
            ct.ThrowIfCancellationRequested();
            if (!groups.TryGetValue(branch, out var journals))
            {
                CompleteStartupBranch(branch, null);
                continue;
            }

            branches++;
            string? failure = null;
            try
            {
                var outcome = RecoverBranch(journals, branch.RepoRoot, branch.IntegrationBranch, ct);
                if (outcome.Action == InterruptedGateRecoveryAction.RollBack) rolledBack++;
                if (outcome.Action == InterruptedGateRecoveryAction.Escalate)
                {
                    escalated++;
                    failure = "Interrupted integration gate requires repair.";
                }
                requeued += outcome.Requeued;
            }
            catch (HandoffPendingException ex)
            {
                failure = ex.Message;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                escalated++;
                failure = ex.Message;
                _logger.LogError(ex,
                    "interrupted-integration-gate recovery failed for repo={RepoRoot} branch={Branch}",
                    branch.RepoRoot, branch.IntegrationBranch);
            }
            CompleteStartupBranch(branch, failure);
        }

        _logger.LogInformation(
            "interrupted-integration-gate recovery branches={Branches} rolledBack={RolledBack} requeued={Requeued} escalated={Escalated}",
            branches, rolledBack, requeued, escalated);
        return new InterruptedIntegrationGateRecoveryReport(branches, rolledBack, requeued, escalated);
    }

    private (InterruptedGateRecoveryAction Action, int Requeued) RecoverBranch(
        List<OpenJournal> journals,
        string repoRoot,
        string integrationBranch,
        CancellationToken ct)
    {
        var handoff = journals.SingleOrDefault(item => item.Journal.Handoff is not null);
        using var lease = _refMutationLeases.AcquireAsync(
            journals[0].Journal.Project, repoRoot, integrationBranch, ct, handoff?.Journal.Owner)
            .GetAwaiter().GetResult();
        return RecoverBranchUnderLease(repoRoot, integrationBranch, lease, ct);
    }

    internal void ReleaseHandoffEvidence(IntegrationGateHandoff handoff)
        => _remoteGate?.ReleaseHandoffEvidence(handoff);

    internal bool PrepareHandoffReplay(string jobFolderPath, IntegrationGateJournalEntry journal, CancellationToken ct)
    {
        if (journal.Handoff is null || GetStartupRecoveryStatus(journal.RepoRoot, journal.IntegrationBranch) != "ready")
            return false;
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(ct);
        admission.CancelAfter(TimeSpan.FromMilliseconds(200));
        RefMutationLeaseService.Lease lease;
        try
        {
            lease = _refMutationLeases.AcquireAsync(journal.Project, journal.RepoRoot, journal.IntegrationBranch,
                admission.Token, journal.Owner).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        using (lease)
        {
            try { RecoverBranchUnderLease(journal.RepoRoot, journal.IntegrationBranch, lease, ct); }
            catch (HandoffPendingException) { return false; }
            return IntegrationGateJournal.Read(jobFolderPath)?.Handoff is { RecoveredGate: not null, Acknowledged: false };
        }
    }

    /// <summary>Reconciles interrupted custody under the ordinary publication lease.</summary>
    internal void ReconcileBeforeMerge(
        string repoRoot, string integrationBranch, RefMutationLeaseService.Lease lease, CancellationToken ct,
        string? handoffOwner = null)
    {
        RecoverBranchUnderLease(repoRoot, integrationBranch, lease, ct);
        if (ReadBranchJournals(repoRoot, integrationBranch).Any(item =>
            item.Journal.Handoff is not { RecoveredGate: not null } || item.Journal.Owner != handoffOwner))
            throw new IOException("Unsettled integration gate custody requires repair before another merge can enter.");
    }

    private List<OpenJournal> ReadBranchJournals(string repoRoot, string integrationBranch)
        => ReadOpenJournals().Where(item => TupleComparer.Equals(
            (item.Journal.RepoRoot, item.Journal.IntegrationBranch), (repoRoot, integrationBranch))).ToList();

    private (InterruptedGateRecoveryAction Action, int Requeued) RecoverBranchUnderLease(
        string repoRoot,
        string integrationBranch,
        RefMutationLeaseService.Lease lease,
        CancellationToken ct)
    {
        // Re-read after admission to the publication boundary: a prior pass may
        // have settled these journals or another invocation may own them now.
        var journals = ReadBranchJournals(repoRoot, integrationBranch);
        if (AfterJournalsReadForTesting is not null)
        {
            AfterJournalsReadForTesting(repoRoot, lease);
            journals = ReadBranchJournals(repoRoot, integrationBranch);
        }
        if (journals.Count == 0) return (InterruptedGateRecoveryAction.None, 0);
        if (!RefMutationLeaseService.IsCurrent(lease))
            throw new IOException("Integration gate recovery lost its publication fence.");
        if (!Directory.Exists(repoRoot))
            throw new IOException("Integration gate recovery repository is unavailable; custody is retained.");
        if (_git.RepairCheckoutIntegrity(repoRoot, ct) is { } damage)
            throw new IOException(damage + "; integration gate custody is retained.");
        var fetched = _git.FetchIntegrationBranch(repoRoot, integrationBranch, ct);
        if (fetched.Outcome == IntegrationBranchSyncOutcome.Error)
            throw new IOException(fetched.Error ?? "Integration gate recovery could not refresh origin; custody is retained.");

        var publishedTip = _git.GetBranchTip(repoRoot, "origin/" + integrationBranch);
        if (journals.Count == 1 && journals[0] is { Journal.Handoff: { } handoff } handoffItem)
        {
            if (handoff.Acknowledged)
            {
                var journal = handoffItem.Journal;
                LogHandoffDecision(journal, handoff,
                    RefMutationLeaseService.OwnsHandoff(lease, journal.Owner!, handoff.RefFence)
                        ? "release" : "clear-not-owned",
                    "publication-acknowledged");
                RefMutationLeaseService.ReleaseHandoff(lease, journal.Owner!, handoff.RefFence);
                ReleaseHandoffEvidence(handoff);
                IntegrationGateJournal.ClearOwned(handoffItem.JobFolderPath, journal.Owner);
                return (InterruptedGateRecoveryAction.None, 0);
            }
            if (RecoverHandoff(handoffItem, handoff, lease, publishedTip, ct))
            {
                LogHandoffDecision(handoffItem.Journal, handoff, "keep", "verdict-recovered-awaiting-replay",
                    $"replay {handoff.Replays + 1} of {IntegrationHandoffDecisions.MaxReplays}");
                return (InterruptedGateRecoveryAction.None, 0);
            }
            publishedTip = _git.GetBranchTip(repoRoot, "origin/" + integrationBranch);
            // A settled publication records its rollback obligation on the journal.
            journals = ReadBranchJournals(repoRoot, integrationBranch);
        }

        // A retired handoff may have restored the lane to a new origin tip.
        // Collect the facts only after that transition has settled.
        var branchTip = _git.GetBranchTip(repoRoot, _git.IntegrationBaseRef(repoRoot, integrationBranch));
        if (!string.IsNullOrWhiteSpace(branchTip) && !string.IsNullOrWhiteSpace(publishedTip)
            && _git.IsAncestor(repoRoot, branchTip, publishedTip))
            branchTip = publishedTip;
        var entries = journals
            .Select(item => Facts(repoRoot, integrationBranch, branchTip, publishedTip, item))
            .ToList();
        var decision = InterruptedIntegrationGatePolicy.Decide(entries);

        if (decision.Action == InterruptedGateRecoveryAction.Escalate)
        {
            foreach (var item in journals)
            {
                RecordEscalation(item, integrationBranch, decision);
            }
            return (decision.Action, 0);
        }

        if (decision.Action == InterruptedGateRecoveryAction.RollBack)
        {
            foreach (var entry in decision.Unverified)
            {
                var item = journals.Single(item => item.JobFolderPath == entry.JobFolderPath);
                IntegrationGateJournal.RequireRollbackOwned(item.JobFolderPath, item.Journal.Owner);
            }
            if (!RefMutationLeaseService.IsCurrent(lease))
                throw new IOException("Integration gate recovery lost its publication fence before reset.");
            var rollbackError = RollBack(repoRoot, integrationBranch, decision.RollbackSha!, lease, ct);
            if (rollbackError is not null)
            {
                foreach (var item in journals)
                {
                    RecordEscalation(item, integrationBranch, decision, rollbackError);
                }
                return (InterruptedGateRecoveryAction.Escalate, 0);
            }
        }

        if (decision.Action == InterruptedGateRecoveryAction.RollBack)
            AfterRollbackForTesting?.Invoke();

        var byJob = journals.ToDictionary(item => item.JobFolderPath, StringComparer.OrdinalIgnoreCase);
        var requeued = 0;
        foreach (var entry in decision.Requeue)
        {
            if (!byJob.TryGetValue(entry.JobFolderPath, out var item)) continue;
            if (decision.Action == InterruptedGateRecoveryAction.RollBack
                || item.Journal.Phase == IntegrationGatePhase.RollbackRequired)
                IntegrationGateJournal.CompleteRollbackOwned(item.JobFolderPath, item.Journal.Owner);
            RecordRequeue(item, integrationBranch, decision, entry);
            if (item.Journal is { Handoff: { } retired, Owner: { } owner })
            {
                var owned = RefMutationLeaseService.OwnsHandoff(lease, owner, retired.RefFence);
                LogHandoffDecision(item.Journal, retired,
                    owned ? decision.Action == InterruptedGateRecoveryAction.RollBack ? "rollback-release" : "requeue-release"
                        : "requeue-not-owned",
                    decision.Reason);
                RefMutationLeaseService.ReleaseHandoff(lease, owner, retired.RefFence);
                ReleaseHandoffEvidence(retired);
            }
            IntegrationGateJournal.ClearOwned(item.JobFolderPath, item.Journal.Owner);
            requeued++;
        }
        return (decision.Action, requeued);
    }

    private bool RecoverHandoff(OpenJournal item, IntegrationGateHandoff handoff,
        RefMutationLeaseService.Lease lease, string? publishedTip, CancellationToken ct)
    {
        var journal = item.Journal;
        if (journal.Owner is not { } owner
            || !RefMutationLeaseService.OwnsHandoff(lease, owner, handoff.RefFence)
            || journal.Phase != IntegrationGatePhase.GateRunning
            || journal.GatedSha is not { } sha)
            return false;

        var repo = journal.RepoRoot;
        var branch = journal.IntegrationBranch;
        var tip = _git.GetBranchTip(repo, _git.IntegrationBaseRef(repo, branch));
        var published = publishedTip is not null && _git.IsAncestor(repo, sha, publishedTip);

        // AGT-4749: the gate ended, but its publication did not. A definite push
        // failure or a spent replay budget is never replayed again: an unpublished
        // merge is rolled back, and the policy below requeues the delivery and
        // releases the handoff, so develop is never held for a publication that
        // cannot finish.
        var settled = handoff.PublicationFailure is { } failure ? "publication-failed:" + failure
            : MergeIntoDevelopRunner.ReadRuntimeCatalogWait(_pipelineLog.Read(item.JobFolderPath),
                handoff.Delivery.ReviewedResultSha) is not null ? RuntimeAssetPublicationPolicy.CatalogWaiting
            : handoff.Replays >= IntegrationHandoffDecisions.MaxReplays ? "handoff-replays-exhausted" : null;
        if (settled is not null)
        {
            if (!published) IntegrationGateJournal.RequireRollbackOwned(item.JobFolderPath, owner);
            LogHandoffDecision(journal, handoff, published ? "settle-requeue" : "settle-rollback", settled,
                $"replays {handoff.Replays}");
            return false;
        }
        if (!published && !string.Equals(tip, sha, StringComparison.OrdinalIgnoreCase))
            return false;
        if (_git.GetFirstParent(repo, sha) != journal.PreMergeTip
            || _git.GetCommitTree(repo, sha) != handoff.Tree)
            return false;

        var card = _scanner.FindJob(journal.JobId, handoff.Delivery.WatchPath);
        var ownsDelivery = card is { State: TaskStates.AutoReview }
            && DeliveryRefResolver.Resolve(journal.JobId, item.JobFolderPath).ExpectedResultSha
                == handoff.Delivery.ReviewedResultSha
            && RemoteDeliveryIntegrationCoordinator.OwnsRequest(handoff.Delivery, _configuration)
            && (_attempts is null || RemoteDeliveryIntegrationCoordinator.IsReviewedDeliveryAdmissible(
                handoff.Delivery, _scanner, _attempts));
        if (!published && (!ownsDelivery || handoff.OriginSha != publishedTip))
        {
            if (publishedTip is null) return false;
            var workspace = _worktrees.Resolve(repo, branch, ct);
            if (!workspace.Success) throw new IOException(workspace.Error);
            var restored = _git.RestartRejectedIntegrationLane(workspace.Path!, branch, sha, ct);
            if (!restored.Success) throw new IOException(restored.Error);
            return false;
        }
        if (!ownsDelivery) return false;

        if (handoff.RecoveredGate is not null) return true;
        if (_remoteGate is null) return false;
        BuildTestGateResult? gate;
        try
        {
            gate = _remoteGate.ReadDetachedAsync(handoff, sha, ct).GetAwaiter().GetResult();
        }
        catch (InvalidDataException ex)
        {
            // AGT-4749: a worker that died with its gate host, or an unusable
            // verdict, settles exactly like an interrupted gate: the policy below
            // rolls back or requeues the delivery and releases the handoff.
            LogHandoffDecision(journal, handoff, "settle-as-interrupted",
                DetachedWorkerLost.Is(ex) ? "remote-worker-gone" : "no-usable-verdict", ex.Message);
            return false;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            // The gate host does not answer yet. The next pass asks again; once
            // it answers, a worker lost in its restart is found by its free lock.
            LogHandoffDecision(journal, handoff, "keep", "gate-host-unreachable", ex.Message);
            throw new HandoffPendingException("The gate host of the integration handoff does not answer yet.");
        }
        if (gate is null)
        {
            LogHandoffDecision(journal, handoff, "keep", "remote-worker-running");
            throw new HandoffPendingException();
        }
        IntegrationGateJournal.RecordHandoff(item.JobFolderPath, owner, handoff with { RecoveredGate = gate });
        return true;
    }

    /// <summary>AGT-4749: one line per handoff decision, naming the owner, the fence and the reason.</summary>
    private void LogHandoffDecision(IntegrationGateJournalEntry journal, IntegrationGateHandoff handoff,
        string decision, string reason, string? detail = null)
        => IntegrationHandoffDecisions.Log(_logger, journal, handoff, decision, reason, detail);

    private sealed class HandoffPendingException(string message = "Waiting for the original integration gate verdict.")
        : IOException(message);

    /// <summary>
    /// Git facts for one in-flight record, read against the branch as it stands
    /// now. Ancestry is asked of the branch tip, so a record whose merge is not
    /// in the graph any more describes an already repaired branch.
    /// </summary>
    private InterruptedGateEntry Facts(
        string repoRoot,
        string integrationBranch,
        string? branchTip,
        string? publishedTip,
        OpenJournal item)
    {
        var journal = item.Journal;
        var anchor = journal.PreMergeTip;
        var verdict = InterruptedGateVerdict.None;
        if (!string.IsNullOrWhiteSpace(journal.GatedSha))
        {
            var receipt = IntegrationGateReceipts.ReadExact(
                item.JobFolderPath,
                journal.Step,
                journal.GatedSha!);
            if (receipt is not null)
            {
                var currentPilotReceipt = journal.BackendGuardTree is null
                    || (receipt.IntegrationGateOwner == journal.Owner
                        && IntegrationBackendGuardCheck.HasProof(receipt, journal.BackendGuardTree, receipt.ToolchainIdentity));
                verdict = PreDevelopBuildGate.IsGreen(receipt) && currentPilotReceipt
                    ? InterruptedGateVerdict.Green
                    : InterruptedGateVerdict.Red;
            }
        }

        // Phase is branch-mutation evidence. A rejected exact-tree publication
        // can even carry a green gate receipt that the live runner could not use.
        if (journal.Phase == IntegrationGatePhase.RollbackRequired)
            verdict = InterruptedGateVerdict.Red;

        return new InterruptedGateEntry(
            journal.JobId,
            item.JobFolderPath,
            journal.GatedSha,
            anchor,
            journal.StartedAt,
            verdict,
            GatedShaOnBranch: !string.IsNullOrWhiteSpace(journal.GatedSha)
                              && !string.IsNullOrWhiteSpace(branchTip)
                              && _git.IsAncestor(repoRoot, journal.GatedSha!, branchTip!),
            AnchorOnBranch: !string.IsNullOrWhiteSpace(anchor)
                            && !string.IsNullOrWhiteSpace(branchTip)
                            && _git.IsAncestor(repoRoot, anchor!, branchTip!),
            AnchorIsBranchTip: !string.IsNullOrWhiteSpace(anchor)
                               && string.Equals(anchor, branchTip, StringComparison.OrdinalIgnoreCase),
            // No published branch at all means the local branch IS the
            // publication, so no reset can un-publish anything.
            AnchorContainsPublishedTip: string.IsNullOrWhiteSpace(publishedTip)
                                        || !string.IsNullOrWhiteSpace(anchor)
                                        && _git.IsAncestor(repoRoot, publishedTip!, anchor!));
    }

    /// <summary>
    /// Moves the integration line back to the pre-merge anchor. The reset runs
    /// in the Studio-owned integration worktree (AGT-2832) through the same
    /// primitive the live gate rollback uses; the developer checkout is never a
    /// command workspace and never received the unverified merge (AGT-2996).
    /// </summary>
    private string? RollBack(
        string repoRoot,
        string integrationBranch,
        string anchor,
        RefMutationLeaseService.Lease lease,
        CancellationToken ct)
    {
        var workspace = _worktrees.Resolve(repoRoot, integrationBranch, ct);
        if (!workspace.Success)
            return workspace.Error ?? "The integration worktree is unavailable.";

        if (!RefMutationLeaseService.IsCurrent(lease))
            return "Integration gate recovery lost its publication fence before reset.";
        var reset = _git.ResetIntegrationBranch(workspace.Path!, integrationBranch, anchor);
        if (!reset.Success)
            return reset.Error ?? "The integration branch could not be reset.";

        _logger.LogWarning(
            "interrupted-integration-gate rolled {Branch} back to {Anchor} in {RepoRoot}",
            integrationBranch,
            Short(anchor),
            repoRoot);
        return null;
    }

    private void RecordRequeue(
        OpenJournal item,
        string integrationBranch,
        InterruptedGateDecision decision,
        InterruptedGateEntry entry)
    {
        var rolledBack = decision.Action == InterruptedGateRecoveryAction.RollBack;
        var reason = rolledBack
            ? $"The {integrationBranch} build gate's branch custody was interrupted. "
              + $"{integrationBranch} was rolled back to {Short(decision.RollbackSha!)}, nothing was pushed, "
              + "and the integration is replayed for the same reviewed delivery."
            : $"The {integrationBranch} build gate's branch custody was interrupted. "
              + "The branch was reconciled without another reset and integration is replayed "
              + "for the same reviewed delivery.";

        var now = DateTime.UtcNow;
        _pipelineLog.RecordStep(item.JobFolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            StartedAt = item.Journal.StartedAt.UtcDateTime,
            CompletedAt = now,
            Verdict = "gate-interrupted",
            VerdictSummary = $"Integration gate interrupted on {integrationBranch}.",
            Reason = reason,
            FailureCode = AcceptedIntegrationFailureCodes.GateInterrupted,
        });

        Append(item, integrationBranch, decision, entry, reason);
    }

    private void RecordEscalation(
        OpenJournal item,
        string integrationBranch,
        InterruptedGateDecision decision,
        string? rollbackError = null)
    {
        if (item.Journal.Handoff is { } held)
            LogHandoffDecision(item.Journal, held, "keep-escalated", decision.Reason, rollbackError);
        var reason = rollbackError is not null
            ? $"The interrupted {integrationBranch} build gate could not be rolled back to "
              + $"{Short(decision.RollbackSha ?? "unknown")} ({rollbackError}); the unverified merge is still on "
              + "the local integration branch and needs manual repair."
            : decision.Reason == InterruptedIntegrationGatePolicy.Reasons.AnchorBehindPublished
                ? $"An interrupted {integrationBranch} build gate left an unverified merge that cannot be rolled "
                  + $"back: the pre-merge tip no longer contains origin/{integrationBranch}, so the reset would "
                  + "un-publish commits that are already on origin. Manual repair is required."
                : $"An interrupted {integrationBranch} build gate left an unverified merge whose pre-merge tip is "
                  + "no longer reachable from the branch, so the exact rollback anchor is gone. Manual repair is "
                  + "required.";

        var now = DateTime.UtcNow;
        _pipelineLog.RecordStep(item.JobFolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            StartedAt = item.Journal.StartedAt.UtcDateTime,
            CompletedAt = now,
            Verdict = "error",
            VerdictSummary = $"Interrupted integration gate on {integrationBranch} needs manual repair.",
            Reason = reason,
            FailureCode = AcceptedIntegrationFailureCodes.IntegrationError,
        });

        _logger.LogError(
            "interrupted-integration-gate escalated job={JobId} branch={Branch} reason={Reason}",
            item.Journal.JobId,
            integrationBranch,
            decision.Reason);
        Append(item, integrationBranch, decision, entry: null, reason);
    }

    private void Append(
        OpenJournal item,
        string integrationBranch,
        InterruptedGateDecision decision,
        InterruptedGateEntry? entry,
        string reason)
    {
        try
        {
            _timeline.Append(
                item.JobFolderPath,
                TimelineEventKinds.IntegrationGateInterrupted,
                TimelineActors.System,
                reason,
                details: new Dictionary<string, string>
                {
                    ["action"] = decision.Action.ToString(),
                    ["policyReason"] = decision.Reason,
                    ["integrationBranch"] = integrationBranch,
                    ["gatedSha"] = entry?.GatedSha ?? item.Journal.GatedSha ?? string.Empty,
                    ["rollbackSha"] = decision.RollbackSha ?? string.Empty,
                });
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "InterruptedIntegrationGateRecoveryService: timeline append is best-effort");
        }
    }

    private List<OpenJournal> ReadOpenJournals()
    {
        var open = new List<OpenJournal>();
        var folders = _scanner.ScanAllJobsWithArchive().Select(job => job.FolderPath)
            .Concat(_workspacePushes?.IntegrationFolders() ?? []);
        foreach (var folder in folders)
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            if (IntegrationGateJournal.Read(folder) is not { } journal) continue;
            if (string.IsNullOrWhiteSpace(journal.IntegrationBranch)) continue;
            open.Add(new OpenJournal(folder, journal));
        }
        return open;
    }

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    private static readonly IEqualityComparer<(string RepoRoot, string IntegrationBranch)> TupleComparer =
        new RepoBranchComparer();

    private sealed record OpenJournal(string JobFolderPath, IntegrationGateJournalEntry Journal);

    private sealed class RepoBranchComparer : IEqualityComparer<(string RepoRoot, string IntegrationBranch)>
    {
        public bool Equals((string RepoRoot, string IntegrationBranch) x, (string RepoRoot, string IntegrationBranch) y)
            => string.Equals(x.RepoRoot, y.RepoRoot, StringComparison.OrdinalIgnoreCase)
               && string.Equals(x.IntegrationBranch, y.IntegrationBranch, StringComparison.Ordinal);

        public int GetHashCode((string RepoRoot, string IntegrationBranch) obj)
            => HashCode.Combine(
                obj.RepoRoot.ToLowerInvariant(),
                obj.IntegrationBranch);
    }
}
