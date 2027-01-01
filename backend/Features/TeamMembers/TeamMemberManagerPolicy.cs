using AgentStudio.TaskServer.Contracts;
using AgentStudio.Shared;

namespace AgentStudio.TeamMembers;

public sealed class TeamMemberManagerRefusal(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public static class TeamMemberManagerPolicy
{
    public static TeamMemberGroundsV1 Grounds(TeamMemberOccurrenceReceipt receipt,
        TeamMemberActivationV1 activation, IReadOnlyList<TeamMemberItemV1> items)
    {
        var typed = items.Where(i => TeamMemberItemStates.IsDecidable(i.State))
            .OrderByDescending(i => i.Importance).ThenBy(i => i.CreatedAtUtc).Take(100)
            .Select(i => new TeamMemberManagerGroundItemV1(i.Id, i.Kind, i.Impact, i.Urgency,
                i.Confidence, i.Floor, i.Importance, i.TeamMemberId, i.Fingerprint,
                i.Evidence.Select(e => e.Ref).Take(10).ToArray())).ToArray();
        return new TeamMemberGroundsV1(1, receipt.Key, receipt.TeamMemberId, receipt.RoleId,
            receipt.WorkspaceId, receipt.DescriptorRevision, activation.DescriptorDigest,
            typed.Select(i => new TeamMemberGroundsSourceV1("item:" + i.Id, "typed-item",
                null, 0, "", false, i.Floor, Fingerprint: i.Fingerprint)).ToArray(),
            receipt.TriggerRefs.Take(50).ToArray())
        {
            ActivationRevision = activation.ActivationRevision, ManagerItems = typed,
            AllowedProjects = [], AllowedAreas = activation.Scope.Areas,
        };
    }

    public static void RequireRole(string roleId, string operation)
    {
        var chief = operation is "team-member.importance.adjust" or "team-member.proposal.accept" or "card.requeue";
        var steward = operation is "team-member.budget.rebalance" or "team-member.pause";
        if (chief && roleId != "chief-of-staff" || steward && roleId != "budget-steward" || !chief && !steward)
            throw new TeamMemberManagerRefusal("manager-role-forbidden");
    }

    public static void RequireMove(TaskInfo card, string target, int? targetIndex, int movesToday)
    {
        if (movesToday >= 5) throw new TeamMemberManagerRefusal("daily-move-limit");
        if (card.State is not (TaskStates.Backlog or TaskStates.Ready)
            || target is not (TaskStates.Backlog or TaskStates.Ready)
            || target == card.State && targetIndex is null)
            throw new TeamMemberManagerRefusal("manager-lane-forbidden");
        if (targetIndex is < 0) throw new TeamMemberManagerRefusal("manager-order-invalid");
        if (!TeamMemberDataNames.LegacyToken(card.CreationSource).StartsWith("persona-proposal:", StringComparison.Ordinal)
            && !card.Tags.Contains("watcher-proposal", StringComparer.Ordinal))
            throw new TeamMemberManagerRefusal("proposal-origin-required");
    }

    public static void RequirePromotion(TeamMemberItemV1 item, string actorTeamMemberId, int promotionsToday)
    {
        if (promotionsToday >= 3) throw new TeamMemberManagerRefusal("daily-promotion-limit");
        if (item.Kind != TeamMemberItemKinds.Proposal || !TeamMemberItemStates.IsDecidable(item.State))
            throw new TeamMemberManagerRefusal("proposal-required");
        if (item.TeamMemberId == actorTeamMemberId) throw new TeamMemberManagerRefusal("own-draft-forbidden");
    }

    public static void RequireRebalance(int amount, int fromAllowance, int toAllowance,
        int fromMovedThisWeek, int toMovedThisWeek)
    {
        if (amount <= 0 || fromAllowance <= 0 || toAllowance <= 0
            || fromMovedThisWeek + amount > Math.Floor(fromAllowance * 0.25)
            || toMovedThisWeek + amount > Math.Floor(toAllowance * 0.25))
            throw new TeamMemberManagerRefusal("weekly-rebalance-limit");
    }
}
