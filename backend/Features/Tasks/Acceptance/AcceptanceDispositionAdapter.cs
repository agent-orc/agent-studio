using AgentStudio.Operator;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.Tasks;

internal enum AcceptanceDispositionKind
{
    ReferToRail,
    DraftOverride,
    RequestVerification,
    Wait,
}

internal sealed record AcceptanceDispositionRequest(string Project, string Card, string OpportunityId,
    string? Reason = null, string? ResidualGap = null, string? FollowUp = null);

internal sealed record AcceptanceConcern(string? Aspect, string? Verdict, string? Summary, string? Evidence,
    string? Missing, string? ReportRef, DateTime? ReviewedAtUtc);

internal sealed record AcceptanceException(
    string OpportunityId, string BriefVersion, string? RunAttemptId, string? ReviewAttemptId,
    string? ResultRef, string? ResultSha, string? ResultDigest, string? PublicationSha, string? VerifiedSha, string? VerificationSource,
    AcceptanceConcern Concern,
    string ResidualGap, string FollowUp, DateTimeOffset ExpiresAtUtc, CardAttentionLease? Attention)
{
    public string Family => OperatorFamilyCatalog.Acceptance;
    public string RequiredOperation => OperatorFamilyCatalog.Find(Family)!.OperationId;
}

internal sealed record CandidateVerificationHandoff(string Route, string CandidateSha, string Card,
    IReadOnlyList<string> RequiredFields);

internal sealed record AcceptanceDisposition(AcceptanceDispositionKind Kind, string Owner, AcceptanceCandidate Candidate,
    string? CardRevision = null, string? Route = null, DecisionDeskActionRequest? Command = null,
    CandidateVerificationHandoff? VerificationRequest = null);

/// <summary>Projects one OP-03 opportunity into the platform's existing action and evidence routes.</summary>
internal sealed class AcceptanceDispositionAdapter(TaskScannerService scanner, AcceptanceReadinessService readiness,
    TaskTransitionService transitions, OperatorDecisionLog events, OperatorCoordinationStore attention, TimeProvider clock)
{
    public AcceptanceDisposition Evaluate(ProjectRecord project, TaskInfo card, AcceptanceDispositionRequest request,
        CancellationToken ct, DateTimeOffset? expires = null, string? commandKey = null)
    {
        var candidate = readiness.EvaluateCandidate(scanner, card, out var preview, ct);
        candidate = candidate.Revalidate(request.OpportunityId, events.FindOpenAcceptanceCandidate(project.Id, candidate.TaskKey));
        AcceptanceDisposition Wait() => new(AcceptanceDispositionKind.Wait, candidate.RailOwner, candidate);
        if (candidate.HandoffStatus != "current" || preview is null || card.Fixture)
            return Wait();

        if (candidate.Status == "available")
            return new(AcceptanceDispositionKind.ReferToRail, candidate.RailOwner, candidate);

        if (AcceptanceIntegrationPolicy.IsIntegrationRequired(card) && !HasCoveringVerification(candidate))
        {
            if (!ReviewSubjectStore.IsValidResultSha(candidate.ContainingPublication)
                || !ReviewSubjectStore.IsValidResultSha(candidate.ResultSha))
                return Wait();
            return new(AcceptanceDispositionKind.RequestVerification, "human-operator", candidate,
                VerificationRequest: new(
                    $"/api/projects/{Uri.EscapeDataString(project.Id)}/operator-candidate-verifications",
                    candidate.ContainingPublication!, candidate.TaskKey,
                    ["verificationHost", "suites (command, passed, failed, skipped)", "startedAtUtc", "endedAtUtc", "logHash (SHA-256)"]));
        }

        var reason = request.Reason?.Trim();
        var gap = request.ResidualGap?.Trim();
        var followUp = request.FollowUp?.Trim();
        var now = clock.GetUtcNow();
        var expiration = expires ?? now + OperatorApprovalPolicy.Lifetime;
        if (preview is not { Stage: CompletionAdmissionStages.Content, OverrideAllowed: true, Content: { } content }
            || candidate.Disposition != AcceptanceReadinessClasses.ReviewConcerns
            || !CompletionContractPolicy.IsUsableReason(reason) || !Usable(gap) || !Usable(followUp)
            || !Usable(reason)
            || expiration <= now || expiration > now + OperatorApprovalPolicy.Lifetime
            || string.IsNullOrWhiteSpace(candidate.BriefVersion)
            || string.IsNullOrWhiteSpace(candidate.ResultRef)
            || (AcceptanceIntegrationPolicy.IsIntegrationRequired(card) && !ReviewSubjectStore.IsValidResultSha(candidate.ResultSha))
            || !HasImmutableResultIdentity(candidate)
            || !transitions.PreviewCandidateCompletion(card, reason!, ct).Accepted)
            return Wait();

        var concern = new AcceptanceConcern(content.RequiredAspect, content.ContentStatus,
            Redact(content.ContentSummary), Redact(content.EvidenceChecked), Redact(content.Missing),
            Redact(content.ReportRef), content.ReviewedAtUtc);
        if (string.IsNullOrWhiteSpace(concern.Summary) || string.IsNullOrWhiteSpace(concern.ReportRef))
            return Wait();
        var exception = new AcceptanceException(request.OpportunityId, candidate.BriefVersion, candidate.RunAttemptId,
            candidate.ReviewAttemptId, candidate.ResultRef, candidate.ResultSha, candidate.ResultDigest, candidate.ContainingPublication,
            candidate.Verification?.Sha, candidate.Verification?.Evidence, concern, OperatorCoordinationStore.Redact(gap!), OperatorCoordinationStore.Redact(followUp!),
            expiration, attention.Current(card.TaskKey));
        var revision = OperatorCoordinationStore.Revision(card.FolderPath);
        var command = new DecisionDeskActionRequest(request.OpportunityId, candidate.EvidenceFingerprint,
            OperatorCoordinationStore.Redact(reason!), commandKey ?? Guid.NewGuid().ToString("N"), Acceptance: exception);
        var route = $"/api/operator/attention/{Uri.EscapeDataString(project.Id)}/cards/{Uri.EscapeDataString(candidate.TaskKey)}/accept-with-reason";
        return new(AcceptanceDispositionKind.DraftOverride, "owner", candidate, revision, route, command);
    }

    private static bool HasCoveringVerification(AcceptanceCandidate candidate)
        => ReviewSubjectStore.IsValidResultSha(candidate.ContainingPublication)
            && candidate.Verification?.UncoveredPublication is null
            && IntegrationVerificationStates.PermitsCompletion(candidate.Verification);

    // The exception must bind to immutable reviewed content: a result SHA or a content digest, never a bare reference.
    private static bool HasImmutableResultIdentity(AcceptanceCandidate candidate)
        => ReviewSubjectStore.IsValidResultSha(candidate.ResultSha) || !string.IsNullOrWhiteSpace(candidate.ResultDigest);

    private static bool Usable(string? value) => value is { Length: > 0 and <= 750 };
    private static string? Redact(string? value)
    {
        if (value is null) return null;
        var safe = OperatorCoordinationStore.Redact(value);
        return safe.Length <= 600 ? safe : safe[..600] + " (see review report)";
    }
}
