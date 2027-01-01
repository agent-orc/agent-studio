using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Maintains one shared origin checkout and creates a linked git worktree for
/// each claimed task. Workspace operations serialize by shared Git directory.
/// Agent CLIs only ever run in their own checkout.
/// </summary>
public sealed partial class GitWorkspace
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> RepositoryGates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Task> PendingGitTerminations =
        new(RepositoryGates.Comparer);
    private readonly RunnerOptions _options;
    private readonly Action<string> _log;
    private readonly string _safeTaskKey;
    private readonly string _taskKey;
    private readonly string? _taskTitle;
    private readonly CommitCoAuthor? _commitCoAuthor;
    private readonly string? _gitRemote;
    private readonly string? _gitPushRemote;
    private readonly string _baseBranch;
    private readonly string? _projectId;
    private readonly bool _isProjectClone;
    private readonly string _workBranch;
    private readonly string? _sourceRunAttemptId;
    private readonly long? _fencingToken;
    private readonly string? _continuationBaseRef;
    private readonly string? _continuationBaseSha;
    private readonly string? _continuationBaseReason;
    private readonly bool _continuationBaseRequired;
    private readonly bool _requiresFreshContinuationPreparation;
    private string? _preparedIntegrationBranch;
    private string? _startedHead;
    private readonly string? _restoredBaseSha;
    private bool _startedFromSalvage;
    private SalvageReconciliationResult? _pickupReconciliation;
    private PushProtectionCause? _pushProtectionRecovery;
    // What the current salvage has committed and verified, for the report when
    // its budget ends in between.
    private string? _salvageLocalSha;
    private string? _salvageRemoteSha;

    private const int MaxSalvagePublishAttempts = 3;
    private const string IntegrationPreparationFileName = "agent-studio-integration-preparation.json";
    private static readonly JsonSerializerOptions IntegrationPreparationJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
    /// <summary>The bounded wait between transient remote push failures.</summary>
    internal RepositoryPushRecovery PushRecovery { get; init; } = RepositoryPushRecovery.Host;
    internal RunnerGitDeadlines GitDeadlines { get; set; } = RunnerGitDeadlines.FromEnvironment();
    internal Action<string>? PushRefusalRecorded { get; set; }
    internal Func<ResultPushReceipt, Task>? ResultPushRecorded { get; set; }
    internal bool HasUnretainedResultPushReceipt { get; private set; }

    public GitWorkspace(
        RunnerOptions options,
        string taskKey,
        Action<string> log,
        string? projectId = null,
        string? gitRemote = null,
        string? defaultBranch = null,
        bool isProjectClone = false,
        string? restoredBaseSha = null,
        string? sourceRunAttemptId = null,
        long? fencingToken = null,
        string? continuationBaseRef = null,
        string? continuationBaseSha = null,
        string? continuationBaseReason = null,
        string? taskTitle = null,
        bool requiresContinuationBase = false,
        CommitCoAuthor? commitCoAuthor = null)
    {
        _options = options;
        _commitCoAuthor = CommitCoAuthor.Normalize(commitCoAuthor);
        _log = log;
        _restoredBaseSha = string.IsNullOrWhiteSpace(restoredBaseSha) ? null : restoredBaseSha.Trim();
        _taskKey = taskKey.Trim();
        _safeTaskKey = SafeSegment(taskKey);
        _taskTitle = taskTitle;
        _projectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim();
        _isProjectClone = isProjectClone || _projectId is not null;
        var claimedRemote = string.IsNullOrWhiteSpace(gitRemote) ? null : gitRemote.Trim();
        _gitRemote = _isProjectClone ? claimedRemote : claimedRemote ?? options.GitRemote;
        _gitPushRemote = _isProjectClone
            ? claimedRemote
            : string.IsNullOrWhiteSpace(options.GitPushRemote) ? _gitRemote : options.GitPushRemote.Trim();
        _baseBranch = string.IsNullOrWhiteSpace(defaultBranch) ? options.BaseBranch : defaultBranch.Trim();
        _workBranch = $"runner/{SafeSegment(_options.RunnerId)}/{_safeTaskKey}";
        if (string.IsNullOrWhiteSpace(sourceRunAttemptId) != !fencingToken.HasValue)
        {
            throw new ArgumentException(
                "Run attempt ID and fencing token must be supplied together.");
        }
        if (fencingToken is <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(fencingToken),
                "A positive fencing token is required for generation-scoped Git refs.");
        _sourceRunAttemptId = string.IsNullOrWhiteSpace(sourceRunAttemptId)
            ? null
            : sourceRunAttemptId.Trim();
        _fencingToken = fencingToken;
        // A continuation round must have both halves of its base. A missing or
        // moved salvage cannot silently become a new run on the integration branch.
        var continuationBranch = string.IsNullOrWhiteSpace(continuationBaseRef)
            ? null
            : ToBranchName(continuationBaseRef);
        var continuationSha = string.IsNullOrWhiteSpace(continuationBaseSha)
            ? null
            : continuationBaseSha.Trim();
        var continuationComplete = continuationBranch is not null && continuationSha is not null;
        _requiresFreshContinuationPreparation = requiresContinuationBase;
        _continuationBaseRequired = continuationBranch is not null || continuationSha is not null
            || requiresContinuationBase
            || ContinuationBaseReasons.IsReviewFixRound(continuationBaseReason);
        _continuationBaseRef = _continuationBaseRequired ? continuationBranch : null;
        _continuationBaseSha = continuationComplete ? continuationSha : null;
        _continuationBaseReason = continuationBaseReason;
    }

    public string ProjectCachePath => CachePathForProject(_options.WorkDir, _projectId);
    public string SharedRepoPath => Path.Combine(ProjectCachePath, "repo");
    public string RepoPath => Path.Combine(ProjectCachePath, "worktrees", _safeTaskKey);
    public string PreparationCachePath => Path.Combine(Path.GetFullPath(ProjectCachePath), "caches", "preparation");
    public string WorktreeLeasePath => Path.Combine(ProjectCachePath, "worktrees", ".leases", _safeTaskKey + ".json");
    public string? RepositoryUrl => _gitRemote;
    /// <summary>Canonical branch that retains this task's salvage generation.</summary>
    public string WorkBranch => _workBranch;
    /// <summary>
    /// The commit this workspace started from - the Result-Envelope's BaseSha.
    /// On a reattach nothing in this process ran <see cref="PrepareAsync"/>, so the
    /// value is restored from durable slot state instead. It deliberately does not
    /// feed <c>_startedHead</c>: that field is also the teardown's "provably
    /// untouched checkout" marker, and a reattached run must keep inspecting the
    /// remote for retained work rather than trusting a start marker it did not
    /// observe itself.
    /// </summary>
    public string? BaseSha => _startedHead ?? _restoredBaseSha;
    public string IntegrationBranchRef =>
        $"refs/heads/{ToBranchName(_preparedIntegrationBranch ?? _baseBranch)}";
    public SalvageReconciliationResult? PickupReconciliation => _pickupReconciliation;
    internal bool ResumedRetainedWorktree { get; private set; }
    public PushProtectionCause? PushProtectionRecovery => _pushProtectionRecovery;
    public ContinuationMergePreparation? ContinuationPreparation { get; private set; }
    internal WorkContainers.WorkContainerSourceLineage ContainerSourceLineage()
    {
        if (ContinuationPreparation is { Outcome: ContinuationMergePreparationOutcome.Conflicted })
            throw new InvalidOperationException("An active continuation merge requires its prepared worktree and index.");
        return new(WorkBranch, IntegrationBranchRef, ContinuationPreparation?.DeliverySha ?? _continuationBaseSha,
            ContinuationPreparation?.IntegrationSha);
    }

    private string PushProtectionMarkerPath => WorktreeLeasePath + ".push-protection.json";
    private string RetainedWorktreeMarkerPath => WorktreeLeasePath + ".retained.json";

    private sealed record PushProtectionMarker(
        string TaskKey, string? ProjectId, string? RunAttemptId, string Branch, string BaseSha,
        string LocalSha, PushProtectionCause Cause);

    private async Task RecordPushProtectionFailureAsync(WorktreeSalvageException ex, CancellationToken ct)
    {
        if (ex.PushProtection is not { } cause ||
            !Directory.Exists(RepoPath) || string.IsNullOrWhiteSpace(BaseSha)) return;
        try
        {
            var head = await ProjectGitAsync(["rev-parse", "HEAD"], RepoPath, ct);
            if (!head.Success) return;
            var marker = new PushProtectionMarker(_safeTaskKey, _projectId, _sourceRunAttemptId, _workBranch,
                BaseSha!, head.StdOut.Trim(), cause);
            Directory.CreateDirectory(Path.GetDirectoryName(PushProtectionMarkerPath)!);
            var temporary = PushProtectionMarkerPath + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temporary, JsonSerializer.Serialize(marker));
            File.Move(temporary, PushProtectionMarkerPath, overwrite: true);
        }
        catch (Exception error)
        {
            _log($"push-protection-recovery-marker-failed path={RepoPath} error={OneLine(error.Message)}");
        }
    }

    private sealed record RetainedWorktreeMarker(
        string TaskKey, string? ProjectId, string? RunAttemptId, string Branch, string BaseSha, string LocalSha);

    /// <summary>
    /// A finished checkout whose push failed for any other reason than push
    /// protection, such as a refused credential, stays on this host. The marker
    /// lets the card's next round on this host continue from it in place.
    /// </summary>
    private async Task RecordRetainedWorktreeAsync(WorktreeSalvageException ex, CancellationToken ct)
    {
        if (ex.PushProtection is not null) return;
        if (!Directory.Exists(RepoPath) || string.IsNullOrWhiteSpace(BaseSha)) return;
        try
        {
            var localSha = ex.LocalCommitSha;
            if (localSha is null)
            {
                var head = await ProjectGitAsync(["rev-parse", "HEAD"], RepoPath, ct);
                if (!head.Success) return;
                localSha = head.StdOut.Trim();
            }
            var marker = new RetainedWorktreeMarker(_safeTaskKey, _projectId, _sourceRunAttemptId, _workBranch,
                BaseSha!, localSha);
            Directory.CreateDirectory(Path.GetDirectoryName(RetainedWorktreeMarkerPath)!);
            var temporary = RetainedWorktreeMarkerPath + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temporary, JsonSerializer.Serialize(marker));
            File.Move(temporary, RetainedWorktreeMarkerPath, overwrite: true);
            _log($"worktree-retained-marker path={RepoPath} localSha={marker.LocalSha}");
        }
        catch (Exception error)
        {
            _log($"worktree-retained-marker-failed path={RepoPath} error={OneLine(error.Message)}");
        }
    }

    /// <summary>
    /// Continues from a checkout an earlier round of this card retained on this
    /// host, when it is still exactly what that round left and contains the
    /// continuation base this round was given. Anything else takes the normal
    /// path, which secures the checkout before it is removed.
    /// </summary>
    private async Task<bool> TryResumeRetainedWorktreeAsync(CancellationToken ct)
    {
        if (!File.Exists(RetainedWorktreeMarkerPath) || !File.Exists(WorktreeLeasePath)) return false;
        try
        {
            var marker = JsonSerializer.Deserialize<RetainedWorktreeMarker>(
                await File.ReadAllTextAsync(RetainedWorktreeMarkerPath, ct));
            using var lease = JsonDocument.Parse(await File.ReadAllTextAsync(WorktreeLeasePath, ct));
            if (marker is null || marker.TaskKey != _safeTaskKey || marker.ProjectId != _projectId ||
                marker.Branch != _workBranch ||
                lease.RootElement.GetProperty("taskKey").GetString() != _safeTaskKey ||
                lease.RootElement.GetProperty("projectId").GetString() != _projectId ||
                lease.RootElement.GetProperty("runAttemptId").GetString() != marker.RunAttemptId ||
                lease.RootElement.GetProperty("owner").GetString() != _options.RunnerId ||
                lease.RootElement.GetProperty("worktreePath").GetString() != RepoPath)
                return false;
            var head = (await Git(["rev-parse", "HEAD"], RepoPath, ct)).StdOut.Trim();
            if (!string.Equals(head, marker.LocalSha, StringComparison.OrdinalIgnoreCase)
                || !await IsAncestorAsync(marker.BaseSha, head, ct))
                return false;
            if (_continuationBaseRequired)
            {
                if (_continuationBaseRef is null || _continuationBaseSha is null) return false;
                var continuation = await FetchRemoteBranchHeadAsync(_continuationBaseRef, ct);
                if (!string.Equals(continuation, _continuationBaseSha, StringComparison.OrdinalIgnoreCase)
                    || !await IsAncestorAsync(continuation!, head, ct))
                    return false;
            }
            _startedHead = marker.BaseSha;
            _startedFromSalvage = true;
            _preparedIntegrationBranch = _baseBranch;
            WriteWorktreeLease(marker.BaseSha);
            File.Delete(RetainedWorktreeMarkerPath);
            ResumedRetainedWorktree = true;
            _log($"worktree-retained-resumed path={RepoPath} localSha={head} previousAttempt={marker.RunAttemptId ?? "legacy"}");
            return true;
        }
        catch (Exception error) when (error is not (OperationCanceledException or RunnerGitTimeoutException))
        {
            _log($"worktree-retained-resume-rejected path={RepoPath} error={OneLine(error.Message)}");
            return false;
        }
    }

    private async Task<(string State, string? AbortCommand)?> UnfinishedOperationAsync(CancellationToken ct)
    {
        var gitDir = (await Git(["rev-parse", "--absolute-git-dir"], RepoPath, ct)).StdOut.Trim();
        if (Directory.Exists(Path.Combine(gitDir, "rebase-merge"))
            || Directory.Exists(Path.Combine(gitDir, "rebase-apply"))
            || File.Exists(Path.Combine(gitDir, "REBASE_HEAD")))
            return ("rebase", "rebase");
        if (File.Exists(Path.Combine(gitDir, "CHERRY_PICK_HEAD")))
            return ("cherry-pick", "cherry-pick");
        if (File.Exists(Path.Combine(gitDir, "MERGE_HEAD")))
            return ("merge", "merge");
        if (!string.IsNullOrEmpty((await Git(["ls-files", "--unmerged"], RepoPath, ct)).StdOut))
            return ("unmerged-index", null);
        return null;
    }

    private async Task RecoverRetainedOperationAsync(CancellationToken ct)
    {
        if (await UnfinishedOperationAsync(ct) is not { } operation) return;
        var head = (await Git(["rev-parse", "HEAD"], RepoPath, ct)).StdOut.Trim();
        var start = ReadWorktreeLeaseSubject();
        if (operation.AbortCommand is { } command
            && string.Equals(head, start, StringComparison.OrdinalIgnoreCase)
            && (await ProjectGitAsync([command, "--abort"], RepoPath, ct)).Success
            && await UnfinishedOperationAsync(ct) is null)
        {
            _log($"worktree-retained-operation-aborted path={RepoPath} operation={operation.State} startSha={start}");
            return;
        }
        await PreserveRetainedWorktreeAsync(operation.State, ct);
    }

    private string? ReadWorktreeLeaseSubject()
    {
        try
        {
            using var lease = JsonDocument.Parse(File.ReadAllText(WorktreeLeasePath));
            return lease.RootElement.GetProperty("subjectSha").GetString();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException)
        {
            return null;
        }
    }

    private async Task PreserveRetainedWorktreeAsync(string reason, CancellationToken ct)
    {
        var root = Path.Combine(ProjectCachePath, ".retained-worktrees", _safeTaskKey);
        Directory.CreateDirectory(root);
        var destination = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var head = (await Git(["rev-parse", "HEAD"], RepoPath, ct)).StdOut.Trim();
        // Keep HEAD and the index intact when the active branch is reused by
        // the replacement. Checkout/switch would refuse an unmerged index.
        await Git(["update-ref", "--no-deref", "HEAD", head], RepoPath, ct);
        await Git(["worktree", "move", RepoPath, destination], SharedRepoPath, ct);
        _log($"worktree-retained-moved-aside path={RepoPath} destination={destination} reason={reason} localSha={head}");
        DeleteWorktreeLease();
    }

    private async Task<bool> TryResumePushProtectionAsync(CancellationToken ct)
    {
        if (!File.Exists(PushProtectionMarkerPath) || !File.Exists(WorktreeLeasePath)) return false;
        try
        {
            var marker = JsonSerializer.Deserialize<PushProtectionMarker>(
                await File.ReadAllTextAsync(PushProtectionMarkerPath, ct));
            using var lease = JsonDocument.Parse(await File.ReadAllTextAsync(WorktreeLeasePath, ct));
            if (marker is null || marker.TaskKey != _safeTaskKey || marker.ProjectId != _projectId ||
                marker.Branch != _workBranch ||
                lease.RootElement.GetProperty("taskKey").GetString() != _safeTaskKey ||
                lease.RootElement.GetProperty("projectId").GetString() != _projectId ||
                lease.RootElement.GetProperty("runAttemptId").GetString() != marker.RunAttemptId ||
                lease.RootElement.GetProperty("owner").GetString() != _options.RunnerId ||
                lease.RootElement.GetProperty("subjectSha").GetString() != marker.BaseSha ||
                lease.RootElement.GetProperty("worktreePath").GetString() != RepoPath)
                return false;
            var head = (await Git(["rev-parse", "HEAD"], RepoPath, ct)).StdOut.Trim();
            if (head != marker.LocalSha || !await IsAncestorAsync(marker.BaseSha, head, ct)) return false;
            if (marker.Cause.Commit is { } offending)
            {
                var resolved = (await Git(["rev-parse", "--verify", offending + "^{commit}"], RepoPath, ct)).StdOut.Trim();
                if (!await IsAncestorAsync(marker.BaseSha, resolved, ct) ||
                    !await IsAncestorAsync(resolved, head, ct) ||
                    string.Equals(resolved, marker.BaseSha, StringComparison.OrdinalIgnoreCase)) return false;
                var published = await Git(["branch", "-r", "--contains", resolved], RepoPath, ct);
                if (!string.IsNullOrWhiteSpace(published.StdOut)) return false;
            }
            else
            {
                if (await ScanStagedDiffAsync(ct) is not { } found ||
                    found.SecretType != marker.Cause.SecretType || found.Path != marker.Cause.Path)
                    return false;
            }
            _startedHead = marker.BaseSha;
            _startedFromSalvage = true;
            _preparedIntegrationBranch = _baseBranch;
            _pushProtectionRecovery = marker.Cause;
            WriteWorktreeLease(marker.BaseSha);
            return true;
        }
        catch (Exception error) when (error is not (OperationCanceledException or RunnerGitTimeoutException))
        {
            _log($"push-protection-recovery-rejected path={RepoPath} error={OneLine(error.Message)}");
            return false;
        }
    }

    private async Task<PushProtectionCause?> ScanStagedDiffAsync(CancellationToken ct)
    {
        // ProcessRunner retains only a bounded output tail. Inspect each line as
        // Git emits it so a large staged diff cannot hide an early match.
        var scanner = new PushProtection.PushProtectionDiffScanner();
        var result = await ProjectGitAsync(
            ["diff", "--cached", "--unified=0", "--no-ext-diff", "--diff-filter=ACMR"],
            workingDirectory: RepoPath,
            onStdOut: scanner.AddLine,
            ct: ct);
        if (!result.Success)
            throw new InvalidOperationException($"git staged diff failed ({result.ExitCode}): {result.StdErr.Trim()}");
        return scanner.Cause;
    }

    public Task<string> PrepareAsync(CancellationToken ct) => PrepareAsync(ct, replaceRetained: false);

    internal Task<string> ReplaceRetainedAfterPreparationFailureAsync(CancellationToken ct)
        => PrepareAsync(ct, replaceRetained: true);

    private async Task<string> PrepareWorktreeAsync(CancellationToken ct, bool replaceRetained)
    {
        await FinishSecuredRemovalAsync(ct);

        var gate = await EnterRepositoryAsync(SharedRepoPath, GitDeadlines, ct);
        try
        {
            if (replaceRetained)
            {
                await PreserveRetainedWorktreeAsync("repository-preparation-failed", ct);
                ResumedRetainedWorktree = false;
                _startedHead = null;
                _startedFromSalvage = false;
            }
            var existingClone = Directory.Exists(SharedGitDirectory(SharedRepoPath));
            if (!existingClone)
            {
                _log($"git clone origin -> {SharedRepoPath}");
                await Git(["clone", TransportUrl(RegisteredRepositoryUrl()), SharedRepoPath], ProjectCachePath, ct);
            }
            await ConfigureOriginAsync(ct);
            if (existingClone)
            {
                _log("git fetch origin --prune");
                await Git(["fetch", "origin", "--prune"], SharedRepoPath, ct);
            }
            // Reclaim debris from a process crash before creating the new
            // linked checkout. A crashed process may have left its only copy of
            // the work here, so the same salvage invariant as normal teardown
            // applies before anything is removed.
            if (Directory.Exists(RepoPath))
            {
                if (!File.Exists(Path.Combine(RepoPath, ".git")))
                    await QuarantineBrokenWorktreeAsync(ct);
                else
                {
                    if (File.Exists(RetainedWorktreeMarkerPath) || File.Exists(PushProtectionMarkerPath))
                    {
                        try { await RecoverRetainedOperationAsync(ct); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            throw new InvalidOperationException(
                                $"{CodingPreparationFailure.DiagnosticPrefix} while inspecting or preserving the retained worktree. {ex.Message}", ex);
                        }
                    }
                    if (Directory.Exists(RepoPath))
                    {
                        if (!_requiresFreshContinuationPreparation && await TryResumePushProtectionAsync(ct))
                        {
                            _log($"push-protection-recovery-ready path={RepoPath} cause={_pushProtectionRecovery!.Summary}");
                            return _workBranch;
                        }
                        if (!_requiresFreshContinuationPreparation && await TryResumeRetainedWorktreeAsync(ct))
                            return _workBranch;
                        var retained = await SecureAndRemoveAsync(quarantine: HasFencedGeneration, ct);
                        _pickupReconciliation = retained.Reconciliation;
                    }
                }
            }
            await TryGit(["worktree", "prune"], SharedRepoPath, ct);

            // Resolve the pickup branch after retained work is secured. That
            // salvage may have created the canonical runner ref, which must be
            // the authoritative continuation base instead of the requested
            // project branch.
            // A registered project's integration branch is registry-owned. A
            // process-wide one-shot branch override must never move that
            // project's stable checkout away from its baseline.
            var requested = _isProjectClone || string.IsNullOrWhiteSpace(_options.Branch)
                ? _baseBranch
                : _options.Branch!;
            var requestedBase = await BranchExistsOnOrigin(requested, ct)
                ? requested
                : await OriginDefaultBranch(ct) ?? _baseBranch;
            string branch;
            if (!HasFencedGeneration && await BranchExistsOnOrigin(_workBranch, ct))
            {
                branch = _workBranch;
                _log($"resuming task from existing salvage branch 'origin/{_workBranch}'");
            }
            else
            {
                branch = requestedBase;
            }
            _preparedIntegrationBranch = requestedBase;
            if (branch != requested && branch != _workBranch)
                _log($"branch '{requested}' not found on origin; falling back to base branch '{branch}'");

            await TryGit(["branch", "-D", _workBranch], SharedRepoPath, ct);
            // AGT-2870: a continuation round starts on the salvage its previous
            // round left behind, so the rescued work is in the checkout before
            // the agent reads its finishing instruction. The integration branch
            // resolved above is merged without rewriting the salvage commit.
            var continuation = await ResolveContinuationBaseAsync(ct);
            if (continuation is not null) branch = continuation.Branch;
            var authoritativeBase = continuation?.CommitSha
                ?? await FetchRemoteBranchHeadAsync(branch, ct)
                ?? throw new InvalidOperationException($"Authoritative pickup branch 'origin/{branch}' disappeared during preparation.");
            await UpdateStableCheckoutAsync(requestedBase, ct);
            _log($"worktree-authoritative-base branch=refs/heads/{branch} sha={authoritativeBase} path={RepoPath}");
            _log($"git worktree add {RepoPath} on {_workBranch} from refs/heads/{branch} at {ShortSha(authoritativeBase)}");
            await CreateWorktreeAsync(authoritativeBase, ct);

            if (continuation is not null)
            {
                var integrationHead = await FetchRemoteBranchHeadAsync(requestedBase, ct)
                    ?? throw new InvalidOperationException($"Integration branch 'origin/{requestedBase}' disappeared during preparation.");
                var reviewFix = ContinuationBaseReasons.IsReviewFixRound(_continuationBaseReason);
                var preparedNetChange = !_requiresFreshContinuationPreparation
                    && await TryPreparePublishedNetChangeAsync(authoritativeBase, integrationHead, reviewFix, ct);
                if (!preparedNetChange && !reviewFix)
                    await PrepareContinuationMergeAsync(authoritativeBase, integrationHead, ct);
            }

            _startedFromSalvage = continuation is not null
                || string.Equals(branch, _workBranch, StringComparison.Ordinal);
            _startedHead = (await Git(["rev-parse", "HEAD"], RepoPath, ct)).StdOut.Trim();
            WriteWorktreeLease(_startedHead);
            _log($"task worktree ready on '{_workBranch}' at {ShortSha(_startedHead)}");
            return branch;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> TryPreparePublishedNetChangeAsync(
        string deliverySha, string integrationSha, bool reviewFix, CancellationToken ct)
    {
        var mergeBase = await ProjectGitAsync(["merge-base", deliverySha, integrationSha], RepoPath, ct);
        if (mergeBase.ExitCode == 1 || mergeBase.StdOut.Trim() == integrationSha) return false;
        if (!mergeBase.Success)
            throw new InvalidOperationException($"Could not find the continuation merge base: {mergeBase.StdErr.Trim()}");

        // The publication records the original delivery but does not give Git
        // its ancestry. Use that delivery as the three-way base for new edits.
        const string trailer = "Agent-Studio-Net-Change-Of";
        var publications = await Git(["log", "--first-parent", $"--grep=^{trailer}: ",
            $"--format=%(trailers:key={trailer},valueonly)",
            $"{mergeBase.StdOut.Trim()}..{integrationSha}"], RepoPath, ct);
        foreach (var source in publications.StdOut.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (source.Length != deliverySha.Length || !source.All(Uri.IsHexDigit)
                || !(await ProjectGitAsync(["cat-file", "-e", source + "^{commit}"], RepoPath, ct)).Success
                || !await IsAncestorAsync(source, deliverySha, ct)
                || await IsAncestorAsync(source, integrationSha, ct)) continue;

            var merge = await ProjectGitAsync(["merge-tree", "--write-tree",
                "--merge-base=" + source, deliverySha, integrationSha], RepoPath, ct);
            if (!merge.Success)
            {
                if (merge.ExitCode == 1 && !reviewFix) return false;
                var error = merge.ExitCode == 1
                    ? $"Merging the integration branch after net-change publication of {source} conflicts. {merge.StdOut.Trim()}"
                    : $"Could not merge the integration branch after net-change publication of {source}: {merge.StdErr.Trim()}";
                var failed = new ContinuationMergePreparation(ContinuationMergePreparationOutcome.Aborted,
                    deliverySha, integrationSha, deliverySha, [], error);
                await SaveContinuationPreparationAsync(failed, ct);
                throw new ContinuationMergePreparationException(failed);
            }

            var commit = await Git(["-c", "user.name=Agent Studio Runner",
                "-c", $"user.email={RunnerCommitEmail}", "commit-tree", merge.StdOut.Trim(),
                "-p", deliverySha, "-p", integrationSha,
                "-m", WithCommitCoAuthor("Merge integration branch after net-change publication")], RepoPath, ct);
            var head = commit.StdOut.Trim();
            await Git(["reset", "--hard", head], RepoPath, ct);
            await SaveContinuationPreparationAsync(new(ContinuationMergePreparationOutcome.Merged,
                deliverySha, integrationSha, head, [], null), ct);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Prepare the exact fetched objects. A real conflict is an active platform
    /// merge, ready for file edits; an operational failure never starts an agent
    /// on an aborted, older tree. The record lives in worktree Git metadata so
    /// it cannot enter the immutable product delivery.
    /// </summary>
    public async Task<ContinuationMergePreparation> PrepareContinuationMergeAsync(
        string deliverySha, string integrationSha, CancellationToken ct)
    {
        var outcome = ContinuationMergePreparationOutcome.AlreadyContainsTarget;
        IReadOnlyList<string> files = [];
        string? error = null;
        if (!await IsAncestorAsync(integrationSha, deliverySha, ct))
        {
            // Git's own subject for this merge, plus the co-author trailer when set.
            List<string> mergeMessage = _commitCoAuthor is null
                ? []
                : ["-m", WithCommitCoAuthor($"Merge commit '{integrationSha}'")];
            var merged = await ProjectGitAsync([
                "-c", "user.name=Agent Studio Runner",
                "-c", $"user.email={RunnerCommitEmail}",
                "merge", "--no-ff", "--no-edit", .. mergeMessage, integrationSha
            ], RepoPath, ct);
            if (merged.Success)
                outcome = ContinuationMergePreparationOutcome.Merged;
            else
            {
                var unmerged = await Git(["diff", "--name-only", "--diff-filter=U", "-z"], RepoPath, ct);
                files = unmerged.StdOut.TrimEnd('\r', '\n').Split('\0', StringSplitOptions.RemoveEmptyEntries);
                var mergeHead = await ProjectGitAsync(["rev-parse", "--verify", "MERGE_HEAD"], RepoPath, ct);
                if (files.Count > 0 && mergeHead.Success
                    && string.Equals(mergeHead.StdOut.Trim(), integrationSha, StringComparison.OrdinalIgnoreCase))
                    outcome = ContinuationMergePreparationOutcome.Conflicted;
                else
                {
                    // Preserve the failure and verify cleanup. Neither a failed
                    // merge nor an unsuccessful abort is a coding handoff.
                    var abort = await ProjectGitAsync(["merge", "--abort"], RepoPath, ct);
                    outcome = abort.Success ? ContinuationMergePreparationOutcome.Aborted
                        : ContinuationMergePreparationOutcome.AbortFailed;
                    error = $"{merged.StdErr.Trim()} {merged.StdOut.Trim()} Abort: {abort.StdErr.Trim()}".Trim();
                }
            }
        }
        var head = (await Git(["rev-parse", "HEAD"], RepoPath, ct)).StdOut.Trim();
        var preparation = new ContinuationMergePreparation(outcome, deliverySha, integrationSha, head, files, error);
        await SaveContinuationPreparationAsync(preparation, ct);
        if (!preparation.Runnable)
            throw new ContinuationMergePreparationException(preparation);
        return preparation;
    }

    private async Task SaveContinuationPreparationAsync(ContinuationMergePreparation preparation, CancellationToken ct)
    {
        ContinuationPreparation = preparation;
        await File.WriteAllTextAsync(await IntegrationPreparationPathAsync(ct),
            JsonSerializer.Serialize(preparation, IntegrationPreparationJson), ct);
        _log($"worktree-continuation-preparation outcome={preparation.Outcome} deliverySha={preparation.DeliverySha} integrationSha={preparation.IntegrationSha} headSha={preparation.HeadSha} files={JsonSerializer.Serialize(preparation.UnresolvedFiles)}");
    }

    private async Task<string> IntegrationPreparationPathAsync(CancellationToken ct)
    {
        var result = await Git(["rev-parse", "--git-path", IntegrationPreparationFileName], RepoPath, ct);
        return Path.GetFullPath(result.StdOut.Trim(), RepoPath);
    }

    private async Task<bool> IsCommittedConflictResolutionAsync(string head, CancellationToken ct)
    {
        var preparation = ContinuationPreparation;
        if (preparation is null)
        {
            try
            {
                var path = await IntegrationPreparationPathAsync(ct);
                preparation = JsonSerializer.Deserialize<ContinuationMergePreparation>(
                    await File.ReadAllTextAsync(path, ct), IntegrationPreparationJson);
            }
            catch (FileNotFoundException)
            {
                // Ordinary worktrees have no integration preparation record.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _log($"worktree-conflict-evidence-unavailable path={RepoPath} error={OneLine(ex.Message)}");
            }
        }

        if (preparation?.Outcome != ContinuationMergePreparationOutcome.Conflicted)
            return false;

        var parents = await Git(["rev-list", "--parents", "-n", "1", head], RepoPath, ct);
        return string.Equals(parents.StdOut.Trim(),
            $"{head} {preparation.DeliverySha} {preparation.IntegrationSha}", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The continuation base this claim was given, resolved against origin, or
    /// null when the claim named none. A supplied base is required: a missing
    /// or moved ref fails preparation before an agent can start from unrelated
    /// integration history.
    /// </summary>
    private async Task<SalvageContinuationBase?> ResolveContinuationBaseAsync(CancellationToken ct)
    {
        if (_continuationBaseRef is null || _continuationBaseSha is null)
        {
            if (_continuationBaseRequired)
                throw Unavailable(ContinuationBaseUnavailableException.Incomplete, observedSha: null);
            return null;
        }
        string? head;
        try
        {
            head = await FetchRemoteBranchHeadAsync(_continuationBaseRef, ct);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or RunnerGitTimeoutException))
        {
            if (_continuationBaseRequired)
                throw Unavailable(ContinuationBaseUnavailableException.Unreadable, observedSha: null, ex);
            _log(
                $"worktree-continuation-base-unreadable ref=refs/heads/{_continuationBaseRef} " +
                $"error={OneLine(ex.Message)}; starting from the integration branch");
            return null;
        }
        if (head is null)
        {
            if (_continuationBaseRequired)
                throw Unavailable(ContinuationBaseUnavailableException.Missing, observedSha: null);
            _log(
                $"worktree-continuation-base-missing ref=refs/heads/{_continuationBaseRef} " +
                $"expectedSha={_continuationBaseSha}; starting from the integration branch");
            return null;
        }
        if (!string.Equals(head, _continuationBaseSha, StringComparison.OrdinalIgnoreCase))
        {
            if (_continuationBaseRequired)
                throw Unavailable(ContinuationBaseUnavailableException.Moved, head);
            _log(
                $"worktree-continuation-base-moved ref=refs/heads/{_continuationBaseRef} " +
                $"expectedSha={_continuationBaseSha} observedSha={head}; " +
                "starting from the integration branch");
            return null;
        }
        _log(
            $"worktree-continuation-base ref=refs/heads/{_continuationBaseRef} " +
            $"sha={head} required={_continuationBaseRequired.ToString().ToLowerInvariant()} path={RepoPath}");
        return new SalvageContinuationBase(_continuationBaseRef, head);
    }

    private ContinuationBaseUnavailableException Unavailable(
        string reasonCode, string? observedSha, Exception? inner = null)
    {
        var failure = new ContinuationBaseUnavailableException(
            reasonCode,
            _continuationBaseRef is null ? null : $"refs/heads/{_continuationBaseRef}",
            _continuationBaseSha,
            observedSha,
            inner);
        _log(
            $"worktree-{reasonCode} ref={failure.Ref ?? "none"} expectedSha={failure.ExpectedSha ?? "none"} " +
            $"observedSha={observedSha ?? "none"} required=true" +
            (inner is null ? string.Empty : $" error={OneLine(inner.Message)}") +
            "; not starting from the integration branch");
        return failure;
    }

    /// <summary>
    /// AGT-4822: the definition at the tip of this card's integration branch,
    /// read from git objects with the target commit's own file list, so a card
    /// checkout whose definition is invalid can be prepared with it. Null when
    /// the target has no definition or its objects cannot be read.
    /// </summary>
    internal async Task<ProjectDefinitionTarget?> ReadIntegrationTargetDefinitionAsync(CancellationToken ct)
    {
        var trackingRef = $"refs/remotes/origin/{ToBranchName(IntegrationBranchRef)}";
        var resolved = await ProjectGitAsync(["rev-parse", "--verify", trackingRef + "^{commit}"], RepoPath, ct);
        if (!resolved.Success) return null;
        var sha = resolved.StdOut.Trim();
        var blob = await ProjectGitAsync(["show", $"{sha}:{ProjectPreparationPaths.Definition}"], RepoPath, ct);
        if (!blob.Success || string.IsNullOrWhiteSpace(blob.StdOut)) return null;
        var listing = await ProjectGitAsync(["ls-tree", "-r", "--name-only", "-z", sha], RepoPath, ct);
        // A listing at the capture bound may be truncated; it cannot prove a
        // referenced file absent, so only the definition's shape is checked.
        const int captureLimit = 2 * 1024 * 1024;
        Func<string, bool>? files = listing.Success && listing.StdOut.Length < captureLimit
            ? listing.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.Ordinal).Contains
            : null;
        return new ProjectDefinitionTarget(IntegrationBranchRef, sha, blob.StdOut, files);
    }

    private static string ToBranchName(string value)
    {
        var branch = value.Trim();
        if (branch.StartsWith("refs/heads/", StringComparison.OrdinalIgnoreCase))
            return branch["refs/heads/".Length..];
        if (branch.StartsWith("origin/", StringComparison.OrdinalIgnoreCase))
            return branch["origin/".Length..];
        return branch;
    }

    /// <summary>
    /// Proves the registered fetch and push path before the server leases the
    /// first card for this host/project pair. It prepares the same shared clone
    /// later task worktrees use, so a green result is not a disposable probe of
    /// a different path.
    /// </summary>
    public static Task<ProjectDeliveryPreflightResult> PreflightProjectAsync(
        RunnerOptions options,
        string projectId,
        string repositoryUrl,
        string defaultBranch,
        Action<string> log,
        CancellationToken ct)
        => PreflightProjectAsync(options, projectId, repositoryUrl, defaultBranch, log,
            RunnerGitDeadlines.FromEnvironment(), ct);

    internal static async Task<ProjectDeliveryPreflightResult> PreflightProjectAsync(
        RunnerOptions options,
        string projectId,
        string repositoryUrl,
        string defaultBranch,
        Action<string> log,
        RunnerGitDeadlines deadlines,
        CancellationToken ct)
    {
        var expected = RepositoryCredentialRouting.RepositoryUrl(repositoryUrl.Trim(), options.EnrolledRepositoryIdentity);
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(expected)
            || string.IsNullOrWhiteSpace(defaultBranch))
            return new(false, expected, expected, "project id and repository URL are required");

        var projectPath = CachePathForProject(options.WorkDir, projectId);
        var sharedRepoPath = Path.Combine(projectPath, "repo");
        Directory.CreateDirectory(projectPath);

        Task<ProcessResult> ProjectGit(IReadOnlyList<string> args, string directory, CancellationToken token,
            Action<Task>? onTerminationPending = null)
        {
            var (selected, environment) = options.EnrolledRepositoryIdentity
                ? (args, null)
                : RunnerFirstRunGitCredentials.ForProjectGit(options.StateDir, expected, args);
            var command = args[0] == "fetch"
                ? (IReadOnlyList<string>)["-c", "fetch.writeCommitGraph=false", "-c", "maintenance.auto=false", .. selected]
                : selected;
            return deadlines.RunAsync(args, directory, token, command, environment,
                repository: sharedRepoPath, onTerminationPending: onTerminationPending);
        }
        var probes = new PendingGitProbeCleanup(projectPath, expected,
            $"refs/heads/runner/{SafeSegment(options.RunnerId)}/delivery-preflight-", deadlines,
            (args, token, onTerminationPending) => ProjectGit(args, sharedRepoPath, token, onTerminationPending),
            repositoryUrl.Trim());
        PendingGitProbeCleanup.ProbeLease? pendingProbe = null;
        var deleteAttempted = false;

        SemaphoreSlim? gate = null;
        try
        {
            gate = await EnterRepositoryAsync(sharedRepoPath, deadlines, ct);
            await deadlines.EnsureWritableAsync(sharedRepoPath, log, ct);
            if (!Directory.Exists(SharedGitDirectory(sharedRepoPath)))
            {
                log($"project-delivery-preflight clone project={projectId} repository={expected}");
                // A full clone, like the one PrepareAsync makes: a `--no-checkout`
                // clone leaves an empty index, which the first claim's stable
                // checkout update reads as local changes and refuses (AGT-2985).
                var clone = await ProjectGit(["clone", expected, sharedRepoPath], projectPath, ct);
                if (!clone.Success) return Failed("clone", clone, expected, expected);
            }

            var fetchSet = await ProjectGit(["config", "--replace-all", "remote.origin.url", expected], sharedRepoPath, ct);
            if (!fetchSet.Success) return Failed("set fetch URL", fetchSet, expected, expected);
            var pushSet = await ProjectGit(["config", "--replace-all", "remote.origin.pushurl", expected], sharedRepoPath, ct);
            if (!pushSet.Success) return Failed("set push URL", pushSet, expected, expected);

            var fetch = await ProjectGit(["config", "--get", "remote.origin.url"], sharedRepoPath, ct);
            if (!fetch.Success) return Failed("read fetch URL", fetch, expected, expected);
            var push = await ProjectGit(["config", "--get", "remote.origin.pushurl"], sharedRepoPath, ct);
            if (!push.Success) return Failed("read push URL", push, fetch.StdOut.Trim(), expected);
            var fetchUrl = fetch.StdOut.Trim();
            var pushUrl = push.StdOut.Trim();
            if (!SameRemote(fetchUrl, expected) || !SameRemote(pushUrl, expected))
                return new(false, fetchUrl, pushUrl,
                    $"fetch/push URL mismatch: registered={expected}, fetch={fetchUrl}, push={pushUrl}");

            await deadlines.EnsureWritableAsync(sharedRepoPath, log, ct);
            var fetchResult = await ProjectGit(["fetch", "origin", "--prune"], sharedRepoPath, ct);
            if (!fetchResult.Success) return Failed("fetch", fetchResult, fetchUrl, pushUrl);

            if (await probes.RepairAsync(ct) is { } repairFailure)
                return Failed("previous write probe cleanup", repairFailure, fetchUrl, pushUrl);
            var sourceRef = $"refs/remotes/origin/{defaultBranch.Trim()}";
            var source = await ProjectGit(["show-ref", "--verify", "--quiet", sourceRef], sharedRepoPath, ct);
            if (!source.Success)
                return new(
                    false,
                    fetchUrl,
                    pushUrl,
                    $"target branch '{defaultBranch.Trim()}' does not exist on the registered repository");
            pendingProbe = probes.Track();
            var probeRef = pendingProbe.Reference;
            var writable = await probes.PublishAsync(pendingProbe, sourceRef, ct);
            if (!writable.Success)
                return Failed("write probe", writable, fetchUrl, pushUrl);

            deleteAttempted = true;
            var cleanup = await probes.DeleteAsync(pendingProbe);
            return cleanup.Success
                ? new(
                    true,
                    fetchUrl,
                    pushUrl,
                    $"clone/fetch URLs match registration; target branch '{defaultBranch.Trim()}' exists; write probe created and removed {probeRef}")
                : Failed("write probe cleanup", cleanup, fetchUrl, pushUrl);
        }
        catch (RunnerGitTimeoutException ex)
        {
            return new(false, expected, expected, ex.Message) { TimedOutOperation = ex.Operation };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(false, expected, expected, $"preflight exception: {OneLine(ex.Message)}");
        }
        finally
        {
            try
            {
                using (pendingProbe)
                {
                    if (pendingProbe is not null && !deleteAttempted)
                        await probes.DeleteAfterFailureAsync(pendingProbe, log);
                }
            }
            finally
            {
                gate?.Release();
            }
        }
    }

    internal static ProjectDeliveryPreflightResult Failed(
        string stage, ProcessResult result, string fetchUrl, string pushUrl) =>
        new(false, fetchUrl, pushUrl, GitPushProbe.FormatFailure(stage, result));

    private static bool SameRemote(string actual, string expected) =>
        string.Equals(actual.Trim().TrimEnd('/'), expected.Trim().TrimEnd('/'), StringComparison.Ordinal);

    internal static async Task<bool> IsProjectCacheWarmAsync(
        RunnerOptions options, string projectId, string origin, string integrationRef,
        string expectedCommit, CancellationToken ct)
    {
        var cache = Path.Combine(CachePathForProject(options.WorkDir, projectId), "repo");
        if (!Directory.Exists(Path.Combine(cache, ".git"))) return false;

        var configured = await ProcessRunner.RunAsync("git",
            ["config", "--local", "--get-all", "remote.origin.url"], cache, ct: ct);
        if (!configured.Success || !SameRemote(
            RepositoryCredentialRouting.RepositoryUrl(configured.StdOut.Trim(), options.EnrolledRepositoryIdentity),
            RepositoryCredentialRouting.RepositoryUrl(origin, options.EnrolledRepositoryIdentity))) return false;

        var trackingRef = $"refs/remotes/origin/{ToBranchName(integrationRef)}";
        var local = await ProcessRunner.RunAsync("git",
            ["rev-parse", "--verify", trackingRef + "^{commit}"], cache, ct: ct);
        return local.Success && local.StdOut.Trim().Equals(expectedCommit, StringComparison.OrdinalIgnoreCase);
    }

    private async Task ConfigureOriginAsync(CancellationToken ct)
    {
        var fetchUrl = TransportUrl(RegisteredRepositoryUrl());
        // Enforce the project-clone invariant at the mutation point as well as
        // in constructor resolution. A later caller or fallback change must
        // never make a project push anywhere except its registered fetch URL.
        var pushUrl = _isProjectClone || _gitPushRemote is null ? fetchUrl : TransportUrl(_gitPushRemote);
        var source = _isProjectClone ? "project-registry" : "runner-fallback";
        // replace-all repairs clones that accumulated more than one stale fetch
        // or push URL. `remote set-url` refuses either multi-value configuration.
        await Git(["config", "--replace-all", "remote.origin.url", fetchUrl], SharedRepoPath, ct);
        await Git(["config", "--replace-all", "remote.origin.pushurl", pushUrl], SharedRepoPath, ct);
        _log(
            $"git-remote-configured projectId={_projectId ?? "legacy"} source={source} " +
            $"fetchUrl={fetchUrl} pushUrl={pushUrl}");
    }

    private InvalidOperationException MissingRepositoryUrl()
        => _isProjectClone
            ? new InvalidOperationException(
                $"Project '{_projectId ?? "unknown"}' is not remote-capable because its registry has no repository URL.")
            : new InvalidOperationException(
                "The one-shot run has no repositoryUrl and RUNNER_GIT_REMOTE is not configured as a fallback.");

    private async Task QuarantineBrokenWorktreeAsync(CancellationToken ct)
    {
        // A worktree without .git cannot be salvaged with git status. Keep every
        // byte for an operator and release the shared repository registration.
        var root = Path.Combine(_options.StateDir, "quarantine", _safeTaskKey);
        Directory.CreateDirectory(root);
        var destination = Path.Combine(root, DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff") + "-" + Guid.NewGuid().ToString("N"));
        var refs = await ProjectGitAsync(
            ["ls-remote", "--heads", "origin", $"refs/heads/agent-studio/salvage/{SafeSegment(_options.RunnerId)}/{_safeTaskKey}/*"],
            SharedRepoPath, ct);
        var availableRefs = refs.Success
            ? string.Join(",", refs.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split('\t').Last()))
            : $"unavailable ({refs.StdErr.Trim()})";
        if (availableRefs.Length > 1000) availableRefs = availableRefs[..1000];
        try
        {
            Directory.Move(RepoPath, destination);
            await TryGit(["worktree", "prune"], SharedRepoPath, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var detail = $"worktree={RepoPath}; quarantine={destination}; salvageRefs={availableRefs}; error={OneLine(ex.Message)}";
            _log($"worktree-metadata-quarantine-failed task={_safeTaskKey} {detail}");
            throw new InvalidOperationException(detail, ex);
        }
        _log($"worktree-metadata-missing quarantined task={_safeTaskKey} path={destination} " +
             $"salvageRefs={availableRefs}; shared worktree registration pruned");
    }

    /// <summary>
    /// What this worktree holds beyond the integration branch, without changing
    /// anything. Null when that cannot be told: no Git metadata, or a checkout
    /// whose creation never finished.
    /// </summary>
    internal async Task<UndeliveredWork?> InspectUndeliveredWorkAsync(CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(RepoPath, ".git")) || IncompleteCreation() is not null) return null;
        var integration = $"refs/remotes/origin/{ToBranchName(_preparedIntegrationBranch ?? _baseBranch)}";
        var head = (await Git(["rev-parse", "HEAD"], RepoPath, ct)).StdOut.Trim();
        var forkPoint = (await Git(["merge-base", "HEAD", integration], RepoPath, ct)).StdOut.Trim();
        var tracked = await Git(["diff", "--name-only", "-z", forkPoint], RepoPath, ct);
        var untracked = await Git(["ls-files", "--others", "--exclude-standard", "-z"], RepoPath, ct);
        var files = SplitPaths(tracked).Union(SplitPaths(untracked), StringComparer.Ordinal).Count();
        return new UndeliveredWork(head, forkPoint, files);
    }

    /// <summary>
    /// Removes a worktree that <see cref="InspectUndeliveredWorkAsync"/> found clean.
    /// Its commit is part of the integration branch, so no ref is published for it.
    /// </summary>
    internal Task RemoveCleanWorktreeAsync(UndeliveredWork work, CancellationToken ct)
        => work.IsClean
            ? RemoveOrDeferAsync(WorktreeTeardownResult.Clean(work.HeadSha), ct)
            : throw new InvalidOperationException($"Worktree '{RepoPath}' holds undelivered work.");

    public Task<WorktreeTeardownResult> TeardownAsync(string outcome, CancellationToken ct)
        => TeardownAsync(outcome, sourceRunAttemptId: null, ct);

    public Task<WorktreeTeardownResult> TeardownAsync(
        string outcome,
        string? sourceRunAttemptId,
        CancellationToken ct,
        Action<WorktreeTeardownResult>? beforeRemoval = null)
        => WithSalvageGateAsync(async token =>
        {
            var secured = await SecureAsync(outcome, sourceRunAttemptId,
                immutableRefRequired: false, quarantine: false, token, beforeRemoval);
            return secured with { Reconciliation = _pickupReconciliation ?? secured.Reconciliation };
        }, retainForResume: true, removeAfterSecure: true, ct);

    /// <summary>
    /// Preserves a fenced-out generation without publishing a delivery ref.
    /// Quarantine refs are generation- and SHA-specific, so a late runner can
    /// never replace the current attempt's salvage or result identity.
    /// </summary>
    public Task<WorktreeTeardownResult> TeardownToQuarantineAsync(
        string outcome,
        string? sourceRunAttemptId,
        CancellationToken ct)
        => WithSalvageGateAsync(token =>
            SecureAsync(outcome, sourceRunAttemptId,
                immutableRefRequired: false, quarantine: true, token),
            retainForResume: false, removeAfterSecure: true, ct);

    internal async Task ImportContainerChangesAsync(WorkContainers.WorkResultPayload payload, CancellationToken ct)
    {
        if (BaseSha != payload.InputSha)
            throw new InvalidDataException("Container changes do not match the prepared coding base.");
        var head = (await Git(["rev-parse", "HEAD"], RepoPath, ct)).StdOut.Trim();
        if (head != payload.InputSha)
        {
            // Publication may have committed between a previous import and
            // the outbox write. Only the exact platform commit can resume.
            var identity = (await Git(["show", "-s", "--format=%T %P", "HEAD"], RepoPath, ct)).StdOut.Trim();
            if (identity == $"{payload.OutputTree} {payload.InputSha}") return;
            throw new InvalidDataException("The coding checkout moved outside the exported lineage.");
        }

        var scratch = Directory.CreateTempSubdirectory("agent-container-delta-");
        try
        {
            var index = Path.Combine(scratch.FullName, "index");
            var patch = Path.Combine(scratch.FullName, "changes.patch");
            var environment = new Dictionary<string, string?> { ["GIT_INDEX_FILE"] = index };
            async Task<string> IndexAsync(string[] args)
            {
                var result = await GitDeadlines.RunAsync(args, RepoPath, ct, environment: environment, repository: SharedRepoPath);
                if (!result.Success) throw new InvalidDataException("Invalid container Git delta.");
                return result.StdOut.Trim();
            }
            await IndexAsync(["read-tree", payload.InputSha]);
            if (payload.Patch is { Length: > 0 } bytes)
            {
                await File.WriteAllBytesAsync(patch, bytes, ct);
                await IndexAsync(["apply", "--cached", "--whitespace=nowarn", patch]);
            }
            var isNewSymlink = false;
            var modes = await GitDeadlines.RunAsync(
                ["diff", "--cached", "--raw", "--no-renames", payload.InputSha, "--"],
                RepoPath, ct, environment: environment, repository: SharedRepoPath,
                onStdOut: line =>
                {
                    if (line.Length > 14 && line[0] == ':' && line.AsSpan(8, 6).SequenceEqual("120000"))
                        isNewSymlink = true;
                });
            if (!modes.Success || isNewSymlink)
                throw new InvalidDataException("Container Git changes cannot introduce or modify symbolic links.");
            if (await IndexAsync(["write-tree"]) != payload.OutputTree)
                throw new InvalidDataException("Container Git delta does not produce its declared tree.");

            // This is the platform-owned, prepared worktree. Resetting its
            // index and checkout to the verified tree also replays a partial
            // checkout after interruption. HEAD and refs stay untouched.
            await Git(["read-tree", "--reset", "-u", payload.OutputTree!], RepoPath, ct);
        }
        finally { scratch.Delete(recursive: true); }
    }

    /// <summary>
    /// Secure the result on both the salvage ref and a run-scoped immutable ref,
    /// but keep the worktree present until the Task Server acknowledges the
    /// matching result envelope.
    /// </summary>
    public Task<WorktreeTeardownResult> SecureForHandoffAsync(
        string outcome,
        string sourceRunAttemptId,
        CancellationToken ct)
        => WithSalvageGateAsync(token =>
            SecureAsync(outcome, sourceRunAttemptId,
                immutableRefRequired: true, quarantine: false, token),
            retainForResume: true, removeAfterSecure: false, ct);

    private async Task<WorktreeTeardownResult> WithSalvageGateAsync(
        Func<CancellationToken, Task<WorktreeTeardownResult>> secure,
        bool retainForResume,
        bool removeAfterSecure,
        CancellationToken ct)
    {
        // The folder of a deferred removal can be half deleted. Securing it again
        // would publish the missing files as deletions.
        if (WorktreeCleanupMarker.Read(WorktreeLeasePath) is { Secured: true } deferred)
        {
            _log($"worktree-already-secured path={RepoPath} resultSha={deferred.ResultSha} attempt={deferred.RunAttemptId ?? "legacy"}");
            return deferred.RunAttemptId == _sourceRunAttemptId && deferred.Teardown is { } recorded
                ? recorded
                : WorktreeTeardownResult.NoResult;
        }

        // A partial checkout of an unfinished creation has no work to save, and
        // securing it would publish its missing files as deletions.
        if (IncompleteCreation() is not null)
        {
            _log($"worktree-create-incomplete-not-salvaged task={_safeTaskKey} path={RepoPath}");
            return WorktreeTeardownResult.NoResult;
        }

        WorktreeTeardownResult result;
        _salvageLocalSha = _salvageRemoteSha = null;
        // Stop and shutdown callers deliberately pass an independent token.
        // Bound the whole operation, including time spent waiting for the gate.
        using var cleanup = ct.CanBeCanceled ? null : GitDeadlines.BeginCleanup();
        var token = cleanup?.Token ?? ct;
        SemaphoreSlim? gate = null;
        try
        {
            gate = await EnterRepositoryAsync(SharedRepoPath, GitDeadlines, token);
            result = await secure(token);
        }
        catch (OperationCanceledException ex) when (cleanup?.IsCancellationRequested == true)
        {
            var timeout = GitDeadlines.CleanupTimeout("worktree salvage", ex);
            RecordPendingCleanup(timeout);
            throw new WorktreeSalvageException(RepoPath, _workBranch, timeout, _salvageLocalSha, _salvageRemoteSha);
        }
        catch (WorktreeSalvageException ex)
        {
            if (ex.InnerException is RunnerGitTimeoutException timeout)
                RecordPendingCleanup(timeout);
            await RecordPushProtectionFailureAsync(ex, token);
            if (retainForResume)
                await RecordRetainedWorktreeAsync(ex, token);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ex is RunnerGitTimeoutException timeout)
                RecordPendingCleanup(timeout);
            _log($"worktree-salvage-failed branch={_workBranch} path={RepoPath} error={OneLine(ex.Message)}");
            throw new WorktreeSalvageException(RepoPath, _workBranch, ex, _salvageLocalSha, _salvageRemoteSha);
        }
        finally
        {
            gate?.Release();
        }

        if (result.ResultSha is null) return result;
        if (removeAfterSecure)
            await RemoveOrDeferAsync(result, ct);
        else
            _log($"worktree-handoff-secured path={RepoPath} resultSha={result.ResultSha} immutableRef={result.ImmutableResultRef}");
        return result;
    }

    /// <summary>
    /// Removes the folder of a result that is verified on the remote. The result
    /// no longer depends on the folder, so no failure here reaches the caller:
    /// the marker hands the folder to the next preparation of this card or to
    /// <see cref="RunnerWorktreeRetention"/>. Runs without the repository gate,
    /// because a slow deletion would use up the gate wait of other cards.
    /// </summary>
    private async Task RemoveOrDeferAsync(WorktreeTeardownResult secured, CancellationToken ct)
    {
        // Written first, so a runner that dies during the deletion leaves a
        // folder that is known to be secured.
        RecordSecuredRemoval(secured, failure: null);
        try
        {
            await RemoveSecuredWorktreeAsync(secured.SecuredWork, GitDeadlines, ct);
        }
        catch (Exception ex)
        {
            RecordSecuredRemoval(secured, ex);
            _log($"worktree-removal-deferred path={RepoPath} reason={OneLine(ex.Message)}");
        }
    }

    /// <summary>
    /// Completes an open removal of this card before a new worktree is created.
    /// The marker must be gone afterwards: left beside a new checkout it would
    /// declare unsaved work as secured.
    /// </summary>
    private async Task FinishSecuredRemovalAsync(CancellationToken ct)
    {
        if (WorktreeCleanupMarker.Read(WorktreeLeasePath) is not { Secured: true } marker) return;
        await SecuredWorktreeRemoval.RunAsync(SharedRepoPath, RepoPath, _workBranch, GitDeadlines, _log, ct);
        SecuredWorktreeRemoval.DeleteRecords(WorktreeLeasePath);
        _log($"worktree-deferred-removal-completed path={RepoPath} resultSha={marker.ResultSha}");
    }

    private void RecordPendingCleanup(RunnerGitTimeoutException timeout)
    {
        if (!Directory.Exists(RepoPath)) return;

        WriteCleanupMarker(CleanupMarker(timeout));
    }

    private void RecordSecuredRemoval(WorktreeTeardownResult secured, Exception? failure)
        => WriteCleanupMarker(CleanupMarker(failure as RunnerGitTimeoutException) with
        {
            Secured = true,
            ResultSha = secured.ResultSha,
            ResultRef = secured.ImmutableResultRef ?? secured.DeliveryProof?.Ref,
            Teardown = secured,
        });

    private WorktreeCleanupMarker CleanupMarker(RunnerGitTimeoutException? timeout)
        => new(_taskKey, _projectId, _sourceRunAttemptId, _fencingToken, RepoPath, _workBranch,
            timeout?.FailureCode, timeout?.Operation.ToString(), timeout?.Command);

    private void WriteCleanupMarker(WorktreeCleanupMarker marker)
    {
        try
        {
            marker.Write(WorktreeLeasePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"worktree-cleanup-marker-failed path={RepoPath} error={OneLine(ex.Message)}");
        }
    }

    public async Task TeardownAfterHandoffAsync(
        WorktreeTeardownResult secured,
        ResultHandoffAck acknowledgement,
        string expectedRunId,
        string expectedEnvelopeDigest,
        CancellationToken ct)
    {
        new DurableHandoffGate(
            expectedRunId,
            expectedEnvelopeDigest).RequireAcknowledged(acknowledgement);
        await RemovePersistedResultWorktreeAsync(secured, ct);
    }

    internal async Task RemovePersistedResultWorktreeAsync(WorktreeTeardownResult secured, CancellationToken ct)
    {
        // An earlier delivery attempt of this result already left the removal to
        // the sweep. Its folder can be half deleted and has nothing to check.
        if (WorktreeCleanupMarker.Read(WorktreeLeasePath) is { Secured: true } deferred
            && string.Equals(deferred.ResultSha, secured.ResultSha, StringComparison.OrdinalIgnoreCase))
            return;
        var gate = await EnterRepositoryAsync(SharedRepoPath, GitDeadlines, ct);
        try
        {
            if (!Directory.Exists(RepoPath)) return;
            var head = (await Git(["rev-parse", "HEAD"], RepoPath, ct)).StdOut.Trim();
            if (!string.Equals(head, secured.ResultSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Worktree HEAD changed after handoff: expected '{secured.ResultSha}', found '{head}'.");
            }
            var status = (await Git(
                ["status", "--porcelain=v1", "--untracked-files=all"],
                RepoPath,
                ct)).StdOut;
            if (!string.IsNullOrWhiteSpace(status))
            {
                throw new InvalidOperationException(
                    "Worktree changed after handoff acknowledgement; cleanup is blocked so the unjournaled work remains recoverable.");
            }
        }
        finally
        {
            gate.Release();
        }
        await RemoveOrDeferAsync(secured, ct);
    }

    public async Task<WorkspaceDependencyIdentities> ReadDependencyIdentitiesAsync(
        CancellationToken ct)
    {
        var submodules = new List<ResultDependencyIdentity>();
        if (File.Exists(Path.Combine(RepoPath, ".gitmodules")))
        {
            var result = await ProjectGitAsync(
                ["submodule", "status", "--recursive"],
                workingDirectory: RepoPath,
                ct: ct);
            if (!result.Success)
                throw new InvalidOperationException(
                    $"git submodule status failed ({result.ExitCode}): {result.StdErr.Trim()}");
            foreach (var line in result.StdOut.Split(
                         ['\r', '\n'],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                // Git prints a status character, the object ID and the entire
                // path. An initialized checkout can also have a ref description.
                var separator = line.IndexOf(' ', 1);
                if (separator <= 1) continue;
                var path = line[(separator + 1)..];
                var description = path.LastIndexOf(" (", StringComparison.Ordinal);
                if (line[0] is ' ' or '+' && description >= 0 && path.EndsWith(')'))
                    path = path[..description];
                submodules.Add(new ResultDependencyIdentity(path, line[1..separator]));
            }
        }

        var lfsObjects = new List<ResultDependencyIdentity>();
        var attributes = Directory.EnumerateFiles(
                RepoPath,
                ".gitattributes",
                SearchOption.AllDirectories)
            .Where(path => !path.Contains(
                $"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal))
            .ToArray();
        var usesLfs = attributes.Any(path =>
            File.ReadLines(path).Any(line => line.Contains("filter=lfs", StringComparison.Ordinal)));
        if (usesLfs)
        {
            var result = await ProjectGitAsync(
                ["lfs", "ls-files", "--long"],
                workingDirectory: RepoPath,
                ct: ct);
            if (!result.Success)
                throw new InvalidOperationException(
                    $"git lfs ls-files failed ({result.ExitCode}): {result.StdErr.Trim()}");
            foreach (var line in result.StdOut.Split(
                         ['\r', '\n'],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = line.IndexOf(" - ", StringComparison.Ordinal);
                if (separator < 0) separator = line.IndexOf(" * ", StringComparison.Ordinal);
                if (separator <= 0) continue;
                var objectId = line[..separator].Trim();
                var path = line[(separator + 3)..].Trim();
                lfsObjects.Add(new ResultDependencyIdentity(path, objectId));
            }
        }

        return new WorkspaceDependencyIdentities(submodules, lfsObjects);
    }

    /// <summary>
    /// Secures and removes debris during a preparation. The new checkout needs
    /// the path, so a failed removal fails the preparation; the marker lets the
    /// next one finish it. The caller holds the repository gate, so the removal
    /// keeps the limit of a local Git command.
    /// </summary>
    private async Task<WorktreeTeardownResult> SecureAndRemoveAsync(bool quarantine, CancellationToken ct)
    {
        var secured = await SecureAsync("Unknown", sourceRunAttemptId: null,
            immutableRefRequired: false, quarantine, ct);
        RecordSecuredRemoval(secured, failure: null);
        await RemoveSecuredWorktreeAsync(secured.SecuredWork,
            GitDeadlines with { Removal = GitDeadlines.Local }, ct);
        return secured;
    }

    /// <summary>Preserves legacy repository reports in the card artifact folder.</summary>
    public async Task CaptureLegacyRepositoryReportsAsync(CancellationToken ct)
    {
        if (!UsesLegacyRepositoryReports()) return;
        foreach (var (relativePath, artifactName) in new[]
        {
            ("status.md", "legacy-repository-status.md"),
            ("results/status.md", "legacy-repository-results-status.md")
        })
        {
            var source = Path.Combine(RepoPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(source)) continue;

            var dirty = await ProjectGitAsync(
                ["status", "--porcelain=v1", "--", relativePath], RepoPath, ct);
            var changedInHistory = false;
            if (!string.IsNullOrWhiteSpace(BaseSha))
            {
                var history = await ProjectGitAsync(
                    ["diff", "--name-only", BaseSha!, "HEAD", "--", relativePath], RepoPath, ct);
                changedInHistory = history.Success && !string.IsNullOrWhiteSpace(history.StdOut);
            }
            if (!changedInHistory && dirty.Success && string.IsNullOrWhiteSpace(dirty.StdOut)) continue;

            try
            {
                var results = Path.Combine(_options.WorkDir, "tasks", _safeTaskKey, "results");
                Directory.CreateDirectory(results);
                var content = await File.ReadAllBytesAsync(source, ct);
                const int reportLimit = 16 * 1024;
                byte[] preserved;
                if (content.Length <= reportLimit) preserved = content;
                else
                {
                    var firstEnd = reportLimit / 2;
                    while (firstEnd > 0 && (content[firstEnd] & 0xC0) == 0x80) firstEnd--;
                    var endStart = content.Length - reportLimit / 2;
                    while (endStart < content.Length && (content[endStart] & 0xC0) == 0x80) endStart++;
                    preserved = [.. content[..firstEnd], .. content[endStart..]];
                }
                await File.WriteAllBytesAsync(Path.Combine(results, artifactName), preserved, ct);
                _log($"legacy-repository-report-preserved task={_safeTaskKey} artifact=results/{artifactName}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new IOException(
                    $"Could not preserve legacy repository report '{relativePath}' for task '{_safeTaskKey}'.",
                    ex);
            }
        }
    }

    private bool UsesLegacyRepositoryReports()
        => File.Exists(Path.Combine(RepoPath, ".agent-studio", "legacy-status-reports"))
            && WorktreeCleanupMarker.Read(WorktreeLeasePath) is not { Secured: true };

    private async Task RestoreLegacyRepositoryReportsAsync(CancellationToken ct)
    {
        foreach (var relativePath in new[] { "status.md", "results/status.md" })
        {
            var tracked = (await Git(["ls-files", "--cached", "--", relativePath], RepoPath, ct))
                .StdOut.Trim();
            if (string.IsNullOrEmpty(tracked))
            {
                var path = Path.Combine(RepoPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(path)) File.Delete(path);
            }
            else
            {
                await Git(["restore", "--source=HEAD", "--staged", "--worktree", "--", relativePath],
                    RepoPath, ct);
            }
        }
    }

    private async Task<WorktreeTeardownResult> SecureAsync(
        string outcome,
        string? sourceRunAttemptId,
        bool immutableRefRequired,
        bool quarantine,
        CancellationToken ct,
        Action<WorktreeTeardownResult>? beforeRemoval = null)
    {
        if (HasFencedGeneration
            && !string.IsNullOrWhiteSpace(sourceRunAttemptId)
            && !string.Equals(
                sourceRunAttemptId,
                _sourceRunAttemptId,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Workspace generation '{_sourceRunAttemptId}' cannot publish for " +
                $"run attempt '{sourceRunAttemptId}'.");
        }
        if (!Directory.Exists(RepoPath))
        {
            await TryGit(["worktree", "prune"], SharedRepoPath, ct);
            return WorktreeTeardownResult.NoResult;
        }

        // The platform owns staging and the merge commit. It must not turn
        // untouched conflict markers into an immutable successful delivery.
        var unresolved = (await Git(["diff", "--name-only", "--diff-filter=U", "-z"], RepoPath, ct))
            .StdOut.TrimEnd('\r', '\n').Split('\0', StringSplitOptions.RemoveEmptyEntries);
        foreach (var file in unresolved)
        {
            var path = Path.Combine(RepoPath, file);
            if (File.Exists(path) && File.ReadLines(path).Any(line =>
                    line.StartsWith("<<<<<<< ", StringComparison.Ordinal)
                    || line.StartsWith(">>>>>>> ", StringComparison.Ordinal)))
                throw new WorktreeSalvageException(RepoPath, _workBranch,
                    new InvalidOperationException($"Unresolved integration conflict in {file}; worktree retained."));
        }

        await PreserveWorkflowOwnerStepAsync(ct);
        var reportPathsEnabled = UsesLegacyRepositoryReports();
        if (reportPathsEnabled)
        {
            await CaptureLegacyRepositoryReportsAsync(ct);
            // Keep report edits out of the product commit, including staged edits.
            await Git(["reset", "-q", "HEAD", "--", "status.md", "results/status.md"], RepoPath, ct);
        }
        var statusArgs = new List<string> { "status", "--porcelain=v1", "--untracked-files=all", "--", "." };
        if (reportPathsEnabled)
            statusArgs.AddRange([":(exclude)status.md", ":(exclude)results/status.md"]);
        var status = (await Git(statusArgs, RepoPath, ct)).StdOut;
        var wasDirty = !string.IsNullOrWhiteSpace(status);
        _log($"worktree-salvage-status path={RepoPath} dirty={wasDirty} outcome={outcome}");

        if (wasDirty)
        {
            var addArgs = new List<string> { "add", "--all", "--", "." };
            if (reportPathsEnabled)
                addArgs.AddRange([":(exclude)status.md", ":(exclude)results/status.md"]);
            await Git(addArgs, RepoPath, ct);
            if (await ScanStagedDiffAsync(ct) is { } cause)
                throw new WorktreeSalvageException(RepoPath, _workBranch,
                    new InvalidOperationException(cause.Summary),
                    pushProtection: cause);
            await Git([
                "-c", "user.name=Agent Studio Runner",
                "-c", $"user.email={RunnerCommitEmail}",
                "commit", "-m", WithCommitCoAuthor(SalvageCommitMessage(outcome, sourceRunAttemptId))
            ], RepoPath, ct);
            _log($"worktree-salvage-commit-created path={RepoPath} outcome={outcome}");
        }

        // Durable handoff checks the entire worktree. Remove only the report
        // copies already preserved on the card, leaving all other edits intact.
        if (reportPathsEnabled)
            await RestoreLegacyRepositoryReportsAsync(ct);

        var head = (await Git(["rev-parse", "HEAD"], RepoPath, ct)).StdOut.Trim();
        _salvageLocalSha = head;
        var resolvedConflict = await IsCommittedConflictResolutionAsync(head, ct);
        var salvageBranch = quarantine
            ? QuarantineBranch(head, sourceRunAttemptId)
            : FencedSalvageBranch(head) ?? _workBranch;
        var changedDuringRun = _startedHead is not null
            && !string.Equals(_startedHead, head, StringComparison.OrdinalIgnoreCase);
        var hasWork = wasDirty || changedDuringRun || _startedFromSalvage;
        string? remoteHead = null;
        SalvageReconciliationResult? reconciliation = null;
        RemoteDeliveryProof? deliveryProof = null;

        // A checkout which is still exactly at its recorded start commit is
        // provably clean and needs no remote query. Crash debris has no start
        // marker, so inspect both reachability and the durable runner ref.
        if (hasWork || _startedHead is null)
        {
            try
            {
                var hasLocalOnlyCommits = await HasLocalOnlyCommitsAsync(ct);
                remoteHead = await RemoteBranchHeadAsync(salvageBranch, ct);
                hasWork = hasWork || hasLocalOnlyCommits || remoteHead is not null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log($"worktree-salvage-remote-check-failed branch={salvageBranch} path={RepoPath} error={OneLine(ex.Message)}");
                throw new WorktreeSalvageException(RepoPath, salvageBranch, ex);
            }
        }

        // A refused workflow delivery only secures remaining work. A clean
        // blocked attempt needs no remote ref.
        var skipDeliveryRef = WorkflowDeliveryBlocked && !immutableRefRequired;
        var mustPublishFence = hasWork || (HasFencedGeneration && !skipDeliveryRef) || quarantine;
        if (mustPublishFence)
        {
            try
            {
                // The salvage fence is the recovery contract. Publish and
                // verify it before the immutable result ref is attempted and
                // before any worktree removal can run. A later envelope failure
                // may therefore requeue with a durable branch reference.
                reconciliation = HasFencedGeneration || quarantine
                    ? await PublishImmutableSalvageAsync(
                        salvageBranch,
                        head,
                        remoteHead,
                        quarantine,
                        ct)
                    : await ReconcileSalvageAsync(head, remoteHead, ct);
                var verifiedBranch = reconciliation.RecoveryBranch ?? reconciliation.CanonicalBranch;
                var verifiedCommit = reconciliation.RecoveryCommitSha ?? reconciliation.CanonicalCommitSha;
                deliveryProof = new RemoteDeliveryProof(
                    RegisteredRepositoryUrl(),
                    $"refs/heads/{verifiedBranch}",
                    verifiedCommit);
                _salvageRemoteSha = verifiedCommit;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log($"worktree-salvage-push-failed branch={salvageBranch} path={RepoPath} error={OneLine(ex.Message)}");
                throw ex as WorktreeSalvageException
                    ?? new WorktreeSalvageException(RepoPath, salvageBranch, ex, head, remoteHead);
            }
        }

        string? immutableResultRef = null;
        string? immutableResultFailure = null;
        if (!quarantine && !skipDeliveryRef && !string.IsNullOrWhiteSpace(sourceRunAttemptId))
        {
            var candidateRef = _fencingToken.HasValue
                ? FencedGitRefs.ImmutableResult(
                    sourceRunAttemptId,
                    _fencingToken.Value,
                    head)
                : $"refs/heads/agent-studio/results/{SafeSegment(sourceRunAttemptId)}/{head.ToLowerInvariant()}";
            try
            {
                await PushImmutableResultAndVerifyAsync(candidateRef, head,
                    string.Equals(deliveryProof?.CommitSha, head, StringComparison.OrdinalIgnoreCase), ct);
                immutableResultRef = candidateRef;
                _salvageRemoteSha = head;
                deliveryProof = new RemoteDeliveryProof(
                    RegisteredRepositoryUrl(),
                    candidateRef,
                    head);
            }
            catch (Exception ex) when (
                ex is RepositoryPushFailedException { Retryable: true } or ResultPushReceiptPersistenceException
                || (!immutableRefRequired && ex is RepositoryRefLookupException))
            {
                throw new WorktreeSalvageException(RepoPath, ToBranchName(candidateRef), ex, head);
            }
            catch (Exception ex) when (!immutableRefRequired && ex is not (OperationCanceledException or RunnerGitTimeoutException))
            {
                // On the legacy completion path the immutable ref is best-effort
                // evidence. Without it the request carries no result envelope,
                // so the server records delivery-failed and requeues once before
                // escalating. The already verified salvage fence remains the
                // delivery proof and recovery source.
                _log($"immutable-result-ref-push-failed ref={candidateRef} path={RepoPath} error={OneLine(ex.Message)}; completing without result envelope");
                immutableResultFailure = OneLine(ex.Message);
            }
        }
        var result = reconciliation is not null
            ? new WorktreeTeardownResult(hasWork, salvageBranch,
                reconciliation?.AuthoritativeBaseSha ?? head,
                BuildBranchUrl(_gitRemote!, salvageBranch),
                ResultSha: head,
                Reconciliation: reconciliation,
                ImmutableResultRef: immutableResultRef,
                DeliveryProof: deliveryProof,
                ResultRefFailure: immutableResultFailure,
                IntegrationConflictResolved: resolvedConflict && deliveryProof?.CommitSha == head)
            : new WorktreeTeardownResult(
                false,
                null,
                null,
                null,
                ResultSha: head,
                ImmutableResultRef: immutableResultRef,
                DeliveryProof: deliveryProof,
                ResultRefFailure: immutableResultFailure);
        beforeRemoval?.Invoke(result with { Reconciliation = _pickupReconciliation ?? result.Reconciliation });
        return result;
    }

    // The pattern the server's RemoteCommitAttributionGuard scans commit
    // subjects with. A card title often names related cards ("Follow-up:
    // review findings in AGT-...", "CP-9 · ..."), and a foreign key in the
    // subject rejected the whole delivery range (AGT-3717).
    [GeneratedRegex(@"\b[A-Z][A-Z0-9]{1,15}-\d+\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex TaskKeyPattern();

    [GeneratedRegex(@"\(\s*\)|\[\s*\]")]
    private static partial Regex EmptyBracketPattern();

    private static readonly char[] SubjectEdgeSeparators =
        [' ', '\u00b7', ':', '-', '\u2013', '\u2014', ',', ';', '/', '|'];

    private const string RunnerCommitEmail = "runner@agent-studio.invalid";

    /// <summary>
    /// AGT-4784: the project's human co-author as one trailer on every commit
    /// this workspace writes. A claim from an older server carries none.
    /// </summary>
    internal string WithCommitCoAuthor(string message)
        => CommitCoAuthor.Apply(_commitCoAuthor, message, RunnerCommitEmail);

    internal string SalvageCommitMessage(string outcome, string? sourceRunAttemptId)
    {
        var fallback = $"salvaged work (outcome {outcome})";
        var title = string.IsNullOrWhiteSpace(_taskTitle)
            ? null
            : string.Join(' ', _taskTitle.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var subjectTitle = title is null ? fallback : WithoutTaskKeys(title);
        if (subjectTitle.Length == 0) subjectTitle = fallback;
        var subject = $"{_taskKey}: {subjectTitle}";
        if (subject.Length > 72)
        {
            var boundary = subject.LastIndexOf(' ', 72);
            if (boundary <= _taskKey.Length + 1)
                boundary = subject.IndexOf(' ', 73);
            if (boundary > _taskKey.Length + 1)
                subject = subject[..boundary].TrimEnd(SubjectEdgeSeparators);
        }
        var runId = sourceRunAttemptId ?? _sourceRunAttemptId ?? "unknown";
        // The full title stays in the body, where the guard does not look.
        var titleLine = title is null ? "" : $"Card: {title}\n\n";
        return $"{subject}\n\n{titleLine}Runner committed changes the agent left uncommitted (outcome {outcome}).\n\n" +
            $"Agent-Studio-Task: {_taskKey}\n" +
            $"Agent-Studio-Run: {runId}\n" +
            "Agent-Studio-Salvage: teardown\n" +
            $"Agent-Studio-Outcome: {outcome}";
    }

    internal static string WithoutTaskKeys(string title)
    {
        var stripped = EmptyBracketPattern().Replace(TaskKeyPattern().Replace(title, ""), "");
        return string.Join(' ', stripped.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Replace(" ,", ",", StringComparison.Ordinal)
            .Trim(SubjectEdgeSeparators);
    }

    private async Task<SalvageReconciliationResult> PublishImmutableSalvageAsync(
        string targetBranch,
        string localHead,
        string? remoteHead,
        bool quarantine,
        CancellationToken ct)
    {
        if (remoteHead is null)
        {
            await PushAndVerifyAsync(targetBranch, localHead, ct, immutable: true);
        }
        else
        {
            await RecordVerifiedPushAsync($"refs/heads/{targetBranch}", localHead, remoteHead, ct);
            if (!string.Equals(remoteHead, localHead, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Immutable salvage ref 'refs/heads/{targetBranch}' already resolves to " +
                    $"'{remoteHead}', expected '{localHead}'.");
        }

        var kind = quarantine ? "quarantined" : "generation-scoped";
        var result = new SalvageReconciliationResult(
            kind,
            targetBranch,
            localHead,
            localHead,
            null,
            null,
            targetBranch,
            localHead);
        _log(
            $"worktree-salvage-reconciled kind={kind} " +
            $"canonicalRef=refs/heads/{targetBranch} canonicalSha={localHead} " +
            $"localSha={localHead} recoveryRef=none recoverySha=none " +
            $"authoritativeBaseRef=refs/heads/{targetBranch} authoritativeBaseSha={localHead}");
        return result;
    }

    private async Task RemoveSecuredWorktreeAsync(bool securedWork, RunnerGitDeadlines deadlines, CancellationToken ct)
    {
        await SecuredWorktreeRemoval.RunAsync(SharedRepoPath, RepoPath, _workBranch, deadlines, _log, ct);
        DeleteWorktreeLease();
        _log($"worktree-teardown-completed path={RepoPath} secured={securedWork} branch={(securedWork ? _workBranch : "none")}");
    }

    /// <summary>
    /// Keeps the shared project checkout on the integration branch and advances
    /// it only by fast-forward. Local changes or divergence fail closed. Task
    /// worktrees are always cut from fetched immutable commits and never run in
    /// this stable checkout.
    /// </summary>
    private async Task UpdateStableCheckoutAsync(string branch, CancellationToken ct)
    {
        var status = await Git(["status", "--porcelain=v1", "--untracked-files=all"], SharedRepoPath, ct);
        if (!string.IsNullOrWhiteSpace(status.StdOut))
            throw new InvalidOperationException(
                $"Stable checkout '{SharedRepoPath}' has local changes and cannot be updated.");
        var local = await ProjectGitAsync(
            ["show-ref", "--verify", "--quiet", $"refs/heads/{branch}"], SharedRepoPath, ct);
        if (local.Success)
            await Git(["checkout", branch], SharedRepoPath, ct);
        else
            await Git(["checkout", "-b", branch, $"origin/{branch}"], SharedRepoPath, ct);
        await Git(["merge", "--ff-only", $"origin/{branch}"], SharedRepoPath, ct);
        var head = (await Git(["rev-parse", "HEAD"], SharedRepoPath, ct)).StdOut.Trim();
        _log($"stable-checkout-ready project={_projectId ?? "legacy"} branch={branch} sha={head} path={SharedRepoPath}");
    }

    private void WriteWorktreeLease(string subjectSha)
    {
        var directory = Path.GetDirectoryName(WorktreeLeasePath)!;
        Directory.CreateDirectory(directory);
        var temporary = WorktreeLeasePath + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temporary, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            projectId = _projectId,
            taskKey = _safeTaskKey,
            runAttemptId = _sourceRunAttemptId,
            fencingToken = _fencingToken,
            subjectSha,
            worktreePath = RepoPath,
            acquiredAtUtc = DateTimeOffset.UtcNow,
            owner = _options.RunnerId,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        File.Move(temporary, WorktreeLeasePath, overwrite: true);
        _log($"worktree-lease-acquired task={_safeTaskKey} path={RepoPath} lease={WorktreeLeasePath}");
    }

    private void DeleteWorktreeLease()
    {
        try
        {
            SecuredWorktreeRemoval.DeleteRecords(WorktreeLeasePath);
            _log($"worktree-lease-released task={_safeTaskKey} lease={WorktreeLeasePath}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"worktree-lease-release-failed task={_safeTaskKey} lease={WorktreeLeasePath} error={OneLine(ex.Message)}");
        }
    }

    private async Task<SalvageReconciliationResult> ReconcileSalvageAsync(
        string localHead, string? observedRemoteHead, CancellationToken ct)
    {
        Exception? lastError = null;
        var remoteHead = observedRemoteHead;
        for (var attempt = 1; attempt <= MaxSalvagePublishAttempts; attempt++)
        {
            try
            {
                remoteHead = await FetchRemoteBranchHeadAsync(_workBranch, ct);
                if (remoteHead is null)
                {
                    await PushAndVerifyAsync(_workBranch, localHead, ct);
                    return Reconciliation("local-ahead", localHead, localHead);
                }

                if (string.Equals(remoteHead, localHead, StringComparison.OrdinalIgnoreCase))
                    return Reconciliation("equal", remoteHead, localHead);

                if (await IsAncestorAsync(remoteHead, localHead, ct))
                {
                    await PushAndVerifyAsync(_workBranch, localHead, ct);
                    return Reconciliation("local-ahead", localHead, localHead);
                }

                if (await IsAncestorAsync(localHead, remoteHead, ct))
                    return Reconciliation("remote-ahead", remoteHead, localHead);

                var recoveryBranch = RecoveryBranch(localHead, remoteHead);
                await PushAndVerifyAsync(recoveryBranch, localHead, ct, immutable: true);
                var result = new SalvageReconciliationResult(
                    "divergent", _workBranch, remoteHead, localHead,
                    recoveryBranch, localHead, _workBranch, remoteHead);
                _log($"worktree-salvage-reconciled kind=divergent canonicalRef=refs/heads/{_workBranch} canonicalSha={remoteHead} localSha={localHead} recoveryRef=refs/heads/{recoveryBranch} recoverySha={localHead} authoritativeBaseRef=refs/heads/{_workBranch} authoritativeBaseSha={remoteHead}");
                return result;
            }
            catch (Exception ex) when (ex is RepositoryPushFailedException or RunnerGitTimeoutException or ResultPushReceiptPersistenceException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
                _log($"worktree-salvage-publish-retry branch={_workBranch} localSha={localHead} remoteSha={remoteHead ?? "missing"} attempt={attempt}/{MaxSalvagePublishAttempts} error={OneLine(ex.Message)}");
            }
        }

        throw new WorktreeSalvageException(
            RepoPath, _workBranch,
            lastError ?? new InvalidOperationException("Salvage reconciliation exhausted its retry budget."),
            localHead, remoteHead);

        SalvageReconciliationResult Reconciliation(string kind, string canonicalHead, string retainedLocalHead)
        {
            var result = new SalvageReconciliationResult(
                kind, _workBranch, canonicalHead, retainedLocalHead,
                null, null, _workBranch, canonicalHead);
            _log($"worktree-salvage-reconciled kind={kind} canonicalRef=refs/heads/{_workBranch} canonicalSha={canonicalHead} localSha={retainedLocalHead} recoveryRef=none recoverySha=none authoritativeBaseRef=refs/heads/{_workBranch} authoritativeBaseSha={canonicalHead}");
            return result;
        }
    }

    private async Task PushAndVerifyAsync(
        string branch, string expectedHead, CancellationToken ct, bool immutable = false)
    {
        if (!IsAllowedSalvageTarget(branch, expectedHead))
        {
            throw new InvalidOperationException(
                $"Refusing salvage push to non-card branch '{branch}'. " +
                "Allowed targets are the exact fenced salvage or quarantine ref, " +
                $"or legacy '{_workBranch}' collision refs.");
        }
        _log($"worktree-salvage-push-started branch={branch} sha={ShortSha(expectedHead)} path={RepoPath}");
        await PushRefAndVerifyAsync($"refs/heads/{branch}", expectedHead,
            ResultPushCustody.LocalWorktreeRetained, immutable, ct);
        _log($"worktree-salvage-push-completed branch={branch} sha={ShortSha(expectedHead)} path={RepoPath}");
    }

    private bool IsAllowedSalvageTarget(string targetBranch, string expectedHead)
    {
        if (!HasFencedGeneration
            && IsCardScopedSalvageTarget(_workBranch, targetBranch))
            return true;
        var expectedFenced = FencedSalvageBranch(expectedHead);
        if (expectedFenced is not null
            && string.Equals(targetBranch, expectedFenced, StringComparison.Ordinal))
            return true;
        return string.Equals(
            targetBranch,
            QuarantineBranch(expectedHead, _sourceRunAttemptId),
            StringComparison.Ordinal)
            || string.Equals(
                targetBranch,
                QuarantineBranch(expectedHead, sourceRunAttemptId: null),
                StringComparison.Ordinal);
    }

    internal static bool IsCardScopedSalvageTarget(string cardBranch, string targetBranch)
    {
        var segments = cardBranch.Split('/');
        if (segments.Length != 3
            || !string.Equals(segments[0], "runner", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(segments[1])
            || string.IsNullOrWhiteSpace(segments[2]))
            return false;

        return string.Equals(targetBranch, cardBranch, StringComparison.Ordinal)
            || targetBranch.StartsWith(cardBranch + "-collision-", StringComparison.Ordinal);
    }

    private async Task PushImmutableResultAndVerifyAsync(
        string immutableRef,
        string expectedHead,
        bool salvageVerified,
        CancellationToken ct)
    {
        _log($"result-transfer-started ref={immutableRef} sha={expectedHead} path={RepoPath}");
        var published = await RemoteRefHeadAsync(immutableRef, ct);
        if (published is null)
        {
            var custody = salvageVerified
                ? ResultPushCustody.RemoteSalvageVerified : ResultPushCustody.LocalWorktreeRetained;
            await PushRefAndVerifyAsync(immutableRef, expectedHead, custody, immutable: true, ct);
        }
        else
        {
            await RecordVerifiedPushAsync(immutableRef, expectedHead, published, ct);
            if (!string.Equals(published, expectedHead, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Immutable result ref '{immutableRef}' resolved to '{published}', expected '{expectedHead}'.");
        }
        _log($"result-transfer-completed ref={immutableRef} sha={expectedHead} path={RepoPath}");
    }

    /// <summary>
    /// Retry a refused push on the same refspec while the caller
    /// retains the worktree and its lease heartbeat remains active.
    /// </summary>
    private async Task PushRefAndVerifyAsync(
        string remoteRef, string expectedHead, ResultPushCustody custody, bool immutable, CancellationToken ct)
    {
        var refspec = $"{expectedHead}:{remoteRef}";
        var pushRemote = _gitPushRemote ?? RegisteredRepositoryUrl();
        IReadOnlyList<string> args = ["push", _options.EnrolledRepositoryIdentity ? TransportUrl(pushRemote) : "origin", refspec];
        // Store progress in worktree metadata so both durable recovery and
        // compatibility finalization can resume it without touching the checkout.
        string? checkpoint = null;
        PushFailureCheckpoint? failure = null;
        if (HasFencedGeneration)
        {
            var gitDir = (await Git(["rev-parse", "--absolute-git-dir"], RepoPath, ct)).StdOut.Trim();
            var key = WireDigest.Hash($"{ResultPushReceipt.RepositoryKey(pushRemote)}\n{refspec}");
            checkpoint = Path.Combine(gitDir, $"agent-studio-push-{key}.json");
            try
            {
                failure = JsonSerializer.Deserialize<PushFailureCheckpoint>(
                    await File.ReadAllTextAsync(checkpoint, ct))
                    ?? throw new InvalidDataException("Push retry checkpoint is empty.");
                if (failure.Attempts < 1 || failure.Attempts > RepositoryPushRecoveryPolicy.Delays.Count + 1)
                    throw new InvalidDataException("Push retry checkpoint has an invalid attempt count.");
            }
            catch (FileNotFoundException)
            {
                // Older worktrees have no checkpoint until their first refusal.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                throw new RepositoryPushFailedException(
                    $"Could not read the push retry checkpoint for {remoteRef}.",
                    retryable: true, remoteOutcomeKnown: false, ex);
            }
        }

        for (var attempt = failure?.Attempts ?? 1; ; attempt++)
        {
            if (failure is null)
            {
                var result = await ProjectGitAsync(args, RepoPath, ct);
                if (result.Success)
                {
                    RequireExpectedHead(await ReadPublishedRefAsync(remoteRef, expectedHead, ct));
                    return;
                }

                var output = GitOutput(result);
                failure = new PushFailureCheckpoint(attempt, result.ExitCode, RedactGitOutput(output),
                    RepositoryPushRecoveryPolicy.Refusal(output));
                var delaySeconds = RepositoryPushRecoveryPolicy.NextDelay(failure.Retryable, attempt - 1)?.TotalSeconds ?? 0;
                var eventLine = $"worktree-push-refused task={_safeTaskKey} refspec={refspec} attempt={attempt} " +
                    $"exitCode={failure.ExitCode} delaySeconds={delaySeconds} error={OneLine(failure.Message)}";
                _log(eventLine);
                if (checkpoint is not null && failure.Retryable)
                {
                    try
                    {
                        DurableRunOutbox.WriteAtomic(checkpoint, JsonSerializer.Serialize(failure));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new RepositoryPushFailedException(
                            $"Could not save the push retry checkpoint for {remoteRef}.",
                            retryable: true, remoteOutcomeKnown: false, ex);
                    }
                }
                PushRefusalRecorded?.Invoke("[runner] " + eventLine);
            }

            var delay = RepositoryPushRecoveryPolicy.NextDelay(failure.Retryable, attempt - 1);
            if (delay is { } wait)
                await PushRecovery.DelayAsync(wait, ct);

            string? remoteHead = null;
            string? proofFailure;
            for (var proofRetry = 0; ; proofRetry++)
            {
                try
                {
                    remoteHead = await ReadRemoteRefAsync(pushRemote, remoteRef, ct);
                    proofFailure = null;
                    break;
                }
                catch (RepositoryRefLookupException ex)
                {
                    proofFailure = OneLine(ex.Message);
                    _log($"worktree-push-proof-unavailable ref={remoteRef} error={proofFailure}");
                    // Ref lookups have their own budget. Keep the push count
                    // tied to actual writes, even during a read outage.
                    if (RepositoryPushRecoveryPolicy.NextDelay(failure.Retryable, proofRetry) is not { } proofWait)
                        break;
                    await PushRecovery.DelayAsync(proofWait, ct);
                }
            }
            if (string.Equals(remoteHead, expectedHead, StringComparison.OrdinalIgnoreCase))
            {
                await RecordResultPushAsync(pushRemote, remoteRef, expectedHead, ResultPushCustody.IntendedRefVerified);
                if (HasDistinctPushRemote)
                    RequireExpectedHead(await RemoteRefHeadAsync(remoteRef, ct));
                _log($"worktree-push-ref-confirmed ref={remoteRef} sha={expectedHead} attempt={attempt}");
                return;
            }

            var conflict = immutable && remoteHead is not null;
            if (delay is null || conflict || proofFailure is not null)
            {
                if (!failure.Retryable || proofFailure is null)
                {
                    var refusal = conflict ? ResultPushRefusal.RefConflict : failure.Refusal;
                    await RecordResultPushAsync(pushRemote, remoteRef, expectedHead, custody, refusal,
                        failure.ExitCode, attempt - 1);
                }
                var detail = conflict ? $" Immutable ref resolves to {remoteHead}, expected {expectedHead}." : "";
                if (proofFailure is not null) detail += $" Remote ref check failed: {proofFailure}";
                throw new RepositoryPushFailedException(
                    $"git {string.Join(' ', args)} failed after {attempt} push attempt{(attempt == 1 ? "" : "s")} " +
                    $"(exit {failure.ExitCode}).{detail}{Environment.NewLine}{failure.Message}",
                    failure.Retryable,
                    remoteOutcomeKnown: proofFailure is null);
            }
            failure = null;
        }

        void RequireExpectedHead(string? published)
        {
            if (!string.Equals(published, expectedHead, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Registered project repository ref '{remoteRef}' resolved to " +
                    $"'{published ?? "missing"}' after push, expected '{expectedHead}'.");
        }
    }

    private sealed record PushFailureCheckpoint(
        int Attempts, int ExitCode, string Message, ResultPushRefusal Refusal)
    {
        public bool Retryable => Refusal == ResultPushRefusal.TransientRetriesExhausted;
    }

    private async Task<string?> ReadPublishedRefAsync(string targetRef, string head, CancellationToken ct)
    {
        string? registeredHead = null;
        try
        {
            registeredHead = await RemoteRefHeadAsync(targetRef, ct);
            return registeredHead;
        }
        finally
        {
            if (!ct.IsCancellationRequested)
                await RecordVerifiedPushAsync(targetRef, head, registeredHead, ct);
        }
    }

    private async Task RecordVerifiedPushAsync(
        string targetRef, string head, string? registeredHead, CancellationToken ct)
    {
        if (ResultPushRecorded is null || _sourceRunAttemptId is null || _gitPushRemote is null)
            return;

        var published = registeredHead;
        if (HasDistinctPushRemote)
        {
            // The registered repository still determines delivery custody. Only
            // evidence from the affected push remote can resolve its refusal.
            var result = await ProjectGitAsync(["ls-remote", "--refs", TransportUrl(_gitPushRemote), targetRef],
                SharedRepoPath, ct);
            if (!result.Success)
            {
                _log($"result-push-verification-deferred ref={targetRef} exitCode={result.ExitCode}");
                return;
            }
            published = ExactRemoteRefHead(result.StdOut, targetRef);
        }

        if (string.Equals(published, head, StringComparison.OrdinalIgnoreCase))
            await RecordResultPushAsync(_gitPushRemote, targetRef, head, ResultPushCustody.IntendedRefVerified);
    }

    private bool HasDistinctPushRemote =>
        ResultPushReceipt.RepositoryKey(_gitPushRemote) != ResultPushReceipt.RepositoryKey(_gitRemote);

    private async Task RecordResultPushAsync(
        string? remoteUrl, string targetRef, string head, ResultPushCustody custody,
        ResultPushRefusal? refusal = null, int? exitCode = null, int retries = 0)
    {
        if (ResultPushRecorded is not { } record || _sourceRunAttemptId is not { } attemptId
            || ResultPushReceipt.RepositoryKey(_gitRemote) is not { } repository
            || ResultPushReceipt.RepositoryKey(remoteUrl) is not { } remote)
            return;

        var receipt = new ResultPushReceipt(attemptId, repository, remote, targetRef, head.ToLowerInvariant(),
            DateTime.UtcNow, custody, refusal, exitCode, retries);
        try
        {
            await record(receipt);
        }
        catch (ResultPushReceiptPersistenceException ex)
        {
            HasUnretainedResultPushReceipt = true;
            _log($"result-push-receipt-unretained attempt={attemptId} ref={targetRef} sha={ex.Receipt.LocalSha} " +
                $"repository={repository} remote={remote} refusal={refusal} custody={custody} error={OneLine(ex.InnerException!.Message)}");
            throw;
        }
        catch (Exception ex)
        {
            _log($"result-push-receipt-report-failed attempt={attemptId} ref={targetRef} error={OneLine(ex.Message)}");
        }
    }

    private async Task<bool> IsAncestorAsync(string ancestor, string descendant, CancellationToken ct)
    {
        var result = await ProjectGitAsync(["merge-base", "--is-ancestor", ancestor, descendant], RepoPath, ct);
        if (result.ExitCode == 0) return true;
        if (result.ExitCode == 1) return false;
        throw new InvalidOperationException(
            $"git merge-base --is-ancestor {ancestor} {descendant} failed ({result.ExitCode}): {result.StdErr.Trim()}");
    }

    private string RecoveryBranch(string localHead, string remoteHead)
        => $"{_workBranch}-collision-{localHead}-{remoteHead}";

    private bool HasFencedGeneration
        => _sourceRunAttemptId is not null && _fencingToken.HasValue;

    private string? FencedSalvageBranch(string head)
        => !HasFencedGeneration
            ? null
            : $"agent-studio/salvage/{SafeSegment(_options.RunnerId)}/{_safeTaskKey}/" +
              $"{SafeSegment(_sourceRunAttemptId!)}/fence-{_fencingToken!.Value}/" +
              head.ToLowerInvariant();

    private string QuarantineBranch(string head, string? sourceRunAttemptId)
    {
        var attempt = string.IsNullOrWhiteSpace(sourceRunAttemptId)
            ? "unknown-generation"
            : SafeSegment(sourceRunAttemptId);
        var fence = _fencingToken.HasValue
            && string.Equals(sourceRunAttemptId, _sourceRunAttemptId, StringComparison.Ordinal)
                ? $"fence-{_fencingToken.Value}"
                : "fence-unknown";
        return $"agent-studio/quarantine/{SafeSegment(_options.RunnerId)}/{_safeTaskKey}/" +
               $"{attempt}/{fence}/{head.ToLowerInvariant()}";
    }

    private async Task<bool> HasLocalOnlyCommitsAsync(CancellationToken ct)
    {
        var result = await Git(["rev-list", "--count", "HEAD", "--not", "--remotes=origin"], RepoPath, ct);
        return int.TryParse(result.StdOut.Trim(), out var count) && count > 0;
    }

    private Task<string?> RemoteBranchHeadAsync(string branch, CancellationToken ct) =>
        RemoteRefHeadAsync($"refs/heads/{branch}", ct);

    private Task<string?> RemoteRefHeadAsync(string targetRef, CancellationToken ct) =>
        ReadRemoteRefAsync(RegisteredRepositoryUrl(), targetRef, ct);

    private async Task<string?> ReadRemoteRefAsync(string remote, string targetRef, CancellationToken ct)
    {
        var result = await ProjectGitAsync(
            ["ls-remote", "--refs", TransportUrl(remote), targetRef],
            SharedRepoPath, ct);
        if (!result.Success)
            throw new RepositoryRefLookupException(
                $"git ls-remote against the registered project repository for {targetRef} " +
                $"failed ({result.ExitCode}): {RedactGitOutput(GitOutput(result))}");
        return ExactRemoteRefHead(result.StdOut, targetRef);
    }

    private static string? ExactRemoteRefHead(string output, string targetRef)
    {
        var suffix = $"\t{targetRef}";
        foreach (var line in output.Split('\n'))
        {
            var entry = line.TrimEnd('\r');
            if (entry.EndsWith(suffix, StringComparison.Ordinal))
                return entry[..^suffix.Length];
        }
        return null;
    }

    private static string GitOutput(ProcessResult result)
        => $"{result.StdErr.TrimEnd()}\n{result.StdOut.TrimEnd()}".Trim();

    [GeneratedRegex(@"(?i)\b(https?://)[^\s/@'""<>]+@", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex HttpRemoteUserInfo();

    internal static string RedactGitOutput(string output)
        => CredentialRedactor.Redact(HttpRemoteUserInfo().Replace(output, "$1[REDACTED]@"));

    private async Task<string?> FetchRemoteBranchHeadAsync(string branch, CancellationToken ct)
    {
        var remoteHead = await RemoteBranchHeadAsync(branch, ct);
        if (remoteHead is null) return null;
        await Git(["fetch", "origin", $"refs/heads/{branch}"], SharedRepoPath, ct);
        var fetched = (await Git(["rev-parse", "FETCH_HEAD"], SharedRepoPath, ct)).StdOut.Trim();
        if (!string.Equals(fetched, remoteHead, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"origin/{branch} changed while fetching: observed '{remoteHead}', fetched '{fetched}'.");
        return fetched;
    }

    private async Task<bool> BranchExistsOnOrigin(string branch, CancellationToken ct)
    {
        var result = await ProjectGitAsync(
            ["ls-remote", "--heads", TransportUrl(RegisteredRepositoryUrl()), branch],
            SharedRepoPath, ct);
        return result.Success && result.StdOut.Contains($"refs/heads/{branch}", StringComparison.Ordinal);
    }

    private string RegisteredRepositoryUrl()
        => _gitRemote
           ?? throw new InvalidOperationException(
               "Cannot verify delivery because the project registration has no repository URL.");

    private string TransportUrl(string url)
        => RepositoryCredentialRouting.RepositoryUrl(url, _options.EnrolledRepositoryIdentity);

    private async Task<string?> OriginDefaultBranch(CancellationToken ct)
    {
        var result = await ProjectGitAsync(
            ["symbolic-ref", "--quiet", "--short", "refs/remotes/origin/HEAD"],
            workingDirectory: SharedRepoPath, ct: ct);
        if (!result.Success) return null;
        const string prefix = "origin/";
        var branch = result.StdOut.Trim();
        return branch.StartsWith(prefix, StringComparison.Ordinal) ? branch[prefix.Length..] : null;
    }

    private Task<ProcessResult> ProjectGitAsync(IReadOnlyList<string> args,
        string workingDirectory, CancellationToken ct, Action<string>? onStdOut = null)
    {
        IReadOnlyList<string> selected = args;
        IReadOnlyDictionary<string, string?>? environment = null;
        if (_isProjectClone && _gitRemote is not null && !_options.EnrolledRepositoryIdentity)
            (selected, environment) = RunnerFirstRunGitCredentials.ForProjectGit(
                _options.StateDir, _gitRemote, selected);
        if (args.Count > 0 && args[0] == "fetch")
            selected = ["-c", "fetch.writeCommitGraph=false", "-c", "maintenance.auto=false", .. selected];
        return GitDeadlines.RunAsync(args, workingDirectory, ct, selected, environment, onStdOut,
            repository: SharedRepoPath);
    }

    private async Task<ProcessResult> Git(IReadOnlyList<string> args, string workingDirectory, CancellationToken ct)
    {
        if (args.Count > 0 && args[0] == "fetch")
            await GitDeadlines.EnsureWritableAsync(SharedRepoPath, _log, ct);
        var result = await ProjectGitAsync(args, workingDirectory, ct);
        if (!result.Success)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StdErr.Trim()}");
        return result;
    }

    private async Task TryGit(IReadOnlyList<string> args, string workingDirectory, CancellationToken ct)
    {
        if (!Directory.Exists(workingDirectory)) return;
        await ProjectGitAsync(args, workingDirectory, ct);
    }

    private static string? BuildBranchUrl(string remote, string branch)
    {
        var value = remote.Trim();
        if (value.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
            value = "https://github.com/" + value["git@github.com:".Length..];
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
            return null;
        value = value.TrimEnd('/');
        if (value.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            value = value[..^4];
        return value + "/tree/" + branch;
    }

    private static string ShortSha(string sha) => sha.Length > 8 ? sha[..8] : sha;
    private static string OneLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    internal static string SafeSegment(string value)
    {
        var chars = value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray();
        var safe = new string(chars).Trim('-', '.');
        return safe.Length == 0 ? "task" : safe;
    }

    internal static string CachePathForProject(string workDir, string? projectId)
        => string.IsNullOrWhiteSpace(projectId)
            ? workDir
            : Path.Combine(workDir, SafeSegment(projectId));

    internal static async Task<SemaphoreSlim> EnterRepositoryAsync(
        string repository, RunnerGitDeadlines deadlines, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await EnterGitDirectoryAsync(SharedGitDirectory(repository), deadlines, ct);
    }

    internal static async Task<SemaphoreSlim> EnterGitDirectoryAsync(
        string gitDirectory, RunnerGitDeadlines deadlines, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var gate = RepositoryGates.GetOrAdd(gitDirectory, _ => new SemaphoreSlim(1, 1));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(deadlines.Local);
        try
        {
            await gate.WaitAsync(deadline.Token);
            try
            {
                await WaitForGitTerminationAsync(gitDirectory, deadline.Token);
                return gate;
            }
            catch
            {
                gate.Release();
                throw;
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new RunnerGitTimeoutException(RunnerGitOperation.Local, "repository gate", deadlines.Local, ex);
        }
    }

    internal static Task WaitForGitTerminationAsync(string gitDirectory, CancellationToken ct)
        => PendingGitTerminations.TryGetValue(gitDirectory, out var stopped)
            ? stopped.WaitAsync(ct)
            : Task.CompletedTask;

    internal static void RecordPendingGitTermination(string gitDirectory, Task stopped)
    {
        var pending = PendingGitTerminations.AddOrUpdate(gitDirectory, stopped,
            (_, existing) => Task.WhenAll(existing, stopped));
        _ = ClearAfterGitTerminationAsync(gitDirectory, pending);
    }

    private static async Task ClearAfterGitTerminationAsync(string gitDirectory, Task stopped)
    {
        try
        {
            await stopped;
            PendingGitTerminations.TryRemove(new KeyValuePair<string, Task>(gitDirectory, stopped));
        }
        catch
        {
            // Exit could not be confirmed. Keep the repository fenced.
        }
    }

    internal static string SharedGitDirectory(string repository)
    {
        var git = Path.Combine(ResolveDirectory(new DirectoryInfo(repository)), ".git");
        if (File.Exists(git) && !Directory.Exists(git))
        {
            const string prefix = "gitdir: ";
            var pointer = File.ReadAllText(git).TrimEnd();
            if (pointer.StartsWith(prefix, StringComparison.Ordinal))
                git = Path.GetFullPath(pointer[prefix.Length..], Path.GetDirectoryName(git)!);
        }
        git = ResolveDirectory(new DirectoryInfo(git));
        var common = Path.Combine(git, "commondir");
        if (File.Exists(common))
            git = Path.GetFullPath(File.ReadAllText(common).TrimEnd(), git);
        return ResolveDirectory(new DirectoryInfo(git));
    }

    internal static string ResolveDirectory(DirectoryInfo directory)
    {
        if (directory.Parent is not { } parent) return directory.FullName;
        var candidate = new DirectoryInfo(Path.Combine(ResolveDirectory(parent), directory.Name));
        return candidate.LinkTarget is null
            ? candidate.FullName
            : ResolveDirectory((DirectoryInfo)candidate.ResolveLinkTarget(returnFinalTarget: true)!);
    }
}

public sealed record ProjectDeliveryPreflightResult(
    bool Succeeded,
    string FetchUrl,
    string PushUrl,
    string Detail)
{
    public RunnerGitOperation? TimedOutOperation { get; init; }
}

public enum RunnerGitOperation { Network, Local, Cleanup }

public sealed class RunnerGitTimeoutException(
    RunnerGitOperation operation, string command, TimeSpan budget, Exception? inner = null)
    : TimeoutException($"runner-git-timeout: {operation} operation '{command}' exceeded {budget}.", inner)
{
    public string FailureCode => "runner-git-timeout";
    public RunnerGitOperation Operation { get; } = operation;
    public string Command { get; } = command;
    public TimeSpan Budget { get; } = budget;
}

internal sealed record RunnerGitDeadlines(TimeSpan Network, TimeSpan Local, TimeSpan Cleanup, TimeSpan Termination)
{
    /// <summary>Budget to delete a folder without unsaved work: a secured result or an unfinished creation.</summary>
    internal TimeSpan Removal { get; init; } = TimeSpan.FromMinutes(5);

    // Leave part of the total cleanup budget for killing and draining the last command.
    private TimeSpan StopBudget => TimeSpan.FromTicks(Math.Min(Termination.Ticks, Cleanup.Ticks / 4));

    internal static RunnerGitDeadlines FromEnvironment() => new(
        ReadSeconds("RUNNER_GIT_NETWORK_TIMEOUT_SECONDS", 120),
        ReadSeconds("RUNNER_GIT_LOCAL_TIMEOUT_SECONDS", 45),
        ReadSeconds("RUNNER_GIT_CLEANUP_TIMEOUT_SECONDS", 60),
        ReadSeconds("RUNNER_GIT_TERMINATION_TIMEOUT_SECONDS", 3));

    private static TimeSpan ReadSeconds(string name, int fallback)
        => TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable(name), out var seconds)
            && seconds is > 0 and <= 86400 ? seconds : fallback);

    internal CancellationTokenSource BeginCleanup(CancellationToken ct = default)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Cleanup - StopBudget);
        return budget;
    }

    internal RunnerGitTimeoutException CleanupTimeout(string command, Exception inner)
        => new(RunnerGitOperation.Cleanup, command, Cleanup, inner);

    internal async Task EnsureWritableAsync(string repository, Action<string> log, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Local);
        try
        {
            await GitWorkspace.WaitForGitTerminationAsync(GitWorkspace.SharedGitDirectory(repository), deadline.Token);
            await new ProjectCacheGitLockGuard().EnsureWritableAsync(repository, log, deadline.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new RunnerGitTimeoutException(RunnerGitOperation.Local, "Git lock check", Local, ex);
        }
    }

    internal async Task<ProcessResult> RunAsync(
        IReadOnlyList<string> args, string workingDirectory, CancellationToken ct,
        IReadOnlyList<string>? routedArgs = null,
        IReadOnlyDictionary<string, string?>? environment = null,
        Action<string>? onStdOut = null,
        string? repository = null,
        Action<Task>? onTerminationPending = null)
    {
        var index = 0;
        while (index + 2 < args.Count && args[index] == "-c") index += 2;
        var verb = args[index];
        var operation = verb is "clone" or "fetch" or "ls-remote" or "push"
            ? RunnerGitOperation.Network : RunnerGitOperation.Local;
        var budget = operation == RunnerGitOperation.Network ? Network : Local;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget);
        try
        {
            // Clone runs from the parent directory, but its mutation fence belongs to the destination.
            repository ??= verb == "clone" ? Path.GetFullPath(args[^1], workingDirectory) : workingDirectory;
            var gitDirectory = GitWorkspace.SharedGitDirectory(repository);
            await GitWorkspace.WaitForGitTerminationAsync(gitDirectory, deadline.Token);
            return await ProcessRunner.RunAsync("git", routedArgs ?? args, workingDirectory,
                onStdOut: onStdOut, environment: environment, isolateProcessGroup: true,
                ct: deadline.Token, terminationBudget: StopBudget, onTerminationPending: stopped =>
                {
                    GitWorkspace.RecordPendingGitTermination(gitDirectory, stopped);
                    onTerminationPending?.Invoke(stopped);
                });
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new RunnerGitTimeoutException(operation, verb, budget, ex);
        }
    }
}

/// <summary>The exact commit a continuation round starts its worktree from.</summary>
public sealed record SalvageContinuationBase(string Branch, string CommitSha);

/// <summary>
/// A review fix round's base could not be used (AGT-3056). The round fails its
/// preparation with this typed reason instead of silently starting on the
/// integration branch, which would discard the graded delivery the prompt asks
/// the agent to correct.
/// </summary>
public sealed class ContinuationBaseUnavailableException : InvalidOperationException
{
    public const string Missing = ContinuationBaseReasons.Missing;
    public const string Moved = ContinuationBaseReasons.Moved;
    public const string Unreadable = ContinuationBaseReasons.Unreadable;
    public const string Incomplete = ContinuationBaseReasons.Incomplete;

    public ContinuationBaseUnavailableException(
        string reasonCode, string? reference, string? expectedSha, string? observedSha, Exception? inner = null)
        : base(
            $"{reasonCode}: the review fix round must start from {reference ?? "an unnamed ref"} at " +
            $"{expectedSha ?? "an unnamed commit"}" +
            (observedSha is null ? string.Empty : $" (origin now has {observedSha})") +
            "; it was not restarted from the integration branch",
            inner)
    {
        ReasonCode = reasonCode;
        Ref = reference;
        ExpectedSha = expectedSha;
        ObservedSha = observedSha;
    }

    public string ReasonCode { get; }
    public string? Ref { get; }
    public string? ExpectedSha { get; }
    public string? ObservedSha { get; }
}

public enum ContinuationMergePreparationOutcome { AlreadyContainsTarget, Merged, Conflicted, Aborted, AbortFailed }

public sealed record ContinuationMergePreparation(
    ContinuationMergePreparationOutcome Outcome,
    string DeliverySha,
    string IntegrationSha,
    string HeadSha,
    IReadOnlyList<string> UnresolvedFiles,
    string? Error = null)
{
    public bool Runnable => Outcome is ContinuationMergePreparationOutcome.AlreadyContainsTarget
        or ContinuationMergePreparationOutcome.Merged or ContinuationMergePreparationOutcome.Conflicted;

    public string Instructions => Outcome == ContinuationMergePreparationOutcome.Conflicted
        ? "The platform left an active merge of the exact target into the delivery. Resolve the listed files, keep both sides, and remove all conflict markers. The platform stages and commits the merge after your file edits. Do not run Git mutations."
        : Runnable
            ? "The checkout already contains the exact target. Edit files as needed. Do not run Git mutations."
            : "Preparation failed. No agent handoff is valid. Retain this evidence and the worktree for platform repair.";
}

public sealed class ContinuationMergePreparationException(ContinuationMergePreparation preparation)
    : InvalidOperationException($"Continuation merge preparation {preparation.Outcome}: {preparation.Error}")
{
    public ContinuationMergePreparation Preparation { get; } = preparation;
}

/// <summary>The difference between a worktree and the commit it left the integration branch at.</summary>
internal sealed record UndeliveredWork(string HeadSha, string ForkPointSha, int ChangedFiles)
{
    public bool IsClean => ChangedFiles == 0
        && string.Equals(HeadSha, ForkPointSha, StringComparison.OrdinalIgnoreCase);
}

public sealed record WorktreeTeardownResult(
    bool SecuredWork,
    string? Branch,
    string? CommitSha,
    string? BranchUrl,
    string? ResultSha = null,
    SalvageReconciliationResult? Reconciliation = null,
    string? ImmutableResultRef = null,
    RemoteDeliveryProof? DeliveryProof = null,
    string? ResultRefFailure = null,
    bool IntegrationConflictResolved = false)
{
    public static WorktreeTeardownResult NoWork { get; } = new(false, null, null, null, null);
    public static WorktreeTeardownResult NoResult { get; } = new(false, null, null, null, null);
    public static WorktreeTeardownResult Clean(string resultSha) => new(false, null, null, null, resultSha);
}

/// <summary>
/// Exact remote evidence captured only after <c>git ls-remote</c> against the
/// project registration resolved the delivered ref to the expected commit.
/// </summary>
public sealed record RemoteDeliveryProof(
    string RepositoryUrl,
    string Ref,
    string CommitSha);

public sealed record SalvageReconciliationResult(
    string Kind,
    string CanonicalBranch,
    string CanonicalCommitSha,
    string LocalCommitSha,
    string? RecoveryBranch,
    string? RecoveryCommitSha,
    string AuthoritativeBaseBranch,
    string AuthoritativeBaseSha);

public sealed record WorkspaceDependencyIdentities(
    IReadOnlyList<ResultDependencyIdentity> Submodules,
    IReadOnlyList<ResultDependencyIdentity> LfsObjects);

public sealed class WorktreeSalvageException : Exception
{
    public WorktreeSalvageException(
        string worktreePath,
        string branch,
        Exception innerException,
        string? localCommitSha = null,
        string? remoteCommitSha = null,
        PushProtectionCause? pushProtection = null)
        : base($"Could not secure worktree '{worktreePath}' on origin branch '{branch}'.", innerException)
    {
        WorktreePath = worktreePath;
        Branch = branch;
        LocalCommitSha = localCommitSha;
        RemoteCommitSha = remoteCommitSha;
        PushProtection = pushProtection ?? AgentRunner.PushProtection.ParseGitHubRejection(innerException.Message);
    }

    public string WorktreePath { get; }
    public string Branch { get; }
    public string? LocalCommitSha { get; }
    public string? RemoteCommitSha { get; }
    public PushProtectionCause? PushProtection { get; }
    internal bool PushRetryExhausted => InnerException is RepositoryPushFailedException
        { Retryable: true, RemoteOutcomeKnown: true };
    internal bool PublicationUnverified => InnerException is
        RepositoryPushFailedException { Retryable: true, RemoteOutcomeKnown: false }
        or RepositoryRefLookupException;
}
