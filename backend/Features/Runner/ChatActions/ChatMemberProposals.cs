using AgentStudio.DecisionRecords;
using AgentStudio.Orchestrator;
using AgentStudio.TeamMembers;

namespace AgentStudio.Runner;

public sealed record ChatDecisionResponse(string Id, string Mode, string? LeadHandle = null,
    string? Question = null, string? Choice = null, IReadOnlyList<StudioDecisionOption>? Options = null);

public sealed class ChatMemberProposals
{
    private readonly ITeamChatDecisionCoordinator coordinator;
    private readonly ChatActionService actions;
    private readonly StudioDecisionStore decisions;
    private readonly PeoplePartnerReviews people;

    internal ChatMemberProposals(ITeamChatDecisionCoordinator coordinator, ChatActionService actions,
        StudioDecisionStore decisions, PeoplePartnerReviews people) =>
        (this.coordinator, this.actions, this.decisions, this.people) = (coordinator, actions, decisions, people);

    internal IReadOnlyList<string> Reachable(ChatRecipientContext context, TeamMemberActivationV1 member)
    {
        var operations = coordinator.Reachable(Scope(context), member, ChatActionKinds.MemberOperations.Values);
        return ChatActionKinds.MemberOperations.Where(pair => operations.Contains(pair.Value)).Select(pair => pair.Key).ToArray();
    }

    internal OrchestratorChatTurn Route(ChatRecipientContext context, TeamMemberActivationV1 member,
        string project, string watchPath, string contextKey, string? cardKey, string runId,
        OrchestratorChatTurn reply, IReadOnlyList<ParsedChatAction> parsed)
    {
        var approvals = new List<ChatActionProposal>();
        var references = new List<ChatDecisionResponse>();
        for (var index = 0; index < parsed.Count; index++)
        {
            var action = parsed[index];
            if (action.Error is not null || action.Kind is null ||
                !ChatActionKinds.MemberOperations.TryGetValue(action.Kind, out var operation)) continue;

            var proposal = actions.NewProposal(project, contextKey, reply.Id, action, index);
            var check = actions.ValidateMemberProposal(proposal, watchPath);
            var decision = coordinator.Propose(new(Scope(context), member, operation,
                new(proposal.Id, proposal.Kind, proposal.Args, proposal.Rationale, check.Effect), contextKey, cardKey, runId,
                check.Error is null));
            if (check.Error is not null || decision is null) continue;
            switch (decision.Mode)
            {
                case TeamDecisionRight.Alone:
                    approvals.Add(proposal with
                    {
                        DecisionId = decision.DecisionId, Effect = check.Effect,
                        RequiresApproval = true, Undoable = check.Undoable,
                    });
                    break;
                case TeamDecisionRight.UpwardOnly:
                case TeamDecisionRight.OwnerOnly:
                    references.Add(new(decision.DecisionId, decision.Mode, decision.LeadHandle));
                    break;
                // The second-opinion view arrives in AGT-5103.
            }
        }

        if ((member.RoleId ?? member.Descriptor.Id) == PeoplePartner.RoleId)
        {
            var scope = Scope(context);
            references.AddRange(people.Lines(scope.WorkspaceId)
                .Where(review => review.ProjectId == scope.ProjectId)
                .SelectMany(review => review.Proposals)
                .Where(proposal => proposal.Status == StudioDecisionStatuses.Open)
                .Select(proposal => new ChatDecisionResponse(proposal.DecisionId, "people-partner", Question: proposal.Question)));
        }

        actions.StoreMemberApprovals(watchPath, contextKey, approvals);
        return reply with
        {
            Proposals = approvals.Count == 0 ? null : approvals,
            Decisions = references.Count == 0 ? null : references,
        };
    }

    internal OrchestratorChatTurn Present(OrchestratorChatTurn turn, bool owner) =>
        turn.Decisions is null ? turn : turn with
        {
            Decisions = turn.Decisions.Select(reference =>
                reference.Mode == TeamDecisionRight.OwnerOnly && decisions.Read(reference.Id) is { } record
                    ? reference with
                    {
                        Question = owner ? record.Question : null,
                        Choice = record.Choice,
                        Options = owner && record.Status == StudioDecisionStatuses.Open ? record.Options : null,
                    }
                    : reference).ToArray(),
        };

    private static TeamScope Scope(ChatRecipientContext context) => new(context.Project.WorkspaceId, context.Project.Id);
}
