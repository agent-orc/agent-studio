using AgentStudio.Shared;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>Assignment research runs under its occurrence claim while the card stays in Backlog.</summary>
public static class AssignmentCardPolicy
{
    public const string Refusal = "Assignment cards use the installation research runner. Submit research evidence to Human Review.";
    public const string SourcePrefix = "installation-persona:assignment/";

    public static bool IsAssignment(string creationSource) =>
        creationSource.StartsWith(SourcePrefix, StringComparison.OrdinalIgnoreCase)
        || creationSource.StartsWith("installation-team-member:assignment/", StringComparison.OrdinalIgnoreCase);

    public static int OutputLimit(long remainingTokens, decimal remainingUsd, long inputTokens,
        decimal inputUsd, decimal outputUsdPerMillion, int maximumOutput)
    {
        if (inputTokens <= 0 || inputTokens >= remainingTokens || remainingUsd < inputUsd
            || outputUsdPerMillion < 0) return 0;
        var tokens = Math.Min(remainingTokens - inputTokens, maximumOutput);
        return (int)(outputUsdPerMillion == 0 ? tokens
            : Math.Min(tokens, decimal.Floor((remainingUsd - inputUsd) * 1_000_000 / outputUsdPerMillion)));
    }

    public static bool AllowsLane(string creationSource, string targetState) =>
        !IsAssignment(creationSource)
        || targetState is TaskStates.Backlog or TaskStates.HumanReview or TaskStates.Completed or TaskStates.Archive;
}
