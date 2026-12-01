using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.Review;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

// Only server-created bindings reach a mutation. Both approval paths compare
// the same readiness and evidence that the caller saw in the frozen preview.
public sealed record DecisionBatchBinding(string OccurrenceId, string CardRevision, string EvidenceRevision,
    string RefusalSubtype, string OperationId);

internal sealed record DecisionBatchEvidence(string CardRevision, string Revision, string RefusalSubtype,
    string Action, string Reason, string? Reservation, string? ReportRef);

public sealed class DecisionBatchEligibility(
    AcceptanceReadinessService readiness, TaskTransitionService transitions, TaskIntegrationStatusService integration,
    ReviewProjectionService reviews, BatchIsolationGuard isolation, AttemptAuthorityService authority)
{
    internal const string AcceptClass = "cards.accept-override";
    internal const string InspectIndividually = "inspect";

    internal DecisionBatchEvidence Inspect(TaskInfo card, CancellationToken ct)
    {
        var cardRevision = OperatorCoordinationStore.Revision(card.FolderPath);
        var ready = readiness.Evaluate(card, out var admission, ct);
        var review = reviews.Read(card);
        var projection = authority.GetTaskProjection(TaskIdentity.AuthorityKey(card));
        var run = projection.CurrentRunAttempt;
        var currentReview = projection.CurrentReviewAttempt;
        var isolated = isolation.Find(card) is not null;
        var reservation = ready.Concern ?? (admission.Accepted ? null : ready.Reason);
        var subtype = admission.Content?.MissingReport is not null ? "missing-report"
            : ready.Readiness == AcceptanceReadinessClasses.Blocked ? admission.Stage : ready.Readiness;
        var action = InspectIndividually;
        TaskIntegrationVerification? proof = admission.Verification;
        if (!card.Fixture && !isolated && card.ParkedBlocker is null)
        {
            if (ready.Readiness == AcceptanceReadinessClasses.Ready)
                action = DecisionDeskActionEndpoints.Accept;
            else if (ready.Readiness == AcceptanceReadinessClasses.NoContentVerdict
                && admission is { Stage: CompletionAdmissionStages.Content, Content: { MissingReport: null, Settlement: null, AdmissionProblem: null } content }
                && content.RanAspects.Count > 0 && content.CurrentBriefVersion == content.ReviewBriefVersion
                && content.CurrentBriefVersion == content.DeliveryBriefVersion
                && run is not null && run.AttemptId == content.RunAttemptId
                && currentReview is not null && currentReview.AttemptId == content.ReviewAttemptId
                && run.AuthorityEpoch == authority.AuthorityEpoch && currentReview.AuthorityEpoch == authority.AuthorityEpoch
                && review.Attempts.FirstOrDefault(attempt => attempt.AttemptId == currentReview.AttemptId) is { } reviewed
                && reviewed.Aspects.Count > 0
                && !reviewed.Aspects.Any(aspect => AgentStudio.TaskServer.Contracts.ReviewGradingPolicy.IsBlockingToken(aspect.Status)
                    || AgentStudio.TaskServer.Contracts.ReviewGradingPolicy.IsConcernToken(aspect.Status)))
            {
                proof = integration.ReadForAcceptance(card).Verification;
                if (proof?.UncoveredPublication is null && IntegrationVerificationStates.PermitsCompletion(proof)
                    && transitions.PreviewCompletion(card, "Accept the documented review exception.", ct).Accepted)
                    action = DecisionDeskActionEndpoints.Override;
            }
        }
        else
        {
            subtype = isolated ? "batch-isolation" : card.ParkedBlocker is not null ? "parked" : subtype;
        }

        var revision = ControlPlaneAuditLog.Sha256Hex(JsonSerializer.Serialize(new
        {
            cardRevision, card.EnteredLaneAt, card.State, card.PendingIntent, card.ParkedBlocker,
            authority.AuthorityEpoch, ready, proof, admission.Content, action, subtype, runId = run?.AttemptId, reviewId = currentReview?.AttemptId, review.Attempts,
        }));
        return new(cardRevision, revision, subtype, action, ready.Reason, reservation, ready.ReportRef);
    }

    internal string? Compare(TaskInfo card, DecisionBatchBinding expected, string action, CancellationToken ct)
    {
        if (card.State != TaskStates.HumanReview
            || OperatorCoordinationStore.Revision(card.FolderPath) != expected.CardRevision
            || !MatchesOccurrence(card, expected.OccurrenceId))
            return "Card changed since preview.";
        var current = Inspect(card, ct);
        return current.Action == action && current.RefusalSubtype == expected.RefusalSubtype
            && current.Revision == expected.EvidenceRevision ? null : "Acceptance evidence changed since preview.";
    }

    internal static bool MatchesOccurrence(TaskInfo card, string occurrence) =>
        OperatorDecisionFacts.FromTasks([card], _ => null, includeLegacyQuotaWait: false)
            .Any(fact => fact.Type == OperatorDecisionTypes.HumanReviewReady && fact.Key == occurrence);

    internal static bool Applied(TaskInfo? card, TimelineLog timeline, string operationId)
        => card is not null && (card.State is TaskStates.Completed or TaskStates.Archive
            && card.CompletionClaim?.OperationId == operationId
            || timeline.ReadAll(card.FolderPath).Any(entry => entry.Kind == TimelineEventKinds.LaneChanged
                && entry.Details?.GetValueOrDefault("to") == TaskStates.Completed
                && entry.Details.GetValueOrDefault("operationId") == operationId));
}
