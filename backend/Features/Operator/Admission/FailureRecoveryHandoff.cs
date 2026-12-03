using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

/// <summary>Receives explicit recovery observations. Diagnostic dispatch goes through reviewed family admission.</summary>
internal sealed class FailureRecoveryHandoff(
    FailureRecoveryJournal journal, TaskScannerService scanner, ProjectRegistry projects,
    TaskFailureContinuationService continuations, TaskMutationService mutations,
    ReportContentReviewService reviews, PostMergeIncidentService guardian, AttemptAuthorityService attempts,
    BatchIsolationGuard isolation, ActiveBatchMemberGuard batchMembers, IntegrationLeaseService integration, OperatorCoordinationStore attention,
    TimelineLog timeline, IConfiguration configuration, TimeProvider clock, ILogger<FailureRecoveryHandoff> logger,
    AiOperatorDecisionGateway gateway, LaneMutexRegistry lanes)
    : IOperatorFamilyEffect
{
    public string Family => OperatorFamilyCatalog.Continuation;

    internal async Task<FailureRecoveryReceipt> ObserveAsync(OperatorFamilyScope scope, FailureRecoveryRequest request,
        string actor, CancellationToken ct)
    {
        Validate(request);
        request = Sanitize(request);
        var project = Project(scope);
        var card = FindCard(project, request.Card);
        request = request with { Card = TaskIdentity.AuthorityKey(card) };
        using var lease = Lock(scope, request.Card, request.Kind);
        card = FindCard(project, card.TaskKey);
        var target = ReadTarget(card, project);
        var line = request.Kind == FailureRecoveryKind.DevelopRed;
        var generation = line
            ? OperatorAdmissionJournal.Digest(new { project.Id, sha = request.Evidence.TestedSha?.ToLowerInvariant() })
            : Generation(request.Card, request.Attempt, request.Brief);
        var key = OperatorAdmissionJournal.Digest(new { generation, request.Fingerprint });
        var entry = journal.Read(scope, key) ?? new(request,
            new(key, generation, "received", "fleet-operator", "receipt-recorded"), []);
        if (Final(entry.Receipt.Status) || entry.DispatchKey is not null) return entry.Receipt;
        if (entry.Receipt.Status == "repair-pending" &&
            guardian.ReconcileRecovery(project, key, entry.Request.Evidence) is { } recovered)
            return Save(recovered.Status == "linked" ? "repair-linked" : recovered.Status,
                "line-guardian", "guardian-receipt-reconciled", recovered.Repair);

        var duplicate = entry.Observations.Contains(request.Receipt, StringComparer.Ordinal);
        // Keep the frozen evidence intact on replay. A distinct observation
        // can bring the missing facts without issuing a second request.
        if (duplicate) request = entry.Request;
        else entry = entry with
        {
            Request = request, Observations = [.. entry.Observations, request.Receipt],
            EvidenceChanged = entry.EvidenceChanged || entry.Observations.Length > 0 && entry.Request.Evidence != request.Evidence,
            Unchanged = SameFailure(entry.Request, request) ? entry.Unchanged + 1 : 1,
        };
        var red = line && !target.ExpiredClaim ? guardian.FindRecoveryRed(project, request.Evidence.ResultRef,
            request.Evidence.TestedSha, request.Evidence.Test) : null;
        var action = gateway.DecideFailureRecovery(new(
            request.Kind, entry.Unchanged, line || target.Generation == generation,
            target.Owner is not null, target.Running, TaskModes.IsReportOnly(card.Mode),
            target.ResultRef is not null && request.Evidence.ResultRef == target.ResultRef &&
                ResultsInventory.HasActiveArtifacts(card.FolderPath),
            red is not null, HasDelta(entry, target), target.Compatible, target.Remaining == 0));

        if (entry.Receipt.Status == "review-running" && action is not FailureRecoveryAction.Supersede)
        {
            var verdict = reviews.CurrentVerdict(card);
            if (verdict is not null) return Save("reviewed", "review-results", "verdict-retained", target.ResultRef);
            if (action == FailureRecoveryAction.Escalate)
                return Save("escalated", "project-owner", "review-outcome-unknown", target.ResultRef);
            // An interruption between saving review-running and the reviewer
            // call leaves no verdict; dispatch again under the card admission
            // lease, which refuses while a review is still in progress.
            if (action != FailureRecoveryAction.ReviewResults) return journal.Save(scope, entry);
        }

        switch (action)
        {
            case FailureRecoveryAction.Supersede:
                return Save("superseded", "fleet-operator", "brief-or-attempt-changed");
            case FailureRecoveryAction.GatherEvidence:
                return Save("evidence-requested", line ? "line-guardian" : "fleet-operator",
                    line ? "current-named-red-evidence-required" : "current-result-or-diagnostic-evidence-required");
            case FailureRecoveryAction.LinkOwner:
                return Save("owned", target.Owner!, "active-recovery-owns-target", target.OwnerReference);
            case FailureRecoveryAction.Escalate:
                return Save("escalated", "project-owner", "unchanged-failure-or-round-cap", target.OwnerReference);
            case FailureRecoveryAction.DeferFeedback:
                return Save("waiting-for-settlement", "coding-attempt", "feedback-retained", target.Attempt);
            case FailureRecoveryAction.RequestDiagnostic:
                return Save("awaiting-admission", Family, "reviewed-permit-required", key);
            case FailureRecoveryAction.RepairFirst:
                if (red is null) throw new InvalidOperationException("The red handoff lost its receipt.");
                var evidence = DeliveryFailureEvidence.ForDevelop(red.Run, red.Test, red.Baseline, request.Evidence.Dependency);
                entry = entry with { Request = request with { Evidence = Sanitize(evidence) } };
                Save("repair-pending", "line-guardian", "handoff-recorded");
                var repair = guardian.HandoffRecovery(project, key, red, evidence.Dependency,
                    DeliveryFailureEvidence.Recovery(entry.Request.Evidence));
                return repair is null
                    ? Save("evidence-requested", "line-guardian", "red-evidence-changed")
                    : Save("repair-linked", "line-guardian", "repair-first", repair.Repair);
            case FailureRecoveryAction.ReviewResults:
                if (duplicate && entry.Receipt.Status == "conflict") return entry.Receipt;
                using (var cardAdmission = LeaseEndpoints.TryEnterCardAdmission(card, "retained report recovery", out _))
                {
                    if (cardAdmission is null) return Conflict("recovery-target-busy");
                    var refreshed = FindCard(project, card.TaskKey);
                    if (ReadTarget(refreshed, project).Generation != generation)
                        return Save("superseded", "review-results", "brief-or-attempt-changed");
                    if (attention.Current(card.TaskKey)?.Holder != actor) return Conflict("attention-lease-required");
                    if (reviews.CurrentVerdict(refreshed) is not null)
                        return Save("reviewed", "review-results", "verdict-retained", target.ResultRef);
                    Save("review-running", "review-results", "review-requested", target.ResultRef);
                    var result = await reviews.RunLateAsync(refreshed, project.DisplayName, ct);
                    return result.Ran
                        ? Save("reviewed", "review-results", OperatorCoordinationStore.Redact(result.Reason), target.ResultRef)
                        : Conflict(OperatorCoordinationStore.Redact(result.Reason));
                }
            default:
                throw new InvalidOperationException($"Unknown recovery action {action}.");
        }

        FailureRecoveryReceipt Conflict(string reason) =>
            entry.Receipt.Status == "conflict" && entry.Receipt.Reason == reason
                ? Save("escalated", "project-owner", reason, target.ResultRef)
                : Save("conflict", "review-results", reason, target.ResultRef);

        FailureRecoveryReceipt Save(string status, string owner, string reason, string? reference = null)
            => journal.Save(scope, entry with { Receipt = new(key, generation, status, owner, reason, reference) });
    }

    internal FailureRecoveryReceipt Withdraw(OperatorFamilyScope scope, string key)
    {
        var entry = Read(scope, key);
        using var lease = Lock(scope, entry.Request.Card, entry.Request.Kind);
        entry = Read(scope, key);
        var project = Project(scope);
        var previous = entry.Receipt;
        if (previous.Status is "withdrawn" or "compensation-requested") return previous;
        if (entry.Request.Kind == FailureRecoveryKind.DevelopRed)
        {
            if (previous.Status == "repair-pending")
                guardian.ReconcileRecovery(project, key, entry.Request.Evidence);
            if (guardian.WithdrawRecovery(project, key) is { } withdrawn)
                return journal.Save(scope, entry with { Receipt = previous with { Status = withdrawn.Status,
                    Reason = "guardian-recorded-withdrawal", Reference = withdrawn.Repair } });
        }
        if (Final(previous.Status) || previous.Status == "review-running")
            throw new OperatorAdmissionException(409, "recovery-already-dispatched");
        if (entry.DispatchKey is { } dispatch)
        {
            var card = FindCard(project, entry.Request.Card);
            using var lane = lanes.TryAcquireStrict(card.WatchPath, TimeSpan.Zero)
                ?? throw new OperatorAdmissionException(409, "recovery-target-busy");
            if (WasQueued(card, dispatch) || !mutations.WithdrawDiagnosticIntent(card, dispatch))
                throw new OperatorAdmissionException(409, "diagnostic-already-dispatched");
        }
        return journal.Save(scope, entry with { Receipt = previous with { Status = "withdrawn", Reason = "withdrawn-by-key" } });
    }

    public Task<OperatorEffectFacts?> ReadAsync(OperatorFamilyScope scope, JsonElement arguments, CancellationToken ct)
    {
        if (attention.UsesTaskServer) return Task.FromResult<OperatorEffectFacts?>(null);
        var key = arguments.GetProperty("evidenceRevision").GetString()!;
        var entry = journal.Read(scope, key);
        if (entry is null || entry.Request.Card != arguments.GetProperty("card").GetString())
            return Task.FromResult<OperatorEffectFacts?>(null);
        var project = Project(scope);
        var card = FindCard(project, entry.Request.Card);
        var target = ReadTarget(card, project, entry.DispatchKey);
        var eligible = entry.Receipt.Status == "awaiting-admission" && target.Generation == entry.Receipt.Generation
            && gateway.DecideFailureRecovery(new(entry.Request.Kind, entry.Unchanged,
                true, target.Owner is not null, target.Running, TaskModes.IsReportOnly(card.Mode), false,
                false, HasDelta(entry, target), target.Compatible, target.Remaining == 0))
                == FailureRecoveryAction.RequestDiagnostic;
        return Task.FromResult<OperatorEffectFacts?>(Facts(card, entry, target, eligible));
    }

    public Task<OperatorKeyedResult> ReconcileAsync(OperatorKeyedCommand command, CancellationToken ct)
    {
        var scope = command.Permit.Scope;
        var key = command.Expected.Revision.FactsRevision;
        var entry = Read(scope, key);
        using var lease = journal.TryCard(scope, entry.Request.Card);
        if (lease is null) return Task.FromResult(new OperatorKeyedResult(OperatorKeyedStatus.Unknown));
        return Task.FromResult(Reconcile(scope, key, command, entry));
    }

    public Task<OperatorKeyedResult> ApplyAsync(OperatorKeyedCommand command, OperatorEffectCommit commit, CancellationToken ct)
        => commit((admit, token) => Task.FromResult(ApplyAdmitted(command, admit, token)), ct);

    private OperatorKeyedResult ApplyAdmitted(OperatorKeyedCommand command, OperatorEffectAdmit admit, CancellationToken token)
        {
            var scope = command.Permit.Scope;
            var key = command.Expected.Revision.FactsRevision;
            var entry = Read(scope, key);
            using var lease = journal.TryCard(scope, entry.Request.Card);
            if (lease is null) return new(OperatorKeyedStatus.Unknown);
            entry = Read(scope, key);
            var prior = Reconcile(scope, key, command, entry);
            if (prior.Status != OperatorKeyedStatus.NotApplied || prior.Refusal is not null) return prior;

            var card = FindCard(Project(scope), entry.Request.Card);
            using var cardAdmission = LeaseEndpoints.TryEnterCardAdmission(card, "diagnostic recovery", out _);
            if (cardAdmission is null) return new(OperatorKeyedStatus.Unknown);
            using var lane = lanes.TryAcquireStrict(card.WatchPath, TimeSpan.Zero);
            if (lane is null) return new(OperatorKeyedStatus.Unknown);
            // ReadAsync completes synchronously; the check and the queue write
            // run inside the admission fence.
            return admit(() =>
            {
            var current = ReadAsync(scope, command.Permit.Arguments, token).GetAwaiter().GetResult();
            if (current != command.Expected || current is not { LeaseCurrent: true } ||
                attention.Current(card.TaskKey) != command.Permit.Attention)
                return new(OperatorKeyedStatus.NotApplied, Refusal: "recovery-target-changed");

            card = FindCard(Project(scope), entry.Request.Card);
            entry = entry with { DispatchKey = command.WriteKey };
            journal.Save(scope, entry);
            try
            {
                continuations.QueueDiagnostic(card, entry.Request, command.WriteKey);
                return Reconcile(scope, key, command, entry) is { Status: OperatorKeyedStatus.Applied } queued
                    ? queued : new(OperatorKeyedStatus.Unknown);
            }
            catch (TaskOperationException ex) when (ex.Status == 409)
            {
                // Refusals before any queue write are definitive. A staged
                // intent remains owned by this key until replay or withdrawal.
                var refreshed = FindCard(Project(scope), card.TaskKey);
                if (WasQueued(refreshed, command.WriteKey) || refreshed.PendingIntent?.IntentId == command.WriteKey)
                    return new(OperatorKeyedStatus.Unknown);
                journal.Save(scope, entry with { Receipt = entry.Receipt with
                    { Status = "conflict", Reason = OperatorCoordinationStore.Redact(ex.Message) } });
                return new(OperatorKeyedStatus.NotApplied, Refusal: "diagnostic-queue-conflict");
            }
            }, token);
        }

    private OperatorKeyedResult Reconcile(OperatorFamilyScope scope, string key,
        OperatorKeyedCommand command, FailureRecoveryEntry entry)
    {
        if (entry.Receipt.Status is "withdrawn" or "conflict")
            return new(OperatorKeyedStatus.NotApplied, Refusal: "recovery-closed");
        if (entry.DispatchKey is null) return new(OperatorKeyedStatus.NotApplied);
        if (entry.DispatchKey != command.WriteKey)
            return new(OperatorKeyedStatus.NotApplied, Refusal: "recovery-key-already-owned");
        if (entry.Receipt is { Status: "queued", AppliedAt: { } at })
            return new(OperatorKeyedStatus.Applied, key, at, command.Expected.Revision);

        var card = FindCard(Project(scope), entry.Request.Card);
        if (WasQueued(card, command.WriteKey))
        {
            if (!timeline.ReadAll(card.FolderPath).Any(row => row.Kind == TimelineEventKinds.IntegrationRecoveryQueued &&
                    row.Details?.GetValueOrDefault("diagnosticRecoveryKey") == key) &&
                !timeline.Append(card.FolderPath, TimelineEventKinds.IntegrationRecoveryQueued, TimelineActors.System,
                    "The reviewed diagnostic continuation was queued.",
                    details: new Dictionary<string, string> { ["diagnosticRecoveryKey"] = key }))
                return new(OperatorKeyedStatus.Unknown);
            var receipt = journal.Save(scope, entry with { Receipt = entry.Receipt with
                { Status = "queued", Reason = "diagnostic-queued", AppliedAt = clock.GetUtcNow() } });
            return new(OperatorKeyedStatus.Applied, key, receipt.AppliedAt, command.Expected.Revision);
        }

        // A write can be retried under the same key only while the original
        // attempt and brief still own the target and an uncommitted lane.
        var target = ReadTarget(card, Project(scope), command.WriteKey);
        return target.Generation == entry.Receipt.Generation && target.SettledLane
            ? new(OperatorKeyedStatus.NotApplied) : new(OperatorKeyedStatus.Unknown);
    }

    private bool WasQueued(TaskInfo card, string dispatch) =>
        TaskStateMachine.HasCorrelatedReadyMove(card, dispatch, logger) ||
        timeline.ReadAll(card.FolderPath).Any(row =>
            row.Details?.GetValueOrDefault("operationId") == dispatch ||
            row.Kind == TimelineEventKinds.FollowUpConsumed && row.Details?.GetValueOrDefault("intentId") == dispatch);

    private Target ReadTarget(TaskInfo card, ProjectRecord project, string? dispatch = null)
    {
        var projection = attempts.GetTaskProjection(TaskIdentity.AuthorityKey(card));
        var run = projection.CurrentRunAttempt;
        var subject = ReviewSubjectStore.Read(card.FolderPath);
        var baseRecord = ContinuationBaseStore.Read(card.FolderPath);
        var stagedBase = dispatch is not null && baseRecord?.RecoveryOperation == dispatch ? baseRecord : null;
        var local = run is null ? CompletionContentEvidence.ReadLocalDelivery(card.FolderPath) : null;
        var attempt = run?.AttemptId ?? local?.Id ?? "unavailable";
        var brief = BriefVersionStore.ReadCurrent(card.FolderPath);
        var resultRef = run?.ResultEnvelope?.ImmutableRemoteRef ?? subject?.ImmutableResultRef ?? subject?.ResultRef
            ?? stagedBase?.Ref ?? (TaskModes.IsReportOnly(card.Mode) && run?.State == AttemptLifecycleState.Completed ? attempt : local?.Id);
        var session = card.Mode == TaskModes.Coding ? SessionContinuationLedgerStore.Latest(card.FolderPath) : null;
        var compatible = run?.State == AttemptLifecycleState.Completed &&
            (subject?.RunAttemptId == attempt || stagedBase?.AttemptId == attempt) &&
            session?.AttemptId == attempt && session.TaskKey == TaskIdentity.AuthorityKey(card) &&
            session.CapturedSessionId is { Length: > 0 } && session.CleanContextIdentity is { Length: > 0 } &&
            session.Provider == card.CliType && session.ResultSha == run.ResultSha && session.ResultRef == resultRef &&
            session.Model == card.Model && session.ThinkingLevel == card.ThinkingLevel;
        var running = card.State == TaskStates.Progress || run?.State is AttemptLifecycleState.Pending or AttemptLifecycleState.Leased;
        var settledLane = card.State is TaskStates.HumanReview or TaskStates.Escalated;
        var isolated = isolation.Find(card);
        var batch = batchMembers.Find(card, TaskStates.Ready);
        var integrationLease = integration.Peek(project.DisplayName, card.IntegrationBranch ?? "develop").Lease;
        var integrating = integrationLease?.TaskKey == TaskIdentity.AuthorityKey(card) || integrationLease?.TaskKey == card.TaskKey;
        var integrationRecovery = baseRecord?.RetainUntilIntegrated == true
            || SessionContinuationLedgerStore.PeekDelta(card.FolderPath) is not null;
        var expiredClaim = run is { State: AttemptLifecycleState.Leased, Lease: { } lease }
            && lease.ExpiresAt <= clock.GetUtcNow().UtcDateTime;
        var otherPending = card.PendingIntent is { } pending && pending.IntentId != dispatch;
        var review = projection.CurrentReviewAttempt;
        var owner = isolated is not null || batch is not null ? "batch-isolation"
            : integrating || integrationRecovery ? "integration-recovery"
            : card.WaitingForEngineDecision ? "orchestration-engine"
            : otherPending ? "pending-follow-up"
            : card.State == TaskStates.AutoReview || review?.State is AttemptLifecycleState.Pending or AttemptLifecycleState.Leased
                ? "review-pipeline" : null;
        var workspace = configuration["TaskRepository"] ?? "";
        var rows = timeline.ReadAll(card.FolderPath);
        var budget = CardRoundBudget.Evaluate(ReviewDecisionLog.ReadAll(workspace, project.DisplayName), rows,
            card.Id, CardRoundBudget.ResolveAllowed(configuration));
        return new(attempt, Generation(TaskIdentity.AuthorityKey(card), attempt, brief), resultRef, run?.ResultSha ?? local?.Sha,
            running, expiredClaim, settledLane, compatible && settledLane, owner,
            isolated?.FlightId ?? batch?.BatchId ?? (integrating ? integrationLease?.LeaseId : null)
                ?? (integrationRecovery ? baseRecord?.Ref : null)
                ?? (otherPending ? card.PendingIntent?.IntentId : review?.AttemptId),
            Math.Max(0, budget.Allowed - budget.Used), run?.LastFence ?? 0, run?.AuthorityEpoch ?? 0,
            OperatorAdmissionJournal.Digest(new { card.State, card.CliType, card.Model, card.ThinkingLevel, brief, resultRef }));
    }

    private static OperatorEffectFacts Facts(TaskInfo card, FailureRecoveryEntry entry, Target target, bool eligible) =>
        new(new(target.Generation, OperatorAdmissionJournal.Digest(new { target.Revision, entry.Request }),
            entry.Receipt.Key, target.Attempt, target.Fence, target.Epoch), TaskIdentity.AuthorityKey(card), null,
            target.Attempt, eligible, target.Remaining, "none", target.Owner is not null);

    private static bool SameFailure(FailureRecoveryRequest earlier, FailureRecoveryRequest current) =>
        earlier.Kind == current.Kind && earlier.Evidence.Command == current.Evidence.Command
        && earlier.Evidence.Test == current.Evidence.Test && earlier.Evidence.Error == current.Evidence.Error;

    private static bool HasDelta(FailureRecoveryEntry entry, Target target)
    {
        var request = entry.Request;
        return target.ResultRef is not null && request.Evidence.ResultRef == target.ResultRef
            && ReviewSubjectStore.IsValidResultSha(target.ResultSha)
            && string.Equals(request.Evidence.TestedSha, target.ResultSha, StringComparison.OrdinalIgnoreCase)
            && (!string.IsNullOrWhiteSpace(request.Question) &&
                !string.Equals(request.Question.Trim(), request.Evidence.Error?.Trim(), StringComparison.Ordinal)
                || entry.EvidenceChanged && !string.IsNullOrWhiteSpace(request.Evidence.Command) &&
                    !string.IsNullOrWhiteSpace(request.Evidence.Error));
    }

    private static string Generation(string card, string attempt, string brief) =>
        OperatorAdmissionJournal.Digest(new { card, attempt, brief });

    private static bool Final(string status) =>
        status is "withdrawn" or "compensation-requested" or "superseded" or "escalated" or "reviewed" or "queued" or "repair-linked";

    private FailureRecoveryEntry Read(OperatorFamilyScope scope, string key) =>
        journal.Read(scope, key) ?? throw new OperatorAdmissionException(404, "recovery-key-not-found");

    private FileStream Lock(OperatorFamilyScope scope, string card, FailureRecoveryKind kind) =>
        journal.TryCard(scope, kind == FailureRecoveryKind.DevelopRed ? "develop" : card)
        ?? throw new OperatorAdmissionException(409, "recovery-target-busy");

    private ProjectRecord Project(OperatorFamilyScope scope) =>
        projects.FindByIdOrDisplayName(scope.Project) is { } project && project.WorkspaceId == scope.Workspace && !project.Archived
            ? project : throw new OperatorAdmissionException(404, "recovery-project-not-found");

    private TaskInfo FindCard(ProjectRecord project, string key) =>
        scanner.FindJob(key, project.StorageLocation) is { } card && (card.TaskKey == key || TaskIdentity.AuthorityKey(card) == key) &&
            WatchPathComparison.PathsEqual(card.WatchPath, project.StorageLocation)
            ? card : throw new OperatorAdmissionException(404, "recovery-card-not-found");

    private static void Validate(FailureRecoveryRequest request)
    {
        if (request.Evidence is null || !Enum.IsDefined(request.Kind) ||
            !new[] { request.Card, request.Attempt, request.Brief, request.Fingerprint, request.Receipt }
                .All(OperatorFamilyCatalog.Identity) || request.Evidence.Dependency is { } dep && !OperatorFamilyCatalog.Identity(dep))
            throw new OperatorAdmissionException(400, "invalid-recovery-observation");
    }

    private static FailureRecoveryRequest Sanitize(FailureRecoveryRequest request) =>
        request with { Evidence = Sanitize(request.Evidence), Question = Safe(request.Question) };

    private static FailureRecoveryEvidence Sanitize(FailureRecoveryEvidence value) =>
        new(Safe(value.TestedSha), Safe(value.Command), Safe(value.Test), Safe(value.Error), Safe(value.Baseline),
            Safe(value.Envelope), Safe(value.ResultRef), Safe(value.Confidence), Safe(value.Dependency));

    private static string? Safe(string? value)
    {
        if (value is null) return null;
        var safe = OperatorCoordinationStore.Redact(value);
        return safe[..Math.Min(safe.Length, 4096)];
    }

    private sealed record Target(string Attempt, string Generation, string? ResultRef, string? ResultSha,
        bool Running, bool ExpiredClaim, bool SettledLane, bool Compatible, string? Owner, string? OwnerReference, int Remaining,
        long Fence, long Epoch, string Revision);
}
