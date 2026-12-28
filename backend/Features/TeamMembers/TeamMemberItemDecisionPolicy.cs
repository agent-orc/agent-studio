namespace AgentStudio.TeamMembers;

/// <summary>
/// The outcome an answer gives a team member item, or the reason it is refused. An outcome fits
/// the kind of the item; a chosen option is one of a decision request and implies <c>accepted</c>.
/// </summary>
internal static class TeamMemberItemDecisionPolicy
{
    internal static (string Outcome, string? Refusal) Decide(string kind, IReadOnlyList<string>? options, TeamMemberItemDecision request)
    {
        var outcome = request.Outcome?.Trim().ToLowerInvariant() ?? "";
        if (request.ChosenOption is { } chosen)
        {
            if (kind != TeamMemberItemKinds.DecisionRequest)
                return (outcome, "Only a decision request takes a chosen option.");
            if (outcome is not ("" or TeamMemberProposalLifecycle.Accepted))
                return (outcome, "A chosen option needs the outcome accepted.");
            if (options?.Contains(chosen, StringComparer.Ordinal) != true)
                return (outcome, "The decision request has no such option.");
            outcome = TeamMemberProposalLifecycle.Accepted;
        }
        var available = kind switch
        {
            TeamMemberItemKinds.Proposal => outcome is TeamMemberProposalLifecycle.Accepted or TeamMemberProposalLifecycle.Rejected
                or TeamMemberProposalLifecycle.Deferred or "changed",
            TeamMemberItemKinds.DecisionRequest or TeamMemberItemKinds.Objection => outcome is TeamMemberProposalLifecycle.Accepted
                or TeamMemberProposalLifecycle.Rejected or TeamMemberProposalLifecycle.Resolved or "changed",
            _ => outcome == TeamMemberProposalLifecycle.Resolved,
        };
        return (outcome, available ? null : "This outcome is unavailable for the team member item kind.");
    }
}
