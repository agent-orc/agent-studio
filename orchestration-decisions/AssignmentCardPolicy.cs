using AgentStudio.Shared;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>Until task attempts carry a persona usage envelope, an assignment card can receive
/// external evidence and human review without entering a metered execution lane.</summary>
public static class AssignmentCardPolicy
{
    public const string Refusal = "Automated execution is unavailable for assignment cards. Submit externally produced evidence for Human Review.";
    public const string SourcePrefix = "installation-persona:assignment/";

    public static bool IsAssignment(string creationSource) =>
        creationSource.StartsWith(SourcePrefix, StringComparison.OrdinalIgnoreCase);

    public static bool AllowsLane(string creationSource, string targetState) =>
        !IsAssignment(creationSource)
        || targetState is TaskStates.Backlog or TaskStates.HumanReview or TaskStates.Completed or TaskStates.Archive;
}
