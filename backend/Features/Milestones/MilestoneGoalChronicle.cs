using AgentStudio.Goals;

namespace AgentStudio.Milestones;

/// <summary>
/// The milestone side of a reached goal milestone (AGT-5279): a proposal with source kind
/// <c>goal</c> at the project repository's head. A proposed or confirmed milestone for the
/// same source reference is reused, so a repeated reach does not propose twice.
/// </summary>
internal sealed class MilestoneGoalChronicle(MilestoneService milestones) : IGoalChronicle
{
    public GoalChronicleResult Propose(string projectName, GoalChronicleRequest request)
    {
        var result = milestones.ProposeAtHead(projectName, new MilestoneProposal(request.Name, MilestoneSourceKinds.Goal,
            request.SourceRef, MilestoneService.Head, request.Story, request.ProposedBy));
        return result is { Milestone: { } milestone, Error: null or "milestone-exists" }
            ? new(milestone.Id)
            : new(null, result.Error, result.Message);
    }
}
