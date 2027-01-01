namespace AgentStudio.Goals;

/// <summary>The retrospective milestone a reached goal milestone proposes (AGT-5279, owner decision E2).</summary>
public sealed record GoalChronicleRequest(string Name, string SourceRef, string Story, string ProposedBy);

/// <summary>The chronicle milestone id, or the refusal that kept the proposal from being made.</summary>
public sealed record GoalChronicleResult(string? MilestoneId, string? Error = null, string? Message = null);

/// <summary>
/// Proposes the chronicle milestone of a reached goal milestone with source kind <c>goal</c>.
/// A milestone that already stands for the same source reference is returned instead of a second one.
/// </summary>
public interface IGoalChronicle
{
    GoalChronicleResult Propose(string projectName, GoalChronicleRequest request);
}
