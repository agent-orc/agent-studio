using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>Task Server facts about the attempts a coding runner still holds.</summary>
public sealed record CodingRoleRemovalFacts(int LiveAttempts, int ProcessUnknownAttempts, int UnsettledResults)
{
    public bool Settled => LiveAttempts == 0 && ProcessUnknownAttempts == 0 && UnsettledResults == 0;
}

public enum CodingRoleRevocationAction
{
    /// <summary>Revoke now; graceful drain reached zero.</summary>
    Revoke,

    /// <summary>Fence the remaining attempts, then revoke in the same transaction.</summary>
    FenceAndRevoke,

    /// <summary>Authority was already revoked; a retry changes nothing.</summary>
    AlreadyRevoked,

    Refused,
}

public sealed record CodingRoleRevocationDecision(CodingRoleRevocationAction Action, string? Code, string? Message);

/// <summary>
/// H9 decision D4 A. A coding role is drained gracefully, durable results are
/// settled, then the owner revokes and records cleanup. An emergency revoke
/// fences immediately. Every step is safe to repeat.
/// </summary>
public static class CodingRoleRemovalPolicy
{
    public static readonly TimeSpan DefaultDrainDeadline = TimeSpan.FromMinutes(30);
    public const int MinimumDrainDeadlineMinutes = 5;
    public const int MaximumDrainDeadlineMinutes = 240;

    public static string? ValidateDrainDeadline(int? minutes)
        => minutes is null or (>= MinimumDrainDeadlineMinutes and <= MaximumDrainDeadlineMinutes)
            ? null
            : $"Drain deadline must be between {MinimumDrainDeadlineMinutes} and {MaximumDrainDeadlineMinutes} minutes.";

    /// <summary>
    /// A passed deadline only asks the owner to wait or choose the emergency
    /// path. It never releases or discards a run by itself.
    /// </summary>
    public static bool DrainDeadlinePassed(DateTime deadline, DateTime now) => now >= deadline;

    public static CodingRoleRevocationDecision DecideRevocation(string? state, string mode, CodingRoleRemovalFacts facts)
    {
        if (state is CodingRoleRemovalStates.CleanupPending or CodingRoleRemovalStates.Completed)
            return new(CodingRoleRevocationAction.AlreadyRevoked, null, null);
        if (mode == CodingRoleRemovalModes.Emergency)
            return new(CodingRoleRevocationAction.FenceAndRevoke, null, null);
        if (mode != CodingRoleRemovalModes.Graceful)
            return new(CodingRoleRevocationAction.Refused, "invalid-removal-mode", "Mode must be graceful or emergency.");
        if (state is null)
            return new(CodingRoleRevocationAction.Refused, "coding-role-drain-required",
                "Drain the coding role before a graceful revoke, or choose the emergency revoke.");
        if (!facts.Settled)
            return new(CodingRoleRevocationAction.Refused, "coding-role-not-settled",
                $"The coding role still holds {facts.LiveAttempts} live and {facts.ProcessUnknownAttempts} process-unknown attempts "
                + $"and {facts.UnsettledResults} unsettled results. Wait, or choose the emergency revoke.");
        return new(CodingRoleRevocationAction.Revoke, null, null);
    }

    /// <summary>Returns a refusal code and message, or null when the receipt may be recorded.</summary>
    public static (string Code, string Message)? ValidateReceipt(
        string state, string kind, string outcome, string? currentOutcome, int outstandingAttemptCredentials)
    {
        if (!CodingRoleRemovalReceiptKinds.Cleanup.Contains(kind, StringComparer.Ordinal))
            return ("invalid-receipt-kind", "Receipt kind must be upstream-credential, provider-sign-out or host-file-deletion.");
        if (outcome is not (CodingRoleRemovalReceiptOutcomes.Recorded or CodingRoleRemovalReceiptOutcomes.NotApplicable
            or CodingRoleRemovalReceiptOutcomes.Unreachable))
            return ("invalid-receipt-outcome", "Receipt outcome must be recorded, not-applicable or unreachable.");
        if (state == CodingRoleRemovalStates.Draining)
            return ("coding-role-not-revoked", "Revoke the coding role before recording cleanup.");
        if (kind == CodingRoleRemovalReceiptKinds.HostFileDeletion && outcome == CodingRoleRemovalReceiptOutcomes.NotApplicable)
            return ("host-deletion-required",
                "Only the reachable host can confirm file deletion; record unreachable while it is offline.");
        if (CodingRoleRemovalReceiptOutcomes.IsTerminal(currentOutcome) && currentOutcome != outcome)
            return ("receipt-already-recorded", $"The {kind} receipt is already {currentOutcome}.");
        if (kind == CodingRoleRemovalReceiptKinds.UpstreamCredential
            && CodingRoleRemovalReceiptOutcomes.IsTerminal(outcome) && outstandingAttemptCredentials > 0)
            return ("attempt-credentials-outstanding",
                $"{outstandingAttemptCredentials} attempt credentials of this role still await issuer revocation.");
        return null;
    }

    public static string StateAfterReceipts(IReadOnlyDictionary<string, string> outcomes)
        => CodingRoleRemovalReceiptKinds.Cleanup.All(kind =>
               outcomes.TryGetValue(kind, out var outcome) && CodingRoleRemovalReceiptOutcomes.IsTerminal(outcome))
            ? CodingRoleRemovalStates.Completed
            : CodingRoleRemovalStates.CleanupPending;
}
