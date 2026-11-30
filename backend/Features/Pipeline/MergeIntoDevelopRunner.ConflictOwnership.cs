namespace AgentStudio.Pipeline;

public partial class MergeIntoDevelopRunner
{
    internal static MergeIntoIntegrationResult ReuseConflictPublication(ConflictPublication publication)
        => MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.AlreadyMerged, publication.Sha)
            with { ContainmentSha = publication.Sha };

    private MergeIntoIntegrationResult? ReconcileConflictPublication(
        IntegrationConflictOwnership ownership, TaskInfo card, LinkedIntegrationConflict conflict,
        string repo, Func<Action, bool>? publicationFence, CancellationToken ct)
    {
        if ((conflict.Publication ?? conflict.Candidate) is { } receipt)
        {
            var observed = _git.CheckPublishedDelivery(repo, conflict.Target, receipt.Sha, ct, exactCommit: true);
            if (observed == PublishedDeliveryContainment.Contained)
            {
                var confirmed = conflict.Publication is not null;
                void Confirm() => confirmed = conflict.Publication is not null || ownership.Confirm(card, conflict, receipt);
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

        return ownership.IsResolution(card, conflict) ? null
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
            if (ownership.ForDelivery(card, branch) is not { Candidate: { } candidate, Publication: null } conflict
                || !ownership.IsResolution(card, conflict)
                || !string.Equals(candidate.Sha, approvedSha, StringComparison.OrdinalIgnoreCase)
                || _git.TryIsAncestor(repo, candidate.Sha, publishedSha) != true)
                return;
            if (!ownership.Confirm(card, conflict, candidate))
                _logger.LogWarning("Conflict publication confirmation was superseded for {JobId}", jobId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // The candidate is already durable. Replay proves publication against origin.
            _logger.LogWarning(ex, "Conflict publication could not be confirmed for {JobId}", jobId);
        }
    }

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
        return verified is { State: IntegrationVerificationStates.Verified }
            && verified.GateVerdict == nameof(BuildTestGateVerdict.Ok)
            && IntegrationVerificationProjection.SameBranch(verified.IntegrationBranch, branch)
            && SameTree(verified.Sha) && verified.DeliveryShas.Contains(
                conflict.Resolution!.CommitSha, StringComparer.OrdinalIgnoreCase)
            ? new(sha, verified.Evidence, verified.Reason)
            : null;
    }
}
