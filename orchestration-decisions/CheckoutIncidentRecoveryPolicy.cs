namespace AgentStudio.OrchestrationDecisions;

public sealed record CheckoutIncidentLaneChange(
    string? Actor, string? From, string? To, string? Cause, string? Reason, DateTime AtUtc);

public sealed record CheckoutIncidentRecoveryFacts(
    string Project, string State, CheckoutIncidentLaneChange? LastMove,
    CheckoutIncidentLaneChange? PreviousAcceptance, DateTime? ReviewCompletedAtUtc);

/// <summary>Admission for restoring an existing acceptance lost during the December 22 checkout incident.</summary>
public static class CheckoutIncidentRecoveryPolicy
{
    public static bool IsCandidate(string project, string state)
        => state == TaskStates.HumanReview
            && string.Equals(project, "Coding Agent Runner", StringComparison.OrdinalIgnoreCase);

    public static bool Matches(CheckoutIncidentRecoveryFacts facts)
    {
        if (!IsCandidate(facts.Project, facts.State) ||
            facts.LastMove is not { } move || facts.PreviousAcceptance is not { } acceptance)
            return false;

        return move.Actor == "system"
            && move.From == TaskStates.Completed
            && move.To == TaskStates.HumanReview
            && move.Cause == "acceptance-integration-failed"
            && move.AtUtc >= new DateTime(2026, 12, 22, 12, 15, 0, DateTimeKind.Utc)
            && move.AtUtc <= new DateTime(2026, 12, 22, 12, 36, 0, DateTimeKind.Utc)
            && move.Reason?.Contains("diverged from origin", StringComparison.Ordinal) == true
            && move.Reason.Contains("a645c0e", StringComparison.Ordinal)
            && acceptance.To == TaskStates.Completed
            && !string.IsNullOrWhiteSpace(acceptance.Actor)
            && acceptance.AtUtc != default && acceptance.AtUtc <= move.AtUtc
            && (facts.ReviewCompletedAtUtc is null || facts.ReviewCompletedAtUtc <= acceptance.AtUtc);
    }
}
