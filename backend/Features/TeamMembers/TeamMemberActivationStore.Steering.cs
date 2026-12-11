using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

public sealed partial class TeamMemberActivationStore
{
    internal SteeringActivationPreview PreviewSteering(string workspaceId, HumanPrincipal owner)
    {
        _security.RequireTeamMemberOwner(owner);
        var workspace = Workspace(workspaceId);
        lock (_gate)
        {
            if (HasSteeringIdFork(StateLocked(workspace)))
                return new(workspace, null, null, null, [], "A custom Agent role already uses the Steering ID in this workspace.");
        }

        if (ResolveSteering(workspace) is not { } target)
            return new(workspace, null, null, null, [], "This workspace has no eligible private build project configured.");

        return new(workspace, target.Scope, target.Project.DisplayName, SteeringPolicy.Confirmation(target.Scope),
            _steering!.Coverage(target.Project), null);
    }

    internal TeamMemberSteeringChangePreview? PreviewOperatorSteering(string workspaceId)
    {
        var workspace = Workspace(workspaceId);
        lock (_gate)
        {
            if (HasSteeringIdFork(StateLocked(workspace))) return null;
            if (ResolveSteering(workspace) is not { } target)
                throw new SecurityOperationException(409, "steering-preview-unavailable",
                    "This workspace has no eligible catalogue Steering scope.");
            return new(target.Scope.ProjectId, target.Scope.Area, SteeringPolicy.Confirmation(target.Scope));
        }
    }

    private SteeringBinding ConfirmSteering(string workspace, TeamMemberActivateRequest request,
        TeamMemberSteeringChangePreview? approved)
    {
        if (request.Attributes is not null || request.Allowance is not null || request.Scope is not null)
            throw new SecurityOperationException(400, "steering-fixed-scope",
                "Use the named scope and allowance from the Steering activation preview.");
        if (ResolveSteering(workspace) is not { } target ||
            request.SteeringConfirmation != SteeringPolicy.Confirmation(target.Scope) ||
            approved is not null && (approved.ProjectId != target.Scope.ProjectId || approved.Area != target.Scope.Area))
            throw new SecurityOperationException(409, "steering-preview-required",
                "Review the current Steering activation preview before confirming.");
        return target.Scope;
    }

    private (SteeringBinding Scope, ProjectRecord Project)? ResolveSteering(string workspace)
        => _catalogue.Find(SteeringPolicy.Id) is { } entry ? _steering?.Resolve(workspace, entry) : null;

    // Case-driven effects must check this again immediately before applying an admitted request.
    internal bool AdmitSteering(SteeringRequest request, bool recordUse = false)
    {
        lock (_gate)
        {
            if (_resolveWorkspace(request.WorkspaceId) != request.WorkspaceId ||
                ActivationOf(StateLocked(request.WorkspaceId), SteeringPolicy.Id) is not { Steering: { } scope } stored ||
                stored.ActivationRevision != request.ActivationRevision || !stored.Operations.Contains(request.Operation) ||
                ResolveSteering(request.WorkspaceId) is not { } target ||
                SteeringPolicy.Confirmation(scope) != SteeringPolicy.Confirmation(target.Scope))
                return false;

            var state = Project(stored, Now).State;
            return state is TeamMemberStates.Shadow or TeamMemberStates.Active &&
                SteeringPolicy.Allows(scope, request, live: state == TeamMemberStates.Active) &&
                _security.AdmitSteeringGrant(request, recordUse);
        }
    }

    private static bool HasSteeringIdFork(TeamMemberWorkspaceStateV1 state)
        => state.Forks.Any(fork => fork.Id == SteeringPolicy.Id);

    private static SecurityOperationException SteeringReactivationRequired()
        => new(409, "steering-reactivation-required",
            "Deactivate Steering and confirm a fresh preview to change its mandate.");
}
