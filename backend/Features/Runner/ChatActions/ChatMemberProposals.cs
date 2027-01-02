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
    private readonly ChatConfigurationChanges changes;
    private readonly Func<ChatOpinionService?>? opinions;

    internal ChatMemberProposals(ITeamChatDecisionCoordinator coordinator, ChatActionService actions,
        StudioDecisionStore decisions, PeoplePartnerReviews people, ChatConfigurationChanges changes,
        Func<ChatOpinionService?>? opinions = null) =>
        (this.coordinator, this.actions, this.decisions, this.people, this.changes, this.opinions) =
            (coordinator, actions, decisions, people, changes, opinions);

    /// <summary>Starts the second opinion of each proposal the coordinator sent there, once its answer is stored.</summary>
    internal void StartOpinions(string project, string watchPath, OrchestratorContextKey? context, string contextKey,
        OrchestratorChatTurn reply, string? clientId, ChatSessionSender? sender)
    {
        if (opinions is null || !actions.OpinionProposals(watchPath, contextKey).Any(item => item.TurnId == reply.Id)) return;
        opinions()?.StartProposals(project, watchPath, context, reply, clientId, sender);
    }

    internal IReadOnlyList<string> Reachable(ChatRecipientContext context, TeamMemberActivationV1 member)
    {
        var operations = coordinator.Reachable(Scope(context), member, ChatActionKinds.MemberOperations.Values);
        return ChatActionKinds.MemberOperations.Where(pair => operations.Contains(pair.Value)
            && (pair.Key != ChatActionKinds.MemberPresentationSet || PresentationInstructions(context, member) is not null))
            .Select(pair => pair.Key).ToArray();
    }

    /// <summary>What the member needs to propose a change of its own look and voice.</summary>
    internal string? PresentationInstructions(ChatRecipientContext context, TeamMemberActivationV1 member) =>
        changes.PresentationInstructions(Scope(context), member.InstanceId ?? member.TeamMemberId);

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

            var raw = actions.NewProposal(project, contextKey, reply.Id, action, index);
            var watched = ChatActionKinds.IsConfigurationChange(raw.Kind);
            var proposal = watched ? actions.PrepareMemberChange(raw, member) : raw;
            var check = watched ? null : actions.ValidateMemberProposal(raw, watchPath);
            var valid = proposal is not null && check?.Error is null;
            var effect = check?.Effect ?? proposal?.Effect ?? "";
            // The record of a presentation change keeps the old and the new values, not only what the member wrote.
            var stated = raw.Kind == ChatActionKinds.MemberPresentationSet ? proposal ?? raw : raw;
            var decision = coordinator.Propose(new(Scope(context), member, operation,
                new(raw.Id, raw.Kind, stated.Args, stated.Rationale, effect), contextKey, cardKey, runId, valid));
            if (!valid || decision is null || proposal is null) continue;
            switch (decision.Mode)
            {
                case TeamDecisionRight.Alone:
                case TeamDecisionRight.OwnerOnly when watched:
                    approvals.Add(proposal with
                    {
                        DecisionId = decision.DecisionId, Effect = effect,
                        RequiresApproval = true, Undoable = check?.Undoable ?? false,
                    });
                    if (decision.Mode == TeamDecisionRight.OwnerOnly)
                        references.Add(new(decision.DecisionId, decision.Mode, decision.LeadHandle));
                    break;
                case TeamDecisionRight.UpwardOnly:
                case TeamDecisionRight.OwnerOnly:
                    references.Add(new(decision.DecisionId, decision.Mode, decision.LeadHandle));
                    break;
                case TeamDecisionRight.WithSecondOpinion:
                    // The approval block follows only when the exchange supports the proposal (AGT-5103).
                    approvals.Add(proposal with
                    {
                        DecisionId = decision.DecisionId, Effect = effect, SecondOpinion = true,
                        Status = ChatActionStatuses.AwaitingOpinion,
                        RequiresApproval = true, Undoable = check?.Undoable ?? false,
                    });
                    break;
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
            Proposals = approvals.Where(item => !item.SecondOpinion).ToArray() is { Length: > 0 } shown ? shown : null,
            Decisions = references.Count == 0 ? null : references,
        };
    }

    internal OrchestratorChatTurn Present(OrchestratorChatTurn turn, bool owner)
    {
        if (turn.Decisions is null) return turn;
        var ownerChanges = (turn.Proposals ?? []).Where(proposal => proposal.ImpactPreview is not null)
            .Select(proposal => proposal.DecisionId).ToHashSet(StringComparer.Ordinal);
        return turn with
        {
            Proposals = owner ? turn.Proposals : turn.Proposals?.Where(proposal =>
                !ownerChanges.Contains(proposal.DecisionId) || !turn.Decisions.Any(reference =>
                    reference.Id == proposal.DecisionId && reference.Mode == TeamDecisionRight.OwnerOnly)).ToArray(),
            Decisions = turn.Decisions.Where(reference => !owner || !ownerChanges.Contains(reference.Id))
                .Select(reference =>
                    reference.Mode == TeamDecisionRight.OwnerOnly && decisions.Read(reference.Id) is { } record
                        ? reference with
                        {
                            Question = owner ? record.Question : null,
                            Choice = record.Choice,
                            Options = owner && record.Status == StudioDecisionStatuses.Open ? record.Options : null,
                        }
                        : reference).ToArray(),
        };
    }

    private static TeamScope Scope(ChatRecipientContext context) => new(context.Project.WorkspaceId, context.Project.Id);
}
