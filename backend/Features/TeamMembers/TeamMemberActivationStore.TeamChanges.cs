using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

public sealed partial class TeamMemberActivationStore
{
    internal void UndoTeamChange(string workspace, string id, int historyCount, TeamRetirementSnapshot? before,
        string ownerId, string decisionId)
    {
        _security.RequireTeamMemberOwner(ownerId);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspace));
            var current = ActivationOf(state, id) ?? throw NotActive();
            if (current.History.LastOrDefault() is { Action: "team-change-undo" } undo && undo.Reason == decisionId)
                return;
            if (before is null && current.State == TeamMemberStates.Retired) return;
            if (before is not null && current.History.Count != historyCount)
                throw new SecurityOperationException(409, "team-member-changed", "The member has a later lifecycle change.");
            var now = Now;
            var restored = before is null
                ? current with { State = TeamMemberStates.Retired, PausedAt = null, DeactivatedAt = now }
                : current with { State = before.MemberState, PausedAt = before.PausedAt, DeactivatedAt = before.DeactivatedAt };
            if (restored.State is TeamMemberStates.Active or TeamMemberStates.Shadow or TeamMemberStates.Paused)
            {
                ValidatePlacement(state, restored.Descriptor, restored.Place!, restored.InstanceId);
                ValidatePool(state, restored.TeamMemberId, restored.Allowance);
                _security.ActivateTeamMemberPrincipal(state.WorkspaceId, restored, ownerId);
            }
            else
                _security.StopTeamMemberPrincipal(state.WorkspaceId, id, ownerId, "team change undone");
            restored = restored with
            {
                History = [.. current.History, new TeamMemberActivationEventV1(now, ownerId, "team-change-undo",
                    restored.State, restored.ActivationRevision, restored.DescriptorRevision, restored.DescriptorDigest, decisionId)],
            };
            SaveLocked(state with { Activations = Replace(state.Activations, restored) });
        }
    }
}
