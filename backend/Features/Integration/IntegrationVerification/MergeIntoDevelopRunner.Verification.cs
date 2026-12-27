using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>
/// AGT-3002 - verification of a delivery the integration branch already
/// contains. On 2026-09-28 an operator script pushed a developer checkout
/// whose <c>develop</c> carried merges whose gate later failed. The lane then
/// found those deliveries "already merged" and completed their cards although
/// no gate ever passed on the merged tree. From here on such a card completes
/// only on gate evidence for the exact tree it claims, and the lane produces
/// that evidence at most once by running the gate on the current branch tip.
/// </summary>
public sealed partial class MergeIntoDevelopRunner
{
    internal const string IntegrationUnverifiedFailureCode = "IntegrationUnverified";

    private const string PreMainTestGateStep = "pre-main-test-gate";

    /// <param name="NoOp">
    /// AGT-3103: the published branch already carried the delivery. Nothing
    /// was merged, gated, or pushed.
    /// </param>
    private sealed record ContainedDeliveryVerification(
        MergeIntoIntegrationResult Result,
        IntegrationVerificationDecision Decision,
        BuildTestGateResult? Gate,
        bool ReleaseGate,
        string Branch,
        bool NoOp = false);

    /// <param name="Sha">The earlier verified tree the published tip still carries.</param>
    /// <param name="CoveredDeliveryShas">
    /// Delivery SHAs the verdict covers although they are not ancestors of
    /// <paramref name="Sha"/>: a batch gate tested the member's replayed
    /// commits, so its original result SHA is covered by name. Null means the
    /// covered SHAs are the delivery commits <paramref name="Sha"/> contains.
    /// </param>
    /// <param name="PublishedGate">
    /// AGT-3436: another card's gate that passed on <paramref name="Sha"/>,
    /// when that is the evidence. The card names it in its own record.
    /// </param>
    private sealed record CarriedTree(
        string Sha,
        IReadOnlyList<string>? CoveredDeliveryShas = null,
        PublishedGateEvidence? PublishedGate = null);

    /// <summary>
    /// Boundary of the rule: gathers the facts the pure
    /// <see cref="IntegrationVerificationPolicy"/> needs, runs the gate once
    /// when the policy asks for it, and records the answer on the card. The
    /// branch history is never rewritten here: this call did not create it.
    /// A delivery the published branch already carries is a no-op integration
    /// (AGT-3103): no gate runs, and only existing evidence verifies it.
    /// </summary>
    private async Task<ContainedDeliveryVerification> VerifyContainedDeliveryAsync(
        string project,
        string jobId,
        string jobFolderPath,
        string? watchPath,
        string repoRoot,
        string branch,
        string pipelineType,
        DeliveryRefResolution delivery,
        MergeIntoIntegrationResult result,
        Func<bool>? settlesConflict)
    {
        var releaseGate = IsReleaseBranch(branch);
        var deliveryShas = ContainedDeliveryShas(repoRoot, delivery, result);
        var containmentSha = PublishedContainment(repoRoot, branch, deliveryShas);
        var noOp = containmentSha is not null;
        // The Studio-owned lane is authoritative. The developer checkout may
        // still hold a stale local branch after origin advanced out of band.
        // A no-op claims the published tip that proved containment instead.
        var sha = containmentSha ?? _git.GetBranchTip(repoRoot, _git.IntegrationLineRef(repoRoot, branch));
        var integrationRecords = ReadIntegrationRecords(jobId, watchPath);
        var carried = noOp
            ? CarriedVerifiedTree(project, watchPath, jobFolderPath, repoRoot, branch, sha!, deliveryShas, integrationRecords)
            : null;
        var tree = ReviewSubjectStore.IsValidResultSha(sha) ? _git.GetCommitTree(repoRoot, sha!) : null;
        bool SameTree(string candidate)
            => string.Equals(candidate, sha, StringComparison.OrdinalIgnoreCase)
               || (tree is not null
                   && string.Equals(_git.GetCommitTree(repoRoot, candidate), tree, StringComparison.Ordinal));

        var settings = ProjectSettingsFor(project);
        IReadOnlyList<string>? guardPaths = null;
        var guardScopeUnresolved = false;
        if (!noOp && !releaseGate && sha is not null
            && IntegrationBackendGuardCheck.IsEnabled(_configuration)
            && TestingStrategies.Resolve(settings) == TestingStrategies.Fast
            && PostMergeModeService.Effective(_postMergeMode, project, settings) == IntegrationTestModes.PostMerge)
        {
            // The contained-delivery verification scope can include inferred stack
            // anchors. Select the pilot from the actual publication diff.
            var published = _git.GetBranchTip(repoRoot, _git.PublishedIntegrationRef(repoRoot, branch));
            var paths = published is null ? null : ReadPublicationPaths(repoRoot, published, sha);
            guardScopeUnresolved = paths is null;
            if (paths is not null && IntegrationBackendGuardCheck.AppliesTo(repoRoot, paths))
                guardPaths = paths;
        }

        var requiresScannerEvidence = guardScopeUnresolved || guardPaths is not null;
        var facts = new IntegrationVerificationFacts(
            result.Outcome,
            sha,
            ExactReceipt: tree is null || requiresScannerEvidence
                ? null
                : IntegrationGateReceipts.ReadNewest(
                    jobFolderPath,
                    // A work-line receipt cannot satisfy the release line's
                    // mandatory full suite, even when both branches point to
                    // the same tree. Only reuse a receipt from this target's gate.
                    [releaseGate ? PreMainTestGateStep : IntegrationGateJournal.PreDevelopBuildGateStep],
                    SameTree),
            HasVerifiedIntegrationRecord: tree is not null && !requiresScannerEvidence
                && integrationRecords.Any(record =>
                    string.Equals(record.Classification, IntegrationRecordClasses.IntegratedVerified, StringComparison.Ordinal)
                    && IntegrationVerificationProjection.SameBranch(record.IntegrationBranch, branch)
                    && ReviewSubjectStore.IsValidResultSha(record.IntegrationSha)
                    && SameTree(record.IntegrationSha!)),
            GateRun: null,
            NoOpIntegration: noOp,
            CarriedVerifiedTreeSha: carried?.Sha);
        var decision = IntegrationVerificationPolicy.Decide(facts);
        if (decision.Evidence == IntegrationVerificationEvidence.CarriedTree && carried?.PublishedGate is { } publishedGate)
            decision = decision with { Reason = $"{decision.Reason} {publishedGate.Describe()}" };
        var gate = facts.ExactReceipt;

        if (decision.Action == IntegrationVerificationAction.CompleteUnverified && !releaseGate)
        {
            // A no-op runs nothing, but "no gate applies to this delivery" is
            // a path classification, not a gate run. It stays an explicit
            // NotApplicable receipt, exactly as before AGT-3103.
            var (_, scopeVerdict) = VerificationScope(
                project, jobId, jobFolderPath, repoRoot, branch, sha!, BuildProfileFor(project), settlesConflict);
            if (scopeVerdict?.Verdict == BuildTestGateVerdict.NotApplicable)
            {
                IntegrationGateReceipts.Record(
                    jobFolderPath, IntegrationGateJournal.PreDevelopBuildGateStep, scopeVerdict, _timeline);
                gate = scopeVerdict;
                decision = IntegrationVerificationPolicy.Decide(facts with { GateRun = scopeVerdict });
            }
        }

        if (decision.Action == IntegrationVerificationAction.RunGate)
        {
            // The card says integrated-unverified while the gate runs, so a
            // crash mid-gate never leaves a completed-looking card behind.
            RecordVerification(jobFolderPath, repoRoot, branch, sha, decision, gate: null);
            if (!releaseGate && !guardScopeUnresolved)
                IntegrationLaneEvents.Append(jobFolderPath, project, jobId, "gate-requested", level: "full");
            gate = guardScopeUnresolved
                ? UnresolvedPublicationPaths(sha!)
                : await RunVerificationGateAsync(
                    project, jobId, jobFolderPath, repoRoot, branch, sha!, releaseGate,
                    guardPaths is null ? null : tree ?? string.Empty, guardPaths, settlesConflict).ConfigureAwait(false);
            Volatile.Write(ref _integrationGateHolder, null);
            IntegrationGateReceipts.Record(
                jobFolderPath,
                releaseGate ? PreMainTestGateStep : IntegrationGateJournal.PreDevelopBuildGateStep,
                gate,
                _timeline,
                mergeLockWaitMs: releaseGate ? null : _mergeLockWaitMs.Value,
                fallbackQuarantineUnproven: releaseGate ? null : _fallbackQuarantineUnproven.Value);
            if (!releaseGate)
                IntegrationLaneEvents.Append(jobFolderPath, project, jobId, "gate-finished",
                    level: "full", durationMs: gate.DurationMs, queueWaitMs: gate.GateQueueWaitMs,
                    outcome: gate.Verdict.ToString(), collisionDetected: gate.GateCollisionDetected,
                    stageDurationsMs: gate.StageDurationsMs, gateAttempts: gate.GateAttempts,
                    gateRetryReasons: gate.GateRetryReasons, stageTimingsIncomplete: gate.StageTimingsIncomplete);
            decision = IntegrationVerificationPolicy.Decide(facts with { GateRun = gate });
        }

        // A carried verdict names the earlier tree the gate passed on, so the
        // board keeps it only while the branch still carries that tree.
        var verifiedSha = decision.Evidence == IntegrationVerificationEvidence.CarriedTree
            ? facts.CarriedVerifiedTreeSha
            : sha;
        if (noOp || !PublishWithinGate(project, pipelineType, repoRoot, branch)
            || decision.State != IntegrationVerificationStates.Verified)
            RecordVerification(jobFolderPath, repoRoot, branch, verifiedSha, decision, gate, result.EvidenceShas, containmentSha,
                decision.Evidence == IntegrationVerificationEvidence.CarriedTree ? carried?.CoveredDeliveryShas : null);
        _logger.LogInformation(
            "merge-into-develop contained-delivery verification project={Project} job={JobId} integration={Integration} sha={Sha} noOp={NoOp} containedIn={ContainedIn} state={State} evidence={Evidence} action={Action}",
            project, jobId, branch, sha, noOp, containmentSha ?? "none", decision.State, decision.Evidence, decision.Action);

        var shortSha = sha is null ? "(unresolved)" : Short(sha);
        return decision.Action switch
        {
            IntegrationVerificationAction.CompleteVerified => new(
                result with { MergedSha = sha, ContainmentSha = containmentSha }, decision, gate, releaseGate, branch, noOp),
            IntegrationVerificationAction.CompleteUnverified => new(
                result with
                {
                    MergedSha = sha,
                    ContainmentSha = containmentSha,
                    VerificationPending = true,
                    Error = $"{branch} already contains this delivery at {shortSha}, but it is integrated-unverified: "
                            + $"{decision.Reason} Accepting it needs gate evidence for a tree that carries it, or an operator override.",
                },
                decision, gate, releaseGate, branch, noOp),
            IntegrationVerificationAction.GateUnresolved when !releaseGate && AgentStudio.Runner.MonolithTransitionAdapter.IsGateQueueOverrun(
                gate?.ViolatedBudget?.Name, gate?.ViolatedBudget?.Phase) => new(
                MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.GateCapacity,
                    $"Gate capacity: verification of {branch} could not acquire its reserved slot after 3 admission attempts; "
                    + "the existing integration history is unchanged."),
                decision, gate, releaseGate, branch, noOp),
            IntegrationVerificationAction.GateUnresolved when gate?.FailureKind == BuildTestGateFailureKind.Environment => new(
                MergeIntoIntegrationResult.Of(
                    MergeIntoIntegrationOutcome.GateEnvironmentFailure,
                    error: $"{branch} already contains this delivery at {shortSha}, but it is integrated-unverified: {decision.Reason} "
                           + "The integration history was left unchanged and no push was released; "
                           + "GateEnvironment: the same delivery is verified again without a new review."),
                decision, gate, releaseGate, branch, noOp),
            _ => new(
                MergeIntoIntegrationResult.Of(
                    MergeIntoIntegrationOutcome.GateFailed,
                    error: $"{branch} already contains this delivery at {shortSha}, but it is integrated-unverified: {decision.Reason} "
                           + "The integration history was left unchanged, no push was released, and the card stays in Human Review"
                           + (decision.GateFailed
                               ? " until the branch is repaired and a gate passes; a cause card tracks the branch."
                               : " until a gate reaches a verdict on the tree.")),
                decision, gate, releaseGate, branch, noOp),
        };
    }

    /// <summary>
    /// The delivery commits whose containment decides a no-op: the attributed
    /// evidence of a branchless delivery, else the fenced result SHA, else the
    /// local delivery branch tip.
    /// </summary>
    private IReadOnlyList<string> ContainedDeliveryShas(
        string repoRoot, DeliveryRefResolution delivery, MergeIntoIntegrationResult result)
    {
        if (result.EvidenceShas.Count > 0)
            return result.EvidenceShas.Where(ReviewSubjectStore.IsValidResultSha).ToList();
        if (ReviewSubjectStore.IsValidResultSha(delivery.ExpectedResultSha))
            return [delivery.ExpectedResultSha!];
        var tip = _git.GetBranchTip(repoRoot, delivery.Ref)
                  ?? _git.GetBranchTip(repoRoot, "origin/" + delivery.Ref);
        return ReviewSubjectStore.IsValidResultSha(tip) ? [tip!] : [];
    }

    /// <summary>
    /// AGT-3103: the published branch SHA that already contains every delivery
    /// commit, or null when the delivery is only on the unpublished lane. That
    /// lane still owes a push, so it keeps the AGT-3002 rule of one gate before
    /// it releases one. A repository without <c>origin</c> publishes nothing
    /// but its local branch, the same published ref the lane sync reads.
    /// </summary>
    private string? PublishedContainment(string repoRoot, string branch, IReadOnlyList<string> deliveryShas)
    {
        if (deliveryShas.Count == 0) return null;
        var published = _git.GetBranchTip(repoRoot, _git.HasOriginRemote(repoRoot)
            ? $"refs/remotes/origin/{branch}"
            : $"refs/heads/{branch}");
        if (!ReviewSubjectStore.IsValidResultSha(published)) return null;
        return deliveryShas.All(deliverySha => _git.IsDeliveryInPublished(repoRoot, deliverySha, published!))
            ? published
            : null;
    }

    /// <summary>
    /// AGT-3103: an earlier verified tree that the published tip still carries
    /// and that already contained every delivery commit: the card's own
    /// verified record, an <c>integrated-verified</c> record that names its
    /// integration SHA, a passed gate another card recorded on a published
    /// tree (AGT-3436), or a batch candidate whose gate passed with this
    /// delivery as a member. The same carry the board projection applies after
    /// the tip moves on; later commits belong to the cards that brought them.
    /// </summary>
    private CarriedTree? CarriedVerifiedTree(
        string project,
        string? watchPath,
        string jobFolderPath,
        string repoRoot,
        string branch,
        string tip,
        IReadOnlyList<string> deliveryShas,
        IReadOnlyList<TaskIntegrationRecord> integrationRecords)
    {
        bool Carries(string? candidate)
            => ReviewSubjectStore.IsValidResultSha(candidate)
               && _git.IsAncestor(repoRoot, candidate!, tip)
               && deliveryShas.All(deliverySha => _git.IsDeliveryInPublished(repoRoot, deliverySha, candidate!));

        var own = IntegrationVerificationStore.Read(jobFolderPath);
        if (own is { State: IntegrationVerificationStates.Verified }
            && IntegrationVerificationProjection.SameBranch(own.IntegrationBranch, branch)
            && Carries(own.Sha))
        {
            return new(own.Sha!);
        }

        var external = ExternalPublishedVerificationStore.Read(watchPath)
            .FirstOrDefault(record => IntegrationVerificationProjection.SameBranch(record.IntegrationBranch, branch)
                && Carries(record.CandidateSha));
        if (external is not null) return new(external.CandidateSha);

        var recorded = integrationRecords
            .Where(record => string.Equals(record.Classification, IntegrationRecordClasses.IntegratedVerified, StringComparison.Ordinal)
                             && IntegrationVerificationProjection.SameBranch(record.IntegrationBranch, branch))
            .Select(record => record.IntegrationSha)
            .FirstOrDefault(Carries);
        if (recorded is not null) return new(recorded);

        var published = deliveryShas.Count == 0
            ? null
            : IntegrationVerificationProjection.FindPublishedGate(
                PublishedGateEvidenceStore.Read(watchPath),
                branch,
                candidate => _git.IsAncestor(repoRoot, candidate, tip),
                candidate => deliveryShas.All(deliverySha => _git.IsDeliveryInPublished(repoRoot, deliverySha, candidate)));
        return published is not null
            ? new(published.TreeSha, deliveryShas.Select(sha => sha.ToLowerInvariant()).ToArray(), published)
            : CarriedBatchCandidate(project, repoRoot, branch, tip, deliveryShas);
    }

    /// <summary>
    /// AGT-3436: after a push publishes a tree whose own gate passed, records
    /// that gate at project level. A later no-op card whose delivery the tree
    /// contains can then name this gate instead of an operator run. Only the
    /// card's own gate on its merged tree counts, never carried evidence, and
    /// only an <see cref="BuildTestGateVerdict.Ok"/> verdict.
    /// </summary>
    private void RecordPublishedGate(
        string project, string jobId, string jobFolderPath, string? watchPath,
        string repoRoot, string branch, string publishedSha)
    {
        if (string.IsNullOrWhiteSpace(watchPath) || !ReviewSubjectStore.IsValidResultSha(publishedSha)) return;
        try
        {
            // The project folder normally lives outside the repository. When
            // it is the checkout itself, the record would dirty the checkout
            // the push just released.
            if (string.Equals(Path.GetFullPath(watchPath).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
                return;

            var own = IntegrationVerificationStore.Read(jobFolderPath);
            if (own is not { State: IntegrationVerificationStates.Verified }
                || own.Evidence is not (IntegrationVerificationEvidence.MergeGate
                    or IntegrationVerificationEvidence.GateRun
                    or IntegrationVerificationEvidence.GateReceipt)
                || !string.Equals(own.GateVerdict, nameof(BuildTestGateVerdict.Ok), StringComparison.Ordinal)
                || !IntegrationVerificationProjection.SameBranch(own.IntegrationBranch, branch)
                || !ReviewSubjectStore.IsValidResultSha(own.Sha)
                || !_git.IsAncestor(repoRoot, own.Sha!, publishedSha))
            {
                return;
            }

            var testLevel = PublishedGateEvidenceBackfill.PassedReceipts(jobFolderPath)
                .LastOrDefault(receipt => string.Equals(receipt.Sha, own.Sha, StringComparison.OrdinalIgnoreCase))
                ?.TestLevel;
            var appended = PublishedGateEvidenceStore.Append(watchPath, new PublishedGateEvidence(
                project,
                TaskIntegrationBranch.Name(branch, fallback: branch),
                own.Sha!.ToLowerInvariant(),
                IsReleaseBranch(branch) ? PreMainTestGateStep : IntegrationGateJournal.PreDevelopBuildGateStep,
                jobId,
                own.GateVerdict!,
                own.Reason,
                publishedSha.ToLowerInvariant(),
                DateTimeOffset.UtcNow,
                TestLevel: testLevel));
            if (appended)
                _logger.LogInformation(
                    "merge-into-develop recorded published gate project={Project} job={JobId} branch={Branch} tree={Tree}",
                    project, jobId, branch, own.Sha);
        }
        catch (Exception ex)
        {
            // The push already landed; this record is shared evidence for later cards.
            _logger.LogWarning(ex, "merge-into-develop could not record the published gate for {JobFolder}", jobFolderPath);
        }
    }

    /// <summary>
    /// A passed batch run and admitted replay survive an operator publication
    /// followed by StaleBase abandonment. Publication and member-release records
    /// do not exist in that flow. The tested candidate must still be carried by
    /// the published tip; the original result is covered through its replay.
    /// </summary>
    private CarriedTree? CarriedBatchCandidate(
        string project, string repoRoot, string branch, string tip, IReadOnlyList<string> deliveryShas)
    {
        if (_batchGates is null || deliveryShas.Count == 0) return null;
        void Unreadable(Exception ex) => _logger.LogWarning(ex,
            "merge-into-develop could not read batch gate evidence for branch {Branch}", branch);
        try
        {
            foreach (var manifest in _batchGates.FindDeliveryManifests(project, branch, deliveryShas, Unreadable))
            {
                try
                {
                    foreach (var member in manifest.Members.Where(member => deliveryShas.Contains(member.ResultSha, StringComparer.OrdinalIgnoreCase)))
                    {
                        var replay = _batchGates.TryReadReplay(manifest.BatchId, member.TaskKey);
                        foreach (var run in _batchGates.ListRuns(manifest.BatchId))
                        {
                            var verdict = _batchGates.ReadVerdict(manifest.BatchId, run.BatchRunId);
                            if (!BatchGateCarryPolicy.Accepts(manifest, member, replay, run, verdict)
                                || !_git.IsAncestor(repoRoot, run.CandidateSha, tip)
                                || !_git.IsAncestor(repoRoot, replay!.TipAfterSha!, run.CandidateSha)
                                || !deliveryShas.All(deliverySha
                                    => string.Equals(deliverySha, member.ResultSha, StringComparison.OrdinalIgnoreCase)
                                       || _git.IsAncestor(repoRoot, deliverySha, run.CandidateSha)))
                            {
                                continue;
                            }

                            _logger.LogInformation(
                                "merge-into-develop carried batch candidate batch={BatchId} run={RunId} candidate={Candidate} result={ResultSha}",
                                manifest.BatchId, run.BatchRunId, run.CandidateSha, member.ResultSha);
                            return new(run.CandidateSha, deliveryShas.Select(sha => sha.ToLowerInvariant()).ToArray());
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    // One unreadable batch cannot hide another batch's evidence.
                    Unreadable(ex);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Unreadable(ex);
        }

        return null;
    }

    /// <summary>
    /// The single gate run on the current tip. The release line keeps its
    /// mandatory full suite; the work line runs the pre-develop gate over the
    /// delivery's own diff plus the tip's last commit. When the review subject
    /// is absent, the containing merge supplies the delivery range; existing
    /// stack entry points keep a mutable ref or later docs-only tip from
    /// shrinking the gate scope to nothing.
    /// </summary>
    private async Task<BuildTestGateResult> RunVerificationGateAsync(
        string project,
        string jobId,
        string jobFolderPath,
        string repoRoot,
        string branch,
        string sha,
        bool releaseGate,
        string? guardTree,
        IReadOnlyList<string>? guardPaths,
        Func<bool>? settlesConflict)
    {
        if (releaseGate)
        {
            if (_preMainTestGate is null || _projectSettings is null)
                return UnwiredGate("pre-main test gate", sha);
            var settings = _projectSettings.Get(project);
            var (timeout, timeoutSource) = ResolveGateTimeout(project, _preMainTimeout);
            return await _preMainTestGate.RunAsync(
                IntegrationGateRequest(repoRoot, sha, "merge-into-main", project, jobId,
                    jobFolderPath, branch, timeoutSource) with
                {
                    TestExecution = settings.TestExecution,
                },
                settings.BuildProfile,
                timeout,
                CancellationToken.None).ConfigureAwait(false);
        }

        var profile = BuildProfileFor(project);
        var (changedPaths, scopeVerdict) = guardPaths is null
            ? VerificationScope(project, jobId, jobFolderPath, repoRoot, branch, sha, profile, settlesConflict)
            : (guardPaths, null);
        if (scopeVerdict is not null) return scopeVerdict;

        if (_preDevelopBuildGate is null)
            return UnwiredGate("pre-develop build gate", sha);

        var (preDevelopTimeout, preDevelopTimeoutSource) = ResolveGateTimeout(project, _preDevelopTimeout);
        return await _preDevelopBuildGate.RunAsync(
            IntegrationGateRequest(repoRoot, sha, "merge-into-develop-build-gate", project, jobId,
                jobFolderPath, branch, preDevelopTimeoutSource) with
            {
                TestExecution = TestExecutionFor(project),
                BackendGuardTree = guardTree,
                DiffBaseSha = guardPaths is null ? null : _git.GetFirstParent(repoRoot, sha),
                OnMachineGateWaiting = IntegrationGateWaiting(jobFolderPath, project, jobId),
                OnMachineGateAcquired = IntegrationGateAcquired(jobFolderPath, project, jobId),
            },
            changedPaths!,
            profile,
            preDevelopTimeout,
            CancellationToken.None,
            postMergeLevel: TestingStrategies.Resolve(_projectSettings?.Get(project)) == TestingStrategies.Fast
                ? TestExecutionLevels.CompileOnly : null).ConfigureAwait(false);
    }

    /// <summary>
    /// The work-line gate scope of a contained delivery, decided from paths
    /// alone: the changed paths a gate runs over, or the verdict that settles
    /// it without one. That is NotApplicable when no gate applies, or a
    /// MissingSource failure when no trustworthy scope can be derived.
    /// </summary>
    private (IReadOnlyList<string>? ChangedPaths, BuildTestGateResult? Verdict) VerificationScope(
        string project, string jobId, string jobFolderPath, string repoRoot, string branch, string sha,
        BuildProfile? profile, Func<bool>? settlesConflict)
    {
        var changedPaths = VerificationChangedPaths(repoRoot, jobId, jobFolderPath, sha);
        // An exact delivery range is unavailable for some fast-forwarded
        // histories. Declared build commands still provide a real gate on the
        // current tip; only a history with no gate scope must fail unresolved.
        if (changedPaths is null && VerifyCommandPlanner.HasProfileBuildCommands(profile))
            changedPaths = [];
        if (changedPaths is null)
        {
            return (null, new BuildTestGateResult(
                BuildTestGateVerdict.Fail,
                null,
                0,
                string.Empty,
                "The verification gate could not derive the changed-file set of the contained delivery.",
                false,
                false)
            {
                ExpectedSha = sha,
                TestedSha = sha,
                FailureKind = BuildTestGateFailureKind.MissingSource,
            });
        }

        var documentsOnlyReason = DocumentsOnlySkipReason(project, branch, repoRoot, sha, changedPaths, settlesConflict);
        if (documentsOnlyReason is not null || !PreDevelopBuildGate.AppliesTo(profile, changedPaths, repoRoot))
        {
            // Written as an explicit receipt: "no gate applies" is itself a
            // gate verdict, and the card must be able to name it.
            return (changedPaths, new BuildTestGateResult(
                BuildTestGateVerdict.NotApplicable,
                null,
                0,
                string.Empty,
                "No gate applies to the contained delivery: "
                    + (documentsOnlyReason ?? PreDevelopBuildGate.NotApplicableReason) + ".",
                false,
                false)
            {
                ExpectedSha = sha,
                TestedSha = sha,
            });
        }

        return (changedPaths, null);
    }

    /// <summary>
    /// Strategy fast with the post-merge run: why a merge that changes only
    /// documents has no build gate, or null when the ordinary gate rules decide.
    /// An unknown or empty diff and a document missing at <paramref name="sha"/>
    /// keep the gate, because some documents are embedded in assemblies. So does
    /// a delivery that settles a recorded merge conflict: its publication needs a
    /// real gate pass.
    /// </summary>
    private string? DocumentsOnlySkipReason(string project, string branch, string repoRoot, string sha,
        IReadOnlyList<string>? changedPaths, Func<bool>? settlesConflict = null)
    {
        if (!DocsOnlyDeliveryPolicy.IsDocsOnly(changedPaths) || IsReleaseBranch(branch)) return null;
        var settings = ProjectSettingsFor(project);
        if (TestingStrategies.Normalize(TestingStrategies.Resolve(settings)) != TestingStrategies.Fast
            || PostMergeModeService.Effective(_postMergeMode, project, settings) != IntegrationTestModes.PostMerge
            || changedPaths!.Any(path => !_git.FileExistsAtCommit(repoRoot, sha, path))
            || settlesConflict?.Invoke() == true)
            return null;
        return $"no gate ran: the delivery changes only documents ({changedPaths!.Count} files); "
            + "the post-merge run checks the repository rules";
    }

    // Integration gates carry no WatchPath, so they stay out of the pipeline-health
    // registry (no hang alarm, no orchestrator.jsonl in the integration worktree).
    // The lane remembers its own machine-gate holder for gate-token-waiting events.
    // The delivery sequence is captured here, on the runner's flow, because the
    // gate may invoke these callbacks from another thread.
    private Action IntegrationGateWaiting(string jobFolderPath, string project, string jobId)
    {
        var sequence = IntegrationLaneEvents.CurrentSequence;
        return () => IntegrationLaneEvents.Append(
            jobFolderPath, project, jobId, "gate-token-waiting", sequence: sequence,
            holdingProject: _pipelineHealth?.HoldingProject() ?? Volatile.Read(ref _integrationGateHolder));
    }

    private Action IntegrationGateAcquired(string jobFolderPath, string project, string jobId)
    {
        var sequence = IntegrationLaneEvents.CurrentSequence;
        return () =>
        {
            Volatile.Write(ref _integrationGateHolder, project);
            IntegrationLaneEvents.Append(jobFolderPath, project, jobId, "gate-token-acquired",
                sequence: sequence);
        };
    }

    private IReadOnlyList<string>? VerificationChangedPaths(
        string repoRoot, string jobId, string jobFolderPath, string sha)
    {
        var firstParent = _git.GetFirstParent(repoRoot, sha);
        var tipPaths = firstParent is null
            ? null
            : _git.ChangedPathsAgainstMergeBase(repoRoot, firstParent, sha);
        var subject = ReviewSubjectStore.Read(jobFolderPath);
        IReadOnlyList<string>? deliveryPaths = subject is not null
                            && ReviewSubjectStore.IsValidResultSha(subject.BaseSha)
                            && ReviewSubjectStore.IsValidResultSha(subject.ResultSha)
            ? _git.ChangedPathsAgainstMergeBase(repoRoot, subject.BaseSha!, subject.ResultSha!)
            : null;
        if (deliveryPaths is null)
        {
            var delivery = DeliveryRefResolver.Resolve(jobId, jobFolderPath);
            var deliverySha = _git.GetBranchTip(repoRoot, delivery.Ref)
                ?? _git.GetBranchTip(repoRoot, "origin/" + delivery.Ref)
                ?? delivery.ExpectedResultSha;
            if (ReviewSubjectStore.IsValidResultSha(deliverySha))
                deliveryPaths = _git.ChangedPathsForContainedDelivery(repoRoot, sha, deliverySha!);
        }
        // The card can name a commit chain even when its source ref has gone
        // or advanced. Derive every attributed commit's paths from Git, never
        // from the card's cached file list or only its newest commit.
        var attributed = DeliveryRefResolver.AttributedCommitShas(jobFolderPath);
        if (attributed.Count > 0)
        {
            var commitPaths = new List<string>();
            var complete = true;
            foreach (var commitSha in attributed)
            {
                var parent = _git.GetFirstParent(repoRoot, commitSha);
                var paths = parent is not null && _git.IsAncestor(repoRoot, commitSha, sha)
                    ? _git.ChangedPathsAgainstMergeBase(repoRoot, parent, commitSha)
                    : null;
                if (paths is null)
                {
                    complete = false;
                    break;
                }
                commitPaths.AddRange(paths);
            }
            if (complete)
                deliveryPaths = (deliveryPaths ?? []).Concat(commitPaths)
                    .Distinct(StringComparer.Ordinal).ToList();
        }
        if (subject is null || deliveryPaths is null)
        {
            // Without a fenced subject, even a readable delivery ref may have
            // advanced since this card's delivery. Include existing stack
            // entry points so a later docs-only ref cannot write a false
            // NotApplicable receipt for earlier code.
            var anchors = RecoveryBuildAnchors(repoRoot);
            if (deliveryPaths is null && anchors.Count == 0) return null;
            deliveryPaths = (deliveryPaths ?? []).Concat(anchors).ToList();
        }
        if (tipPaths is null) return deliveryPaths;
        return (tipPaths ?? []).Concat(deliveryPaths ?? [])
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Existing stack entry points that scope recovery adds when the delivery
    /// diff is not fenced: top-level <c>*.sln</c>/<c>*.slnx</c>,
    /// <c>frontend/package.json</c>, and the files the repository declares as
    /// <c>integration.buildAnchors</c> in <c>.agent-studio/project.yml</c>
    /// (GAT-1). A missing or invalid definition declares no anchors, so the
    /// defaults stay; the gate itself reports the definition problem.
    /// </summary>
    internal static List<string> RecoveryBuildAnchors(string repoRoot)
    {
        var anchors = Directory.EnumerateFiles(repoRoot, "*.sln", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(repoRoot, "*.slnx", SearchOption.TopDirectoryOnly))
            .Select(path => Path.GetRelativePath(repoRoot, path).Replace('\\', '/'))
            .ToList();
        if (File.Exists(Path.Combine(repoRoot, "frontend", "package.json")))
            anchors.Add("frontend/package.json");
        var declared = ProjectDefinitionReader.ReadWorkspace(repoRoot).Definition?.IntegrationBuildAnchors ?? [];
        foreach (var anchor in declared)
            if (!anchors.Contains(anchor, StringComparer.Ordinal)
                && File.Exists(Path.Combine(repoRoot, anchor.Replace('/', Path.DirectorySeparatorChar))))
                anchors.Add(anchor);
        return anchors;
    }

    private static BuildTestGateResult UnwiredGate(string gateName, string sha)
        => new(
            BuildTestGateVerdict.Fail,
            null,
            0,
            string.Empty,
            $"The applicable {gateName} is not available.",
            false,
            false)
        {
            ExpectedSha = sha,
            FailureKind = BuildTestGateFailureKind.MissingSource,
        };

    private IReadOnlyList<TaskIntegrationRecord> ReadIntegrationRecords(string jobId, string? watchPath)
    {
        try
        {
            return _taskScanner?.FindJob(jobId, watchPath)?.IntegrationRecords ?? [];
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "MergeIntoDevelopRunner: integration records are optional verification evidence");
            return [];
        }
    }

    /// <summary>
    /// A fresh merge created by this lane went through its own gate (or none
    /// applies to its diff), so it is verified by construction; the record
    /// makes that visible next to the contained-delivery case.
    /// </summary>
    private void RecordFreshMergeVerification(
        string jobFolderPath,
        string repoRoot,
        string branch,
        MergeIntoIntegrationResult result,
        BuildTestGateResult? gate)
    {
        var sha = result.MergedSha;
        var decision = new IntegrationVerificationDecision(
            IntegrationVerificationAction.CompleteVerified,
            IntegrationVerificationStates.Verified,
            gate is null ? IntegrationVerificationEvidence.GateNotApplicable : IntegrationVerificationEvidence.MergeGate,
            FreshMergeReason(result, gate));
        RecordVerification(jobFolderPath, repoRoot, branch, sha, decision, gate, result.EvidenceShas);
    }

    /// <summary>
    /// AGT-3811: the owner-facing account of a fresh merge: which commands the
    /// gate ran on which merged SHA, or why no gate ran at all.
    /// </summary>
    internal static string FreshMergeReason(MergeIntoIntegrationResult result, BuildTestGateResult? gate)
    {
        if (gate is null)
            return "The integration lane created this merge; "
                + (result.GateSkipReason ?? "no gate applies to its diff") + ".";
        var tested = gate.TestedSha ?? gate.ExpectedSha ?? result.MergedSha;
        var commands = GateCommands(gate);
        return $"The integration lane created this merge and its gate returned {gate.Verdict}"
            + (string.IsNullOrWhiteSpace(tested) ? string.Empty : $" on {tested}")
            + (commands.Count == 0
                ? (gate.Verdict == BuildTestGateVerdict.NotApplicable ? $": {gate.Reason}" : "; it ran no command")
                : "; commands: " + string.Join("; ", commands))
            + ".";
    }

    private static IReadOnlyList<string> GateCommands(BuildTestGateResult gate)
    {
        var executed = gate.Processes
            .Where(process => string.Equals(process.Phase, "verification", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(process.Command))
            .Select(process => process.Command)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return executed.Count > 0 ? executed : gate.TestSelection?.SelectedCommands ?? [];
    }

    private void RecordVerification(
        string jobFolderPath,
        string repoRoot,
        string branch,
        string? sha,
        IntegrationVerificationDecision decision,
        BuildTestGateResult? gate,
        IReadOnlyList<string>? evidenceShas = null,
        string? containmentSha = null,
        IReadOnlyList<string>? coveredDeliveryShas = null)
    {
        try
        {
            IntegrationVerificationStore.Write(jobFolderPath, new IntegrationVerificationRecord
            {
                State = decision.State,
                Sha = sha,
                IntegrationBranch = branch,
                ContainmentSha = containmentSha,
                DeliveryShas = decision.State != IntegrationVerificationStates.Verified
                    ? []
                    : coveredDeliveryShas?.ToList() ?? DeliveryShasContainedIn(jobFolderPath, repoRoot, sha, evidenceShas),
                Evidence = decision.Evidence,
                GateVerdict = gate?.Verdict.ToString(),
                GateFailed = decision.GateFailed,
                Reason = decision.Reason,
                RecordedAtUtc = DateTimeOffset.UtcNow,
            });
            _timeline?.Append(
                jobFolderPath,
                TimelineEventKinds.IntegrationVerificationRecorded,
                TimelineActors.System,
                $"{decision.State} on {branch}{ShaSuffix(sha)}: {decision.Reason}"
                + (containmentSha is null
                    ? string.Empty
                    : $" No-op integration: {branch} already contained the delivery at {Short(containmentSha)}; "
                      + "no gate ran and nothing was pushed."),
                details: new Dictionary<string, string>
                {
                    ["state"] = decision.State,
                    ["sha"] = sha ?? string.Empty,
                    ["integrationBranch"] = branch,
                    ["evidence"] = decision.Evidence,
                    ["gateVerdict"] = gate?.Verdict.ToString() ?? string.Empty,
                    ["containmentSha"] = containmentSha ?? string.Empty,
                });
        }
        catch (Exception ex)
        {
            // The merge step outcome stays authoritative for completion; this
            // record is the card's explanation of it.
            _logger.LogWarning(ex, "merge-into-develop could not record integration verification for {JobFolder}", jobFolderPath);
        }
    }

    /// <summary>
    /// The card's delivery SHAs the verified tree contains: the review-subject
    /// result, the merge evidence, and every attributed commit. Ancestry is
    /// checked here, once per verdict, so the board projection can keep the
    /// verdict after the tip advances without a Git call per card.
    /// </summary>
    private List<string> DeliveryShasContainedIn(
        string jobFolderPath,
        string repoRoot,
        string? sha,
        IReadOnlyList<string>? evidenceShas)
    {
        if (!ReviewSubjectStore.IsValidResultSha(sha)) return [];
        var candidates = new List<string>();
        var subjectSha = ReviewSubjectStore.Read(jobFolderPath)?.ResultSha;
        if (subjectSha is not null) candidates.Add(subjectSha);
        candidates.AddRange(evidenceShas ?? []);
        candidates.AddRange(DeliveryRefResolver.AttributedCommitShas(jobFolderPath));
        var netChangeSource = _git.GetNetChangeSource(repoRoot, sha!);
        if (netChangeSource is not null) candidates.Add(sha!);
        return candidates
            .Where(ReviewSubjectStore.IsValidResultSha)
            .Select(candidate => candidate.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Where(candidate => _git.IsAncestor(repoRoot, candidate, sha!)
                || string.Equals(candidate, netChangeSource, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Opens (or joins) the cause card for a branch that carries a delivery
    /// whose tree failed its gate. Raised whenever the service is wired: the
    /// branch itself is defective, which is not a per-project opt-in question.
    /// The signature names the branch only, so every card stuck on the same
    /// defect lands on one cause card.
    /// </summary>
    private async Task RaiseUnverifiedBranchCauseAsync(
        string jobId,
        string? watchPath,
        ContainedDeliveryVerification verification,
        DateTime startedAt,
        CancellationToken ct)
    {
        if (_failureInterventions is null || _taskScanner is null) return;
        try
        {
            var task = _taskScanner.FindJob(jobId, watchPath);
            if (task is null) return;
            await _failureInterventions.RaiseAsync(task, new FailureCommandEvidence(
                IntegrationUnverifiedFailureCode,
                verification.Result.Outcome.ToString(),
                verification.Gate?.ExitCode,
                (long)(DateTime.UtcNow - startedAt).TotalMilliseconds,
                $"unverified integration branch {verification.Branch}",
                verification.Decision.Reason,
                PipelineCatalogue.MergeIntoDevelopStepId,
                [PipelineExecutionLog.FileName, IntegrationVerificationStore.FileName, "post-steps/"],
                startedAt), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "merge-into-develop could not open the cause card for unverified branch {Branch}", verification.Branch);
        }
    }
}
