namespace AgentStudio.Integration;

public partial class MergeIntoDevelopRunner
{
    internal static MergeIntoIntegrationResult ReuseConflictPublication(ConflictPublication publication)
        => MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.AlreadyMerged, publication.Sha)
            with { ContainmentSha = publication.Sha };

    private bool PublicationContainsRepairResult(string repo, string resultSha, string publicationSha)
        => _git.TryIsAncestor(repo, resultSha, publicationSha) == true
            || string.Equals(_git.GetNetChangeSource(repo, publicationSha), resultSha, StringComparison.OrdinalIgnoreCase);

    private MergeIntoIntegrationResult? ReconcileConflictPublication(
        IntegrationConflictOwnership ownership, TaskInfo card, LinkedIntegrationConflict conflict,
        string repo, Func<Action, bool>? publicationFence, CancellationToken ct, bool isRepairResult)
    {
        if ((conflict.Publication ?? conflict.Candidate) is { } receipt)
        {
            var observed = _git.CheckPublishedDelivery(repo, conflict.Target, receipt.Sha, ct, exactCommit: true);
            if (observed == PublishedDeliveryContainment.Contained)
            {
                var confirmed = false;
                void Confirm() => confirmed = ConfirmAndSettleConflict(ownership, card, conflict, receipt, repo, receipt.Sha);
                var admitted = publicationFence?.Invoke(Confirm) ?? true;
                if (publicationFence is null) Confirm();
                if (!admitted || !confirmed)
                    return MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.StaleAttempt,
                        "The conflict publication belongs to a superseded resolution fence.");
                return ReuseConflictPublication(receipt);
            }
            if (observed == PublishedDeliveryContainment.Unavailable || conflict.Publication is not null)
                return MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.IntegrationError,
                    "The recorded conflict publication could not be confirmed on the target.");
        }

        return isRepairResult || ownership.IsResolution(card, conflict) ? null
            : MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.BlockedFailingArea,
                error: "The linked conflict is waiting for its owner's verified publication.");
    }

    private void ConfirmConflictPush(string jobId, string? watchPath, string repo, string branch,
        string? approvedSha, string publishedSha)
    {
        if (!ReviewSubjectStore.IsValidResultSha(approvedSha)) return;
        try
        {
            if (_taskScanner?.FindJob(jobId, watchPath) is not { } card) return;
            var ownership = new IntegrationConflictOwnership(_taskScanner);
            var conflict = ownership.ForRepairApproval(card, branch, approvedSha!);
            if (conflict is null && ownership.ForDelivery(card, branch) is { } exact && ownership.IsResolution(card, exact))
                conflict = exact;
            var receipt = conflict?.Publication ?? conflict?.Candidate;
            if (conflict is null || receipt is null
                || !string.Equals(receipt.Sha, approvedSha, StringComparison.OrdinalIgnoreCase)
                || _git.TryIsAncestor(repo, receipt.Sha, publishedSha) != true)
                return;
            if (!ConfirmAndSettleConflict(ownership, card, conflict, receipt, repo, publishedSha))
                _logger.LogWarning("Conflict publication confirmation was superseded for {JobId}", jobId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // The candidate is already durable. Replay proves publication against origin.
            _logger.LogWarning(ex, "Conflict publication could not be confirmed for {JobId}", jobId);
        }
    }

    private bool ConfirmAndSettleConflict(IntegrationConflictOwnership ownership, TaskInfo card,
        LinkedIntegrationConflict conflict, ConflictPublication receipt, string repo, string publishedSha)
    {
        if (!ownership.Confirm(card, conflict, receipt)) return false;
        if (_taskStates is null || _taskMutations is null || conflict.RepairCardId is not { } repairId
            || conflict.EvidenceOwner?.CardId != repairId
            || _taskScanner!.FindJob(conflict.OriginalCardId, card.WatchPath) is not { } original
            || !AgentStudio.Runner.MonolithTransitionAdapter.MaySettlePublishedRepair(original.State,
                PublicationContainsOriginalDelivery(repo, conflict, receipt.Sha, publishedSha)))
            return true;

        var repairKey = _taskScanner.FindJob(repairId, card.WatchPath)?.Key ?? repairId;
        var moved = _taskStates.MoveJob(original.Id, TaskStates.HumanReview, original.WatchPath,
            expectedSourceState: original.State, expectedSourceEnteredLaneAt: original.EnteredLaneAt,
            reason: $"Repair card {repairKey} published {receipt.Sha}, which contains the original delivery {conflict.Delivery.ResultSha}.",
            transitionCause: LaneChangeCauses.SystemMove, transitionDetail: "integration-repair-published",
            beforeMove: live =>
            {
                if (!ownership.IsCurrentOriginalDelivery(live, conflict, receipt))
                    return new MoveJobOutcome(MoveJobStatus.SourceStateMismatch);
                return _taskMutations.DiscardPendingIntent(live.FolderPath) ? null
                    : new MoveJobOutcome(MoveJobStatus.Failure, "The pending recovery round could not be discarded.");
            });
        if (moved.Status is not (MoveJobStatus.Success or MoveJobStatus.SourceStateMismatch))
            _logger.LogWarning("Conflict published but original card {JobId} could not move to Human Review: {Reason}",
                original.Id, moved.Message);
        return true;
    }

    private bool PublicationContainsOriginalDelivery(string repo, LinkedIntegrationConflict conflict,
        string publicationSha, string publishedTip)
        => _git.TryIsAncestor(repo, conflict.Delivery.ResultSha, publishedTip) == true
            // Read the approved commit's trailer even if the push published a later tip.
            || (conflict.Resolution is { } resolution
                && _git.GetNetChangeSource(repo, publicationSha) is { } source
                && _git.TryIsAncestor(repo, resolution.CommitSha, source) == true
                && _git.TryIsAncestor(repo, conflict.Delivery.ResultSha, source) == true);

    internal ConflictPublication? ConflictGateApproval(string folder, string repo, string branch,
        string sha, BuildTestGateResult? gate, LinkedIntegrationConflict conflict)
    {
        var prefix = IsReleaseBranch(branch) ? PreMainTestGateStep : IntegrationGateJournal.PreDevelopBuildGateStep;
        bool SameTree(string? candidate) => ReviewSubjectStore.IsValidResultSha(candidate)
            && (string.Equals(sha, candidate, StringComparison.OrdinalIgnoreCase)
                || _git.GetCommitTree(repo, sha) is { } tree && _git.GetCommitTree(repo, candidate!) == tree);
        gate ??= IntegrationGateReceipts.ReadNewest(folder, [prefix], tested => SameTree(tested));
        if (gate is { Verdict: BuildTestGateVerdict.Ok } && SameTree(gate.ExpectedSha) && SameTree(gate.TestedSha))
            return new(sha, gate.GateId, gate.Reason);

        // The ordinary integration projection can mark an ungated merge
        // verified. A shared receipt always needs an actual gate pass, also
        // when the resolution is already on the target.
        var verified = IntegrationVerificationStore.Read(folder);
        return verified is { State: IntegrationVerificationStates.Verified, GateFailed: false }
            && verified.GateVerdict == nameof(BuildTestGateVerdict.Ok)
            && conflict.Resolution is { } resolution
            && IntegrationVerificationProjection.SameBranch(verified.IntegrationBranch, branch)
            && SameTree(verified.Sha) && verified.DeliveryShas.Contains(
                resolution.CommitSha, StringComparer.OrdinalIgnoreCase)
            ? new(sha, verified.Evidence, verified.Reason)
            : null;
    }
}
