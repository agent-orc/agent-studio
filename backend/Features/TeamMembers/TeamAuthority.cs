using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

internal sealed record TeamDelegation(string Right);

internal sealed record TeamActor(string OwnerId, string Name, string? MemberId = null, HumanPrincipal? Human = null)
{
    internal string Identity => MemberId is null ? "human:" + OwnerId : "team-member:" + MemberId;
    internal string Kind => MemberId is null ? "owner" : "team-member";

    internal static TeamActor Owner(HumanPrincipal owner) => new(owner.User.Id, owner.User.DisplayName, Human: owner);
}

internal static class TeamAuthority
{
    internal const string Hire = "team.hire";
    internal const string Edit = "team.edit";

    internal static bool IsDelegated(string kind) => kind is Hire or Edit;

    internal static bool Holds(TeamDefinition definition, TeamMemberActivationV1 member, string right) =>
        definition.Rights.Any(entry => entry.DecisionKind == right && entry.Right == TeamDecisionRight.Alone
            && (entry.Holder == member.Handle || member.PreviousHandles.Contains(entry.Holder)));

    internal static TeamMemberActivationV1 Require(TeamActor actor, TeamDefinition? definition,
        IReadOnlyDictionary<string, TeamMemberActivationV1> members, string right)
    {
        if (actor.MemberId is { } id && definition?.Top() == id && members.TryGetValue(id, out var member)
            && member.State == TeamMemberStates.Active && Holds(definition, member, right))
            return member;
        throw new SecurityOperationException(403, "team-right-required", $"This operation requires the published {right} grant for the team top.");
    }

    internal static void RequireEdit(TeamActor actor, TeamDefinition? prior, TeamDefinition draft,
        IReadOnlyDictionary<string, TeamMemberActivationV1> members)
    {
        var top = Require(actor, prior, members, Edit);
        var current = prior!;
        var ownHandles = top.PreviousHandles.Append(top.Handle).ToHashSet(StringComparer.Ordinal);
        bool Protected(TeamDecisionRight entry) => IsDelegated(entry.DecisionKind)
            || entry.DecisionKind == OperatorOperationIds.CardAcceptance
            || ownHandles.Contains(entry.Holder) || entry.Holder == TeamDecisionRight.Owner;
        static string RightValue(TeamDecisionRight entry) => System.Text.Json.JsonSerializer.Serialize(entry, TeamDefinition.Json);
        var priorRights = current.Rights.Select(RightValue).ToHashSet(StringComparer.Ordinal);
        // The Owner alone changes how a member looks and sounds (AGT-5549).
        if (!TeamPresentationPolicy.Keeps(current, draft))
            throw new SecurityOperationException(403, "team-presentation-owner-only", "Only the Owner changes the look and voice of the team.");
        if (current.WeeklyBudgetUsd != draft.WeeklyBudgetUsd || draft.Top() != actor.MemberId
            || !current.Rights.Where(Protected).Select(RightValue).ToHashSet().SetEquals(draft.Rights.Where(Protected).Select(RightValue))
            || draft.Rights.Where(entry => !priorRights.Contains(RightValue(entry))).Any(entry => entry.Right != TeamDecisionRight.OwnerOnly &&
                entry.Right != TeamDecisionRight.UpwardOnly && !Holds(current, top, entry.DecisionKind)))
            throw new SecurityOperationException(403, "team-edit-limits", "A team top must preserve its position, rights, and the Owner's grants and budget.");
    }
}
