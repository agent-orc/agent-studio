namespace AgentStudio.Integration;

/// <summary>One waiting delivery handed to <see cref="MergeIntoDevelopRunner.PlanPostMergeTrainAsync"/>.</summary>
public sealed record PostMergeTrainRequest(string JobId, string JobFolderPath, string? ReviewedResultSha);

public sealed partial class MergeIntoDevelopRunner
{
    /// <summary>
    /// AGT-4020: in strategy fast, compiles the merged tree of every reviewed
    /// delivery that waits for integration in one pass before the first of them
    /// lands. Each member is merged in queue order with its own merge commit on
    /// the current integration tip; the tip is compiled once at the compile-only
    /// level (no lint, no test command). A red combined compile is searched one
    /// card at a time (<see cref="PostMergeTrainSearch"/>). Each member's
    /// decision is written beside the card; the member's own integration then
    /// reuses the compile when its merge reproduces the planned tree, or runs its
    /// own compile-only gate when it does not. A covered head whose train no
    /// longer proves its merge (<see cref="ProveByTrain"/>) gets a new train with
    /// every waiting card. Returns null when nothing was planned: another
    /// strategy, a single waiting card, a head whose train still proves it, or a
    /// head that turned its train red.
    /// </summary>
    public async Task<PostMergeTrainPlan?> PlanPostMergeTrainAsync(
        string project,
        string? watchPath,
        string integrationBranch,
        IReadOnlyList<PostMergeTrainRequest> queue,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(queue);
        if (queue.Count < 2 || _preDevelopBuildGate is not { } compileGate) return null;
        var settings = ProjectSettingsFor(project);
        if (TestingStrategies.Normalize(TestingStrategies.Resolve(settings)) != TestingStrategies.Fast
            || PostMergeModeService.Effective(_postMergeMode, project, settings) != IntegrationTestModes.PostMerge)
            return null;
        var developerRoot = _git.ResolveRepoRootForWatchPath(watchPath)
            ?? (string.IsNullOrWhiteSpace(watchPath) ? null : watchPath);
        if (string.IsNullOrWhiteSpace(developerRoot)) return null;
        var branch = _git.ResolveIntegrationBranch(developerRoot, integrationBranch);
        if (IsReleaseBranch(branch)) return null;

        var members = new List<PostMergeTrainMember>();
        foreach (var item in queue)
        {
            var sha = ResolveTrainDelivery(developerRoot, item, ct);
            // A delivery the train cannot lay out still merges in its turn, so
            // every tree planned behind it would be wrong: the train stops there.
            if (sha is null) break;
            members.Add(new PostMergeTrainMember(item.JobId, item.JobFolderPath, sha));
        }
        if (members.Count < 2) return null;
        var head = PostMergeTrainEntryStore.Read(members[0].JobFolderPath);
        if (head is not null && !string.Equals(head.DeliverySha, members[0].DeliverySha, StringComparison.OrdinalIgnoreCase))
            head = null;
        if (head is { Status: PostMergeTrainStatuses.CompileRed }) return null;

        var key = BranchLockKey(project, branch);
        var mergeLock = _mergeGates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await mergeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        _mergeHolders[key] = project;
        try
        {
            var baseSha = _git.GetBranchTip(developerRoot, _git.IntegrationBaseRef(developerRoot, branch));
            if (string.IsNullOrWhiteSpace(baseSha)) return null;
            string? replacedBecause = null;
            if (head is { Status: PostMergeTrainStatuses.Covered })
            {
                var landing = _git.VirtualMerge(developerRoot, baseSha, members[0].DeliverySha,
                    $"Post-merge train check: {members[0].JobId}");
                var proof = landing.TreeSha is { } landingTree
                    ? ProveByTrain(developerRoot, head, landingTree)
                    : PostMergeTrainProof.No(landing.Error ?? "the merge could not be laid out");
                if (proof.Proven) return null;
                replacedBecause = proof.Reason;
            }
            var profile = BuildProfileFor(project);
            var trainId = "train-" + Guid.NewGuid().ToString("N")[..12];
            var startedAt = _gateTime.GetUtcNow();
            var combinedStep = true;
            string? noBuildReason = null;
            var plan = await PostMergeTrainSearch.RunAsync(
                trainId,
                baseSha,
                members,
                (tip, member) =>
                {
                    var merged = _git.VirtualMerge(developerRoot, tip, member.DeliverySha,
                        $"Post-merge train {trainId}: {member.JobId}");
                    return (merged.Sha, merged.TreeSha, merged.Conflict, merged.Error);
                },
                async (sha, jobIds) =>
                {
                    _git.PinPostMergeTrain(developerRoot, branch, sha);
                    // Only the first step holds every member; the steps of the
                    // red search always compile.
                    if (combinedStep
                        && PostMergeTrainProof.DocumentsOnly(_git.ChangedPathsBetweenTrees(developerRoot, baseSha, sha))
                            is { } documents)
                    {
                        noBuildReason = $"no build ran: the train changes only documents ({documents} files)";
                        return (true, noBuildReason, false);
                    }
                    combinedStep = false;
                    var (timeout, timeoutSource) = ResolveGateTimeout(project, _preDevelopTimeout);
                    var changed = _git.ChangedPathsAgainstMergeBase(developerRoot, baseSha, sha) ?? [];
                    var captureBuild = IntegrationBackendGuardCheck.IsEnabled(_configuration)
                        && IntegrationBackendGuardCheck.AppliesTo(developerRoot, changed);
                    // AGT-5337: the train holds the merge lock, so its compile
                    // gets the integration gate's queue cap.
                    var gate = await compileGate.RunAsync(
                        IntegrationGateRequest(developerRoot, sha, IntegrationCompilePlan.TrainExecutor, project,
                            members[0].JobId, null, branch, timeoutSource, holdsLane: true) with
                        {
                            TestExecution = TestExecutionFor(project),
                            CaptureBackendGuardBuild = captureBuild,
                            DisableVerdictCache = captureBuild,
                        },
                        changed,
                        profile,
                        timeout,
                        CancellationToken.None,
                        false,
                        TestExecutionLevels.CompileOnly).ConfigureAwait(false);
                    _logger.LogInformation(
                        "post-merge-train compile project={Project} train={TrainId} sha={Sha} members={Members} verdict={Verdict} reason={Reason}",
                        project, trainId, sha, string.Join(",", jobIds), gate.Verdict, gate.Reason);
                    return PostMergeTrainSearch.CompileOutcome(PreDevelopBuildGate.IsGreen(gate), gate);
                },
                startedAt).ConfigureAwait(false);
            if (noBuildReason is not null)
                plan = plan with
                {
                    Entries = plan.Entries.Select(entry => entry.Status == PostMergeTrainStatuses.Covered
                        ? entry with { Reason = noBuildReason, CompileCount = 0 }
                        : entry with { CompileCount = 0 }).ToArray(),
                };
            foreach (var entry in plan.Entries)
            {
                var member = members.First(item => item.JobId == entry.JobId);
                PostMergeTrainEntryStore.Write(member.JobFolderPath, entry);
            }
            if (replacedBecause is not null)
                _logger.LogInformation(
                    "post-merge-train replanned project={Project} train={TrainId} reason={Reason}",
                    project, head!.TrainId, replacedBecause);
            _logger.LogInformation(
                "post-merge-train planned project={Project} train={TrainId} base={Base} members={Members} compiles={Compiles} decisions={Decisions}",
                project, trainId, baseSha, plan.Entries.Count, noBuildReason is null ? plan.Compiles.Count : 0,
                string.Join(",", plan.Entries.Select(entry => $"{entry.JobId}:{entry.Status}")));
            return plan;
        }
        finally
        {
            _mergeHolders.TryRemove(key, out _);
            mergeLock.Release();
        }
    }

    private string? ResolveTrainDelivery(string developerRoot, PostMergeTrainRequest item, CancellationToken ct)
    {
        try
        {
            var delivery = DeliveryRefResolver.Resolve(item.JobId, item.JobFolderPath);
            if (_taskMutations is not null
                && (item.ReviewedResultSha is not null || ReviewSubjectStore.Read(item.JobFolderPath) is not null)
                && (TaskMutationService.ReadPersistedCommitChain(item.JobFolderPath) is not { Count: > 0 } chain
                    || chain.Any(commit => commit.RecoveredAttribution
                        && SameAttributionValue(commit.ResultSha, delivery.ExpectedResultSha))))
                return null;
            var sha = item.ReviewedResultSha ?? delivery.ExpectedResultSha
                ?? _git.GetBranchTip(developerRoot, delivery.Ref);
            if (!ReviewSubjectStore.IsValidResultSha(sha)) return null;
            if (!_git.HasCommitObject(developerRoot, sha!) && delivery.IsRemote)
                _git.FetchFencedDeliveryForInspection(developerRoot, delivery.Ref, sha!, ct);
            return _git.HasCommitObject(developerRoot, sha!) ? sha : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "MergeIntoDevelopRunner: an unresolvable delivery ends the post-merge train there");
            return null;
        }
    }

    /// <summary>
    /// The card's train entry with the proof for its own merge result; null
    /// when the card has no covered entry or that entry does not prove the tree.
    /// </summary>
    private (PostMergeTrainEntry Entry, PostMergeTrainProof Proof)? TrainCompileFor(
        string repoRoot, string jobFolderPath, string gatedSha)
    {
        if (PostMergeTrainEntryStore.Read(jobFolderPath) is not { } entry
            || _git.GetCommitTree(repoRoot, gatedSha) is not { } tree)
            return null;
        var proof = ProveByTrain(repoRoot, entry, tree);
        return proof.Proven ? (entry, proof) : null;
    }

    /// <summary>
    /// AGT-5433: whether a train entry proves <paramref name="tree"/>. A compile
    /// result belongs to a tree, not to a commit: the entry proves the planned
    /// tree, and any tree that differs from it only in added or modified documents.
    /// </summary>
    private PostMergeTrainProof ProveByTrain(string repoRoot, PostMergeTrainEntry entry, string tree)
    {
        if (entry is not { Status: PostMergeTrainStatuses.Covered, MergedTreeSha: { } plannedTree, CompiledSha: not null })
            return PostMergeTrainProof.No("the train did not cover this card");
        if (string.Equals(tree, plannedTree, StringComparison.OrdinalIgnoreCase))
            return new(true, "the merged tree is the planned tree", 0);
        var changes = _git.ChangedPathsBetweenTrees(repoRoot, plannedTree, tree);
        if (changes is null) return PostMergeTrainProof.No("git could not compare the merged tree with the planned tree");
        return PostMergeTrainProof.DocumentsOnly(changes) is { } documents
            ? new(true, $"since then only documents changed ({documents} files)", documents)
            : PostMergeTrainProof.No($"the merged tree differs from the planned tree in more than added or modified documents ({changes.Count} files)");
    }

    /// <summary>
    /// Names the merge-window run that tests this card after integration
    /// (<see cref="PostMergeWindowCoverage"/>). Evidence only; never blocks.
    /// </summary>
    private void RecordWindowCoverage(string project, string jobId, string jobFolderPath, string mergedSha,
        string testingStrategy, string preMergeLevel, PostMergeTrainEntry? train)
    {
        var suites = TestingStrategies.WindowSuites(testingStrategy) ?? PostMergeWindowSuites.Affected;
        var state = _postMergeMode?.ReadState(project);
        var windowFrom = state?.LastWindowTipSha;
        var coverage = new PostMergeWindowCoverage
        {
            JobId = jobId,
            MergedSha = mergedSha,
            Strategy = TestingStrategies.Normalize(testingStrategy) ?? TestingStrategies.Default,
            WindowSuites = suites,
            WindowFromSha = windowFrom,
            PreMergeLevel = preMergeLevel,
            TrainId = train?.TrainId,
            CompiledSha = train?.CompiledSha,
            CoveredBy = PostMergeWindowCoverage.Describe(windowFrom, suites),
            RecordedAtUtc = _gateTime.GetUtcNow(),
        };
        PostMergeWindowCoverage.Write(jobFolderPath, coverage);
        IntegrationLaneEvents.Append(jobFolderPath, project, jobId, "post-merge-window",
            level: preMergeLevel, reason: coverage.CoveredBy, receipt: mergedSha);
    }
}
