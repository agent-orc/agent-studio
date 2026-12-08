using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

public static class ProjectDefinitionCompatibilityPolicy
{
    public static bool ParksPrelaunchRelease(string? outcome)
        => outcome == ProjectDefinitionIssueText.Incompatibility;

    public static bool ParksReviewRefusal(IReadOnlyList<ProjectDefinitionIssue> issues, int priorReissues, int maxReissues)
        => issues.Any(ProjectDefinitionIssueText.IsCompatibilityIssue) || priorReissues >= maxReissues;
}
