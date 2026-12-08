using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

public static class ProjectDefinitionCompatibilityPolicy
{
    public static bool ParksPrelaunchRelease(string? outcome)
        => outcome == ProjectDefinitionIssueText.Incompatibility;

    /// <summary>
    /// AGT-4822: the card's own branch carries an invalid definition and no
    /// valid integration target definition could stand in. The card is parked
    /// at once as a delivery defect; the runner-environment budget is not spent.
    /// </summary>
    public static bool ParksCardDefinitionRelease(string? outcome)
        => outcome == ProjectDefinitionIssueText.CardDefinitionInvalid;

    public static bool ParksReviewRefusal(IReadOnlyList<ProjectDefinitionIssue> issues, int priorReissues, int maxReissues)
        => issues.Any(ProjectDefinitionIssueText.IsCompatibilityIssue) || priorReissues >= maxReissues;
}
