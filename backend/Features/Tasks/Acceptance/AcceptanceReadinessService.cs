using AgentStudio.Operator;
using AgentStudio.Runner;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.OrchestrationDecisions;

namespace AgentStudio.Tasks;

/// <summary>One Human Review card and the answer its acceptance would give now.</summary>
public sealed record AcceptanceReadinessItem(
    string JobId,
    string TaskKey,
    string? Key,
    string ProjectName,
    string Title,
    string Readiness,
    string Headline,
    string Reason,
    string Stage,
    string Refusal,
    string? Aspect,
    string? ContentStatus,
    string? Concern,
    string? Missing,
    string? LatestResultRef,
    AcceptanceReadinessRound? Round,
    bool OverrideAllowed,
    string? RunAttemptId = null,
    string? ReviewAttemptId = null,
    DateTime? ReviewedAtUtc = null,
    string? ReportRef = null)
{
    /// <summary>AGT-5405: what is missing for the acceptance, for a person who does not know the code.</summary>
    public string PlainReason => PlainReasonCatalog.Missing(Readiness) ?? "Nothing is missing for acceptance.";
}

/// <summary>The prefilled continue round for a refused card; nothing is sent until the owner confirms.</summary>
public sealed record AcceptanceReadinessRound(string Prompt, string? BaseRef);

public sealed record AcceptanceReadinessReport(
    DateTime CheckedAtUtc,
    IReadOnlyDictionary<string, int> Counts,
    IReadOnlyList<AcceptanceReadinessItem> Items);

/// <summary>
/// AGT-3564 - computes the acceptance readiness of Human Review cards with the
/// completion's own admission checks (<see cref="TaskTransitionService.PreviewCompletion"/>).
/// It reads; it never moves a card, records evidence, or sends a round.
/// </summary>
public sealed class AcceptanceReadinessService(
    TaskTransitionService transitions,
    ILogger<AcceptanceReadinessService> logger,
    AttemptAuthorityService? authority = null,
    TimeProvider? time = null,
    IConfiguration? configuration = null,
    OrchestratorDefaultsProvider? defaults = null,
    GitCardFactReader? cardFacts = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public AcceptanceReadinessReport Evaluate(IEnumerable<TaskInfo> cards, CancellationToken ct = default)
    {
        var items = new List<AcceptanceReadinessItem>();
        foreach (var card in cards)
        {
            ct.ThrowIfCancellationRequested();
            items.Add(Evaluate(card, ct));
        }
        var counts = AcceptanceReadinessClasses.All.ToDictionary(
            readiness => readiness,
            readiness => items.Count(item => item.Readiness == readiness),
            StringComparer.Ordinal);
        return new AcceptanceReadinessReport(_time.GetUtcNow().UtcDateTime, counts, items);
    }

    public AcceptanceReadinessItem Evaluate(TaskInfo card, CancellationToken ct = default)
        => Evaluate(card, out _, ct);

    internal AcceptanceReadinessItem Evaluate(TaskInfo card, out CompletionAdmissionPreview admission,
        CancellationToken ct)
    {
        try
        {
            admission = transitions.PreviewCompletion(card, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "acceptance-readiness-failed task={TaskKey}", card.TaskKey);
            admission = CompletionAdmissionPreview.Refused(CompletionAdmissionStages.Lane,
                $"The completion checks could not run: {ex.Message}");
        }
        var verdict = AcceptanceReadinessPolicy.Classify(new AcceptanceReadinessFacts(admission, card.Mode, card.ParkedBlocker));
        var (latestRef, namedRef) = LatestResultRef(card);
        var round = AcceptanceReadinessClasses.OffersRound(verdict.Readiness)
            ? new AcceptanceReadinessRound(AcceptanceReadinessPolicy.RoundPrompt(verdict, admission.Message, namedRef), namedRef)
            : null;
        return new AcceptanceReadinessItem(
            card.Id, card.TaskKey, card.Key, card.ProjectName, card.Title,
            verdict.Readiness, verdict.Headline, verdict.Reason, admission.Stage, admission.Message,
            verdict.Aspect, verdict.ContentStatus, verdict.Concern, verdict.Missing, latestRef, round,
            admission.OverrideAllowed, admission.Content?.RunAttemptId,
            admission.Content?.ReviewAttemptId, admission.Content?.ReviewedAtUtc, admission.Content?.ReportRef);
    }

    internal static AcceptanceEvidenceRequest CandidateVerificationRequest(string publication)
        => new("candidate-verification", "human-operator",
            $"Attest a full suite on published tree {publication}, or wait for covering post-merge green.",
            "covering-post-merge-green");

    internal static bool SelectCandidate(TaskInfo card)
        => card.State == TaskStates.HumanReview || card.State == TaskStates.Ready && card.PendingIntent is not null;

    internal static string CandidateTaskKey(TaskInfo card) => card.Key ?? card.Id;

    internal AcceptanceCandidate EvaluateCandidate(TaskScannerService scanner, TaskInfo card, CancellationToken ct)
        => EvaluateCandidate(scanner, card, out _, ct);

    internal AcceptanceCandidate EvaluateCandidate(TaskScannerService scanner, TaskInfo card,
        out CompletionAdmissionPreview? admission, CancellationToken ct)
    {
        admission = null;
        var observedAt = _time.GetUtcNow().UtcDateTime;
        try
        {
            card = RefreshCard() ?? card with { State = "unavailable", PendingIntent = null };
            var subject = ReadSubject(card, authority);
            if (subject.Claimed || !SelectCandidate(card))
                return ClosedCandidate(card, subject, observedAt);

            var preview = transitions.PreviewCandidateCompletion(card, ct);
            var current = RefreshCard();
            if (current is null)
                return ClosedCandidate(card with { State = "unavailable" }, subject, observedAt);
            var latest = ReadSubject(current, authority);
            if (subject != latest)
                return ClosedCandidate(current, latest, observedAt);

            admission = preview;
            var verdict = AcceptanceReadinessPolicy.Classify(new(preview, card.Mode, card.ParkedBlocker));
            var verification = preview.Integration?.Verification ?? preview.Verification;
            var publication = verification?.UncoveredPublication ?? preview.Integration?.ContainingPublishedTip;
            var verified = IntegrationVerificationStates.PermitsCompletion(verification) && publication is not null;
            var ready = verdict.Readiness == AcceptanceReadinessClasses.Ready
                && (preview.Integration is null ? !AcceptanceIntegrationPolicy.IsIntegrationRequired(card) : verified);
            var owner = ResolveOwner(card, ready && verified);
            var evidenceRequest = verdict.Readiness switch
            {
                AcceptanceReadinessClasses.IntegratedUnverified when publication is not null => CandidateVerificationRequest(publication),
                AcceptanceReadinessClasses.NoContentVerdict or AcceptanceReadinessClasses.VerdictStale
                    => new("current-content-verdict", "human-operator",
                        $"Obtain a current {preview.Content?.RequiredAspect ?? "content"} verdict for brief {subject.BriefVersion}."),
                AcceptanceReadinessClasses.Ready when ready => null,
                AcceptanceReadinessClasses.WaitingDeploy => new("deployment-evidence", "human-operator", verdict.Reason),
                AcceptanceReadinessClasses.OwnerDecision => new("owner-decision", "human-operator", verdict.Reason),
                _ => new("completion-evidence", "human-operator", verdict.Reason),
            };
            var status = ready ? "available" : "waiting";
            var reason = verdict.Readiness == AcceptanceReadinessClasses.Ready && !ready
                ? "Acceptance needs a verified publication containing the current delivery." : verdict.Reason;
            var resultRef = subject.ResultRef ?? preview.Integration?.DeliveryRef;
            if (resultRef is null && !AcceptanceIntegrationPolicy.IsIntegrationRequired(card))
            {
                var named = NamedDeliverableReader.Read(card);
                resultRef = named.Path ?? named.Key;
            }
            var resultDigest = ResultDigest(card, resultRef);
            var completion = AcceptanceReadinessPolicy.Classify(new(preview, card.Mode, Park: null)).Readiness;
            var fingerprint = CanonicalFields.Sha256Hex(card.WatchPath, card.TaskKey, subject.Fence,
                System.Text.Json.JsonSerializer.Serialize(preview.Content), publication,
                System.Text.Json.JsonSerializer.Serialize(verification),
                resultRef, resultDigest, owner, status, verdict.Readiness, completion, preview.Stage, evidenceRequest?.Kind);
            return new(card.Id, CandidateTaskKey(card), card.ProjectName, card.State, null, status, verdict.Readiness, reason,
                owner, subject.RunAttemptId ?? preview.Content?.RunAttemptId, preview.Content?.ReviewAttemptId, subject.BriefVersion,
                subject.ResultSha, resultRef, publication,
                verification, subject.PendingClaim, observedAt, null, evidenceRequest)
            {
                EvidenceFingerprint = fingerprint, ResultDigest = resultDigest,
                CompletionReadiness = completion,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "acceptance-candidate-failed task={TaskKey}", card.TaskKey);
            return new(card.Id, CandidateTaskKey(card), card.ProjectName, card.State, null, "unavailable",
                AcceptanceReadinessClasses.Blocked, "Current acceptance evidence could not be read.", "human-operator",
                null, null, null, null, null, null, null, null, observedAt, null, null);
        }

        TaskInfo? RefreshCard()
        {
            var latest = scanner.FindJob(card.Id, card.WatchPath);
            return latest is null ? null : scanner.ScanJobFolder(latest.FolderPath,
                new WatchPathEntry { Name = latest.ProjectName, Path = latest.WatchPath }, latest.State, bypassMemo: true);
        }
    }

    private static string? ResultDigest(TaskInfo card, string? resultRef)
    {
        if (resultRef?.StartsWith("results/", StringComparison.Ordinal) != true) return null;
        var path = Path.Combine(card.FolderPath, resultRef);
        if (!FilesystemPathBoundary.IsRegularFileUnder(card.FolderPath, path)) return null;
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
    }

    private string ResolveOwner(TaskInfo card, bool verified)
    {
        var autonomy = defaults?.ResolveAutonomyLevel(card.ProjectName, AutomaticAcceptancePolicy.DefaultAutonomyLevel)
            ?? AutomaticAcceptancePolicy.DefaultAutonomyLevel;
        var options = configuration is null ? null : AcceptanceRailOptions.FromConfiguration(configuration);
        return card.State == TaskStates.HumanReview && verified && options?.Enabled != false
            && (options is null || !AcceptanceRailFacts.IsExplicitlyHeld(card, options.HoldList))
            && !MonolithTransitionAdapter.IsSteeringCard(card.CreationSource)
            && MonolithTransitionAdapter.AutomaticAcceptancePermits(autonomy)
            ? TaskIntegrationRecoveryService.AcceptanceRailSource : "human-operator";
    }

    internal static string GenerationFence(TaskInfo card, AttemptAuthorityService? authority)
        => ReadSubject(card, authority).Fence;

    private static CandidateSubject ReadSubject(TaskInfo card, AttemptAuthorityService? authority)
    {
        var attempts = authority?.GetTaskProjection(TaskIdentity.AuthorityKey(card));
        var run = attempts?.CurrentRunAttempt;
        var subject = ReviewSubjectStore.Read(card.FolderPath);
        var brief = BriefVersionStore.ReadCurrent(card.FolderPath);
        var pending = card.PendingIntent;
        // A current run with no result must not inherit an earlier run's SHA.
        var matchingSubject = run is null || subject?.RunAttemptId == run.AttemptId ? subject : null;
        var resultSha = run?.ResultSha ?? matchingSubject?.ResultSha;
        var resultRef = run?.ResultEnvelope?.ImmutableRemoteRef ?? matchingSubject?.ImmutableResultRef ?? matchingSubject?.ResultRef;
        var claimed = card.State == TaskStates.Progress || run?.State == AttemptLifecycleState.Leased;
        var entered = card.EnteredLaneAt;
        var fence = CanonicalFields.Sha256Hex(card.State, entered.ToString("O"), brief,
            run?.AttemptId ?? matchingSubject?.RunAttemptId, run?.State.ToString(), run?.LastFence.ToString(),
            attempts?.AuthorityEpoch.ToString(),
            attempts?.CurrentReviewAttempt?.AttemptId, attempts?.CurrentReviewAttempt?.State.ToString(),
            resultSha, resultRef, pending?.IntentId, pending?.SavedAt.ToString("O"), pending?.Mode, pending?.Prompt);
        return new(fence, brief, run?.AttemptId ?? matchingSubject?.RunAttemptId, resultSha, resultRef,
            pending is null ? null : new AcceptancePendingClaim(pending.SavedAt, pending.Mode),
            claimed, claimed ? run?.Lease?.AcquiredAt ?? (card.State == TaskStates.Progress ? entered : null) : null);
    }

    private static AcceptanceCandidate ClosedCandidate(TaskInfo card, CandidateSubject subject, DateTime observedAt)
    {
        var (status, reason) = (subject.Claimed, card.State) switch
        {
            (true, _) => ("missed", "The next round has been claimed."),
            (_, TaskStates.Completed or TaskStates.Archive) => ("completed", "The task has left the acceptance window."),
            (_, "unavailable") => ("unavailable", "The current task could not be read."),
            _ => ("superseded", "The observed acceptance candidate is no longer current."),
        };
        return new(card.Id, CandidateTaskKey(card), card.ProjectName, card.State, null, status,
            AcceptanceReadinessClasses.Blocked, reason,
            "human-operator", subject.RunAttemptId, null, subject.BriefVersion, subject.ResultSha, subject.ResultRef,
            null, null, subject.PendingClaim, observedAt, subject.ClaimedAtUtc, null);
    }

    private sealed record CandidateSubject(string Fence, string BriefVersion, string? RunAttemptId,
        string? ResultSha, string? ResultRef, AcceptancePendingClaim? PendingClaim, bool Claimed, DateTime? ClaimedAtUtc);

    /// <summary>The ref a continue round without a named base starts from (AGT-3483).</summary>
    private (string? Latest, string? Named) LatestResultRef(TaskInfo card)
    {
        var key = card.Key ?? card.TaskKey;
        var projection = authority is null || string.IsNullOrWhiteSpace(key) ? null : authority.GetTaskProjection(key);
        var existingBase = ContinuationBaseStore.Read(card.FolderPath);
        var refs = ContinueRoundBasePolicy.Collect(projection, AgentStudio.Review.ReviewSubjectStore.Read(card.FolderPath),
            existingBase);
        var proposed = ContinueRoundBasePolicy.Decide(null, refs, existingBase, startsFromClaim: true,
            _time.GetUtcNow().UtcDateTime);
        var latest = ContinueRoundBasePolicy.Preview(proposed, cardFacts?.Read(card.WatchPath).Facts).Base?.Ref;
        // Pre-filling a named ref would override the ancestry check at submission.
        return (latest, existingBase is not null && ContinueRoundBasePolicy.IsDelivery(existingBase) ? null : latest);
    }
}
