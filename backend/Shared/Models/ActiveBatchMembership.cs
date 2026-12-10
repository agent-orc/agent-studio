namespace AgentStudio.Shared;

/// <summary>The active batch an Auto Review card is a member of, named on the refusal.</summary>
public sealed record ActiveBatchMembership(
    string Project, string TaskKey, string BatchId, BatchPhase Phase, IReadOnlyList<string> OtherMembers)
{
    public string PhaseName => Phase.ToString().ToLowerInvariant();
}
