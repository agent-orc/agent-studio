using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>
/// The Chronicler (AGT-5025, owner decisions E8 and E9 of 13 December 2026): it proposes a
/// milestone with a short story for a published release, a concept approved in sight review
/// and a goal marked reached, and the team lead confirms or rejects it through the team
/// decision coordinator. Like the Card steward it runs outside the base rhythm.
/// </summary>
internal static class ChroniclerRole
{
    internal const string Id = "chronicler";

    internal const string ReleasePublished = "release.published";
    internal const string ConceptApproved = "concept.approved";
    internal const string GoalReached = "goal.reached";

    /// <summary>The upper limit of a milestone story (E9).</summary>
    internal const int StoryWords = 150;

    /// <summary>
    /// The decision kind the team file grants for a milestone proposal. The Chronicler holds it
    /// as <c>upward-only</c>, so the member it reports to decides; a team member below a
    /// manager cannot hold it alone (role limit).
    /// </summary>
    internal const string DecisionKind = OperatorOperationIds.TeamMemberProposalAccept;

    /// <summary>The operation a live Chronicler grant must hold to propose and ask for a decision.</summary>
    internal const string Operation = OperatorOperationIds.TeamMemberDecisionRequest;

    internal const string Confirm = "confirm";
    internal const string Reject = "reject";
    internal static readonly IReadOnlyList<string> Outcomes = [Confirm, Reject];

    internal const string StoryTemplate = "chronicler-story.md";
    internal const string DecisionTemplate = "chronicler-milestone-decision.md";

    internal static bool Is(TeamMemberActivationV1 activation) =>
        (activation.RoleId ?? activation.Descriptor.Id) == Id;
}
