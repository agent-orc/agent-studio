using AgentStudio.Registry;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;

namespace AgentStudio.Goals;

public sealed partial class GoalService
{
    /// <summary>The goal owner a retirement without a usable successor hands its goals to (AGT-4984).</summary>
    public const string OwnerReference = "owner";

    /// <summary>
    /// AGT-4984 (owner decision X9): the goals a retiring member owns move to its successor or to
    /// the Owner. A goal still under the Owner's draft decision, and a goal in a final state, keep
    /// their owner. A goal already owned by the new holder is unchanged, so a repeated handover writes nothing.
    /// </summary>
    internal IReadOnlyList<GoalView> HandOver(ProjectRecord project, TeamMemberActivationV1 retiring,
        TeamMemberActivationV1? successor, string actor, string reason, StudioDataAuthor author)
    {
        var id = retiring.InstanceId ?? retiring.TeamMemberId;
        var owned = List(project.Id, includeReports: false)?.Items.Where(goal => goal.OwnerInstanceId == id
            && !IsProposalOnly(goal) && GoalContracts.NextStates(goal.Type, goal.State).Count > 0).ToArray() ?? [];
        if (owned.Length == 0) return [];
        var to = successor?.Handle is { } handle && ResolveTeamMember(handle, GoalTeamMembers(project), project) is not null
            ? handle : OwnerReference;
        var moved = new List<GoalView>();
        foreach (var goal in owned)
        {
            var result = WithFolder(project.Id, author, context =>
            {
                var current = context.Load(goal.Key);
                if (current is null) return NotFound(goal.Key);
                var (file, _) = current.Value;
                var from = Text(file["owner"]);
                if (from == to) return Read(project.Id, context, goal.Key);
                file["owner"] = to;
                AppendHistory(file, GoalContracts.NormalizeActor(actor) ?? GoalContracts.DefaultActor, reason, from, to, "owner");
                var ordered = Ordered(file, goal.Key, file["state"]!.GetValue<string>(), null);
                return Commit(context, $"Hand over goal {goal.Key} to {to}", [(goal.Key, ordered)])
                    ?? Read(project.Id, context, goal.Key);
            });
            if (!result.Success)
                throw new Security.SecurityOperationException(409, "handover-goal-failed",
                    $"Goal {goal.Key} could not be handed over: {result.Error}");
            moved.Add(result.Goal!);
        }
        return moved;
    }
}
