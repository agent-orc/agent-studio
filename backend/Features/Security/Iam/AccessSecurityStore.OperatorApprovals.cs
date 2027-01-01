namespace AgentStudio.Security;

/// <summary>
/// Owner approval of operator requests (security model SM-5, decision SM-D8
/// option A, revised by the Owner decision of 06.12.2026, AGT-4747). The
/// policy step opens an approval request for a request whose confirmation
/// level is <c>click</c> or <c>second-factor</c>; only an active Owner
/// approves or rejects it, a <c>second-factor</c> request after a fresh
/// step-up, and the deciding actor is the Owner's session user. An operator
/// token's request binds the token id where a session's binds the session id. An approved
/// request runs once, from the same session, with the same parameter digest,
/// within 15 minutes; its result is recorded against the approval. Disabling
/// the agent or revoking the session cancels its open approvals. Every change
/// goes to the IAM audit.
/// </summary>
public sealed partial class AccessSecurityStore
{
    /// <summary>Open (pending or approved) requests one session may hold, so an agent cannot flood the Owner.</summary>
    public const int MaxOpenApprovalsPerSession = 20;
    private const int MaxApprovalNoteLength = 500;
    /// <summary>Settled approvals are kept this long for the Owner's review, then dropped from the identity store.</summary>
    private static readonly TimeSpan ApprovalRetention = TimeSpan.FromDays(30);

    public IReadOnlyList<OperatorApproval> ListOperatorApprovals(string? principalId = null)
    {
        lock (_gate)
            return StateLocked().OperatorApprovals
                .Where(approval => principalId is null || approval.PrincipalId == principalId)
                .OrderByDescending(approval => approval.RequestedAt).ThenBy(approval => approval.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Opens an approval request for a T2 request, or answers the open request
    /// of the same session for the same operation and digest, so a retried
    /// request does not ask the Owner twice.
    /// </summary>
    public (OperatorApproval Approval, bool Created) RequestOperatorApproval(OperatorApprovalRequestFacts facts)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            var now = Now;
            var existing = next.OperatorApprovals.FirstOrDefault(approval => approval.SessionId == facts.SessionId
                && approval.PrincipalId == facts.PrincipalId && approval.OperationId == facts.Operation.Id
                && approval.ParameterDigest == facts.ParameterDigest
                && OperatorApprovalPolicy.State(approval, now) == OperatorApprovalStates.Pending);
            if (existing is not null) return (existing, false);
            if (next.OperatorApprovals.Count(approval => approval.SessionId == facts.SessionId
                    && OperatorApprovalPolicy.IsOpen(approval, now)) >= MaxOpenApprovalsPerSession)
                throw new SecurityOperationException(429, "approval-queue-full",
                    $"This session already has {MaxOpenApprovalsPerSession} open approval requests. Wait for the Owner's decisions.");
            next.OperatorApprovals.RemoveAll(approval => !OperatorApprovalPolicy.IsOpen(approval, now)
                                                         && approval.RequestedAt < now - ApprovalRetention);
            var created = new OperatorApproval
            {
                Id = "apr_" + Guid.NewGuid().ToString("N"), PrincipalId = facts.PrincipalId, SessionId = facts.SessionId,
                Actor = facts.Actor, DelegatedBy = facts.DelegatedBy, OperationId = facts.Operation.Id, Tier = facts.Operation.Tier,
                Method = facts.Method, Path = facts.Path, Query = facts.Query, Parameters = facts.Parameters,
                ParameterDigest = facts.ParameterDigest, Target = facts.Target, InstructionSource = facts.InstructionSource,
                Reason = facts.Reason, RequestedAt = now, ExpiresAt = now + OperatorApprovalPolicy.Lifetime,
                Level = OperatorConfirmationLevels.Normalize(facts.Level),
            };
            next.OperatorApprovals.Add(created);
            SaveLocked(next);
            AppendIamAudit(facts.Actor, "operator-approval.request", "operator-approval", created.Id, new
            {
                created.PrincipalId, created.SessionId, operation = created.OperationId, created.Method, created.Path, created.Query,
                created.ParameterDigest, created.Target, created.InstructionSource, created.Reason, created.ExpiresAt, created.Level,
            });
            return (created, true);
        }
    }

    /// <summary>
    /// Records the Owner's decision. The actor is <paramref name="owner"/>, the
    /// authenticated session's user; the request body carries only a note.
    /// </summary>
    public OperatorApproval DecideOperatorApproval(string approvalId, bool approve, DecideOperatorApprovalRequest request, HumanPrincipal owner)
    {
        var note = ValidateApprovalNote(request.Note);
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, owner);
            var approval = next.OperatorApprovals.FirstOrDefault(candidate => candidate.Id == approvalId)
                ?? throw new SecurityOperationException(404, OperatorApprovalReasons.NotFound, "Approval request not found.");
            var now = Now;
            if (OperatorApprovalPolicy.DecideRefusal(approval, now) is { } refusal)
                throw new SecurityOperationException(409, refusal, DecideRefusalMessage(refusal));
            // AGT-4747: a click request is decided with a click; a second-factor request, or one
            // whose operation the Owner has since raised to second-factor, needs a fresh step-up.
            var level = DecisionLevelLocked(next, approval);
            var sensitive = approve && ConfirmingDevicePolicy.ProtectsOperation(approval.OperationId) && OwnerProtectionLocked(owner);
            if (level == OperatorConfirmationLevels.SecondFactor || sensitive)
                ConsumeStepUpLocked(next, owner, StepUpActions.OperatorApprovalDecide, "Verify a second factor before deciding an approval request.", sensitive, operation: ConfirmationDetails(approval));
            var decided = DecideLocked(next, approval, approve, note, owner, now);
            SaveLocked(next);
            AuditDecision(owner, decided, approve, level, bulkSize: null);
            return decided;
        }
    }

    /// <summary>Requests one bulk decision may name; more than every session's open requests together is a malformed body.</summary>
    public const int MaxBulkApprovalDecisions = 100;

    /// <summary>
    /// Decides several waiting requests at once (AGT-4748). Each request is
    /// checked first; one that is no longer waiting is answered with its
    /// refusal and the others are decided. If any request to decide is at
    /// <c>second-factor</c>, one fresh step-up covers the whole decision and is
    /// spent once; without it nothing is decided. Every decision goes to the
    /// IAM audit on its own.
    /// </summary>
    public IReadOnlyList<OperatorApprovalDecisionOutcome> DecideOperatorApprovals(
        DecideOperatorApprovalsRequest request, HumanPrincipal owner)
    {
        var items = request.Items ?? [];
        if (request.Approve is not { } approve)
            throw new SecurityOperationException(400, "invalid-approval-decisions", "Say whether to approve or reject the requests.");
        if (items.Count == 0 || items.Count > MaxBulkApprovalDecisions)
            throw new SecurityOperationException(400, "invalid-approval-decisions",
                $"Name 1 to {MaxBulkApprovalDecisions} approval requests.");
        if (items.Any(item => string.IsNullOrWhiteSpace(item.Id)))
            throw new SecurityOperationException(400, "invalid-approval-decisions", "Every item names an approval request.");
        if (items.GroupBy(item => item.Id).FirstOrDefault(group => group.Count() > 1) is { } duplicate)
            throw new SecurityOperationException(400, "duplicate-approval-decision", $"'{duplicate.Key}' is named more than once.");
        var notes = items.ToDictionary(item => item.Id!, item => ValidateApprovalNote(item.Note), StringComparer.Ordinal);
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, owner);
            var now = Now;
            var outcomes = new OperatorApprovalDecisionOutcome[items.Count];
            var decidable = new List<(int Index, OperatorApproval Approval, string Level)>();
            for (var index = 0; index < items.Count; index++)
            {
                var id = items[index].Id!;
                var approval = next.OperatorApprovals.FirstOrDefault(candidate => candidate.Id == id);
                var refusal = approval is null ? OperatorApprovalReasons.NotFound : OperatorApprovalPolicy.DecideRefusal(approval, now);
                if (refusal is not null)
                    outcomes[index] = new OperatorApprovalDecisionOutcome(id, null, refusal,
                        approval is null ? "Approval request not found." : DecideRefusalMessage(refusal));
                else
                    decidable.Add((index, approval!, DecisionLevelLocked(next, approval!)));
            }
            if (decidable.Count == 0) return outcomes;
            var sensitive = approve && decidable.Any(item => ConfirmingDevicePolicy.ProtectsOperation(item.Approval.OperationId))
                && OwnerProtectionLocked(owner);
            if (sensitive || decidable.Any(item => item.Level == OperatorConfirmationLevels.SecondFactor))
                ConsumeStepUpLocked(next, owner, StepUpActions.OperatorApprovalDecide, "Verify a second factor before deciding these approval requests.",
                    sensitive, operation: string.Join("\n", decidable.Select(item => ConfirmationDetails(item.Approval))));
            var decided = decidable.Select(item =>
                (item.Index, Approval: DecideLocked(next, item.Approval, approve, notes[item.Approval.Id], owner, now), item.Level)).ToList();
            SaveLocked(next);
            foreach (var (index, approval, level) in decided)
            {
                AuditDecision(owner, approval, approve, level, bulkSize: decided.Count);
                outcomes[index] = new OperatorApprovalDecisionOutcome(approval.Id, approval, null, null);
            }
            return outcomes;
        }
    }

    private static string ConfirmationDetails(OperatorApproval approval)
        => $"{approval.OperationId} · {approval.Method} {approval.Path}{approval.Query} {approval.Parameters} ({approval.ParameterDigest})";

    private void RequireActiveOwnerLocked(SecurityState state, HumanPrincipal owner)
    {
        if (!ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(owner.User.Id))
            throw new SecurityOperationException(403, "owner-required", "Only the Owner approves or rejects operator requests.");
    }

    private static string DecideRefusalMessage(string refusal) => refusal switch
    {
        OperatorApprovalReasons.Expired => "This request was not decided within 15 minutes. The agent must ask again.",
        OperatorApprovalReasons.Cancelled => "This request was cancelled.",
        _ => "This request is already decided.",
    };

    /// <summary>Records one decision in <paramref name="state"/>; the caller checked it, spent any step-up, saves and audits.</summary>
    private static OperatorApproval DecideLocked(SecurityState state, OperatorApproval approval, bool approve, string? note,
        HumanPrincipal owner, DateTime now)
    {
        var decided = approval with
        {
            Approved = approve, DecidedBy = owner.User.Id, DecidedAt = now, DecisionNote = note,
            ApprovalExpiresAt = approve ? now + OperatorApprovalPolicy.Lifetime : null,
        };
        state.OperatorApprovals[state.OperatorApprovals.IndexOf(approval)] = decided;
        return decided;
    }

    /// <summary>A bulk decision adds the number of requests it decided; a single decision keeps its audit shape.</summary>
    private void AuditDecision(HumanPrincipal owner, OperatorApproval decided, bool approve, string level, int? bulkSize)
    {
        object details = bulkSize is { } count
            ? new { decided.PrincipalId, decided.SessionId, operation = decided.OperationId, decided.ParameterDigest,
                decided.DecisionNote, decided.ApprovalExpiresAt, level, bulkSize = count }
            : new { decided.PrincipalId, decided.SessionId, operation = decided.OperationId, decided.ParameterDigest,
                decided.DecisionNote, decided.ApprovalExpiresAt, level };
        AppendIamAudit(owner.User.Id, approve ? "operator-approval.approve" : "operator-approval.reject", "operator-approval",
            decided.Id, details);
    }

    /// <summary>
    /// Decides whether a T2 request may run under an approval and, when it
    /// may and <paramref name="consume"/> is set, marks the approval used in
    /// the same lock, so a replay or a concurrent second request finds it used.
    /// Without <paramref name="consume"/> it only answers, so the policy step
    /// can refuse a replayed, changed, or expired request before it resolves
    /// the target.
    /// </summary>
    public OperatorPolicyDecision RedeemOperatorApproval(
        string approvalId, string principalId, string sessionId, OperatorOperation operation, string parameterDigest, bool consume = true)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var now = Now;
            var approval = state.OperatorApprovals.FirstOrDefault(candidate => candidate.Id == approvalId);
            var refusal = OperatorApprovalPolicy.RedeemRefusal(approval, principalId, sessionId, operation.Id, parameterDigest, now);
            if (refusal is not null)
                return OperatorPolicyDecision.Refuse(refusal, operation, OperatorApprovalPolicy.RefusalMessage(refusal, operation))
                    with { ApprovalId = refusal == OperatorApprovalReasons.NotFound ? null : approval!.Id };
            if (!consume) return OperatorPolicyDecision.AdmitApproved(operation, approval!.Id, approval.DecidedBy);
            state.OperatorApprovals[state.OperatorApprovals.IndexOf(approval!)] = approval! with { UsedAt = now };
            SaveLocked(state);
            return OperatorPolicyDecision.AdmitApproved(operation, approval!.Id, approval.DecidedBy);
        }
    }

    /// <summary>Records the answer of the request an approval admitted; the first result stands.</summary>
    public void RecordOperatorApprovalResult(string approvalId, int status)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var approval = state.OperatorApprovals.FirstOrDefault(candidate => candidate.Id == approvalId);
            if (approval is null || approval.ResultAt is not null) return;
            var recorded = approval with { ResultStatus = status, ResultAt = Now };
            state.OperatorApprovals[state.OperatorApprovals.IndexOf(approval)] = recorded;
            SaveLocked(state);
            AppendIamAudit(approval.Actor, "operator-approval.execute", "operator-approval", approvalId,
                new { recorded.PrincipalId, recorded.SessionId, operation = recorded.OperationId, recorded.ParameterDigest, status });
        }
    }

    /// <summary>
    /// The level the Owner decides an approval at: the level it waited at or
    /// the operation's current level, whichever is stricter. A record from
    /// before the levels is decided with a second factor.
    /// </summary>
    private static string DecisionLevelLocked(SecurityState state, OperatorApproval approval)
        => OperatorConfirmationLevels.Stricter(approval.Level, ConfirmationLevelLocked(state, approval.OperationId));

    /// <summary>A principal's own approval request, for its CLI to wait on; <c>null</c> when it is not this principal's.</summary>
    public OperatorOwnApprovalView? OwnOperatorApproval(string approvalId, string principalId, string sessionId)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var approval = state.OperatorApprovals.FirstOrDefault(candidate => candidate.Id == approvalId
                && candidate.PrincipalId == principalId && candidate.SessionId == sessionId);
            return approval is null ? null : new OperatorOwnApprovalView(approval.Id, approval.OperationId,
                DecisionLevelLocked(state, approval), OperatorApprovalPolicy.State(approval, Now), OperatorApprovalLinks.Relative(approval.Id),
                approval.RequestedAt, approval.ExpiresAt, approval.DecidedBy, approval.DecidedAt, approval.DecisionNote,
                approval.ApprovalExpiresAt);
        }
    }

    public OperatorApprovalResponse ToOperatorApprovalResponse(OperatorApproval approval)
    {
        string? name;
        string level;
        lock (_gate)
        {
            var state = StateLocked();
            name = state.ServiceAccounts.FirstOrDefault(account => account.Id == approval.PrincipalId)?.Name;
            level = DecisionLevelLocked(state, approval);
        }
        return new OperatorApprovalResponse(approval.Id, approval.PrincipalId, name, approval.SessionId, approval.Actor,
            approval.DelegatedBy, approval.OperationId, OperatorOperationCatalog.Find(approval.OperationId)?.Title ?? approval.OperationId,
            approval.Tier, approval.Method, approval.Path, approval.Query, approval.Parameters, approval.ParameterDigest, approval.Target,
            approval.InstructionSource, approval.Reason, approval.RequestedAt, approval.ExpiresAt,
            OperatorApprovalPolicy.State(approval, Now), approval.DecidedBy, approval.DecidedAt, approval.DecisionNote,
            approval.ApprovalExpiresAt, approval.UsedAt, approval.ResultStatus, approval.CancelledAt, approval.CancelReason)
        { Level = level, Explanation = OperatorApprovalExplainer.Explain(approval) };
    }

    internal const string AcceptanceWithdrawalReason = "unsigned acceptance exception withdrawn";

    internal bool WithdrawPendingAcceptanceApproval(string id, string actor)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            var approval = next.OperatorApprovals.FirstOrDefault(candidate => candidate.Id == id);
            if (approval?.OperationId != OperatorOperationIds.CardAcceptOverride) return false;
            if (approval.CancelReason == AcceptanceWithdrawalReason) return true;
            if (OperatorApprovalPolicy.State(approval, Now) != OperatorApprovalStates.Pending) return false;
            var cancelled = CancelOpenApprovalsLocked(next, candidate => candidate.Id == id, Now, AcceptanceWithdrawalReason);
            SaveLocked(next);
            AuditCancelledApprovals(actor, cancelled);
            return true;
        }
    }

    /// <summary>Cancels every open approval <paramref name="match"/> selects; the caller saves and audits.</summary>
    internal static List<OperatorApproval> CancelOpenApprovalsLocked(
        SecurityState state, Func<OperatorApproval, bool> match, DateTime now, string reason)
    {
        var cancelled = new List<OperatorApproval>();
        for (var index = 0; index < state.OperatorApprovals.Count; index++)
        {
            var approval = state.OperatorApprovals[index];
            if (!match(approval) || !OperatorApprovalPolicy.IsOpen(approval, now)) continue;
            state.OperatorApprovals[index] = approval with { CancelledAt = now, CancelReason = reason };
            cancelled.Add(state.OperatorApprovals[index]);
        }
        return cancelled;
    }

    private void AuditCancelledApprovals(string? actingUserId, IEnumerable<OperatorApproval> cancelled)
    {
        foreach (var approval in cancelled)
            AppendIamAudit(actingUserId, "operator-approval.cancel", "operator-approval", approval.Id,
                new { approval.PrincipalId, approval.SessionId, approval.CancelReason });
    }

    private static string? ValidateApprovalNote(string? note)
    {
        var value = note?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length > MaxApprovalNoteLength)
            throw new SecurityOperationException(400, "invalid-note", $"A note has at most {MaxApprovalNoteLength} characters.");
        return value;
    }
}
