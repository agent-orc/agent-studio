using System.Security.Cryptography;
using System.Text;
using AgentStudio.Shared;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberPlace(string Kind, string Id);
public sealed record TeamMemberRenameRequest(string? DisplayName = null, string? Handle = null);
public sealed record TeamMemberCreateRequest(string RoleId, TeamMemberPlace Place, string? DisplayName = null,
    string? Handle = null, TeamMemberAttributesOverrideV1? Attributes = null, TeamMemberAllowanceOverrideV1? Allowance = null,
    TeamMemberScopeNarrowingV1? Scope = null, string? Reason = null, string? SteeringConfirmation = null,
    string? CopyFromInstanceId = null);

public sealed partial class TeamMemberActivationStore
{
    internal IReadOnlyList<TeamMemberActivationV1> Instances(string workspaceId)
    {
        lock (_gate)
        {
            var now = Now;
            return StateLocked(Workspace(workspaceId)).Activations.Select(value => Project(value, now)).ToArray();
        }
    }

    internal IReadOnlyList<TeamMemberActivationV1> InstancesForDataValidation(string workspaceId)
    {
        // Activation can enter the data repository while copying preferences.
        // A repository validation must release its gate if activation is busy.
        if (!Monitor.TryEnter(_gate))
            throw new IOException("Team member settings are changing. Read the Studio data again.");
        try
        {
            MigrateIdentitiesLocked();
            var state = LoadLocked(Workspace(workspaceId));
            return state.Activations.Concat(
                state.PendingPublication is { } pending && (_publishingTemplate == state.WorkspaceId || PublicationCommitted(state.WorkspaceId, pending))
                    ? pending.Members : []).ToArray();
        }
        finally { Monitor.Exit(_gate); }
    }

    internal TeamMemberActivationV1? FindInstance(string workspaceId, string identifier)
    {
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var activation = ActivationOf(state, identifier)
                ?? state.Activations.FirstOrDefault(value => value.TeamMemberId == identifier || MatchesHandle(value, identifier));
            return activation is null ? null : Project(activation, Now);
        }
    }

    internal TeamMemberActivationV1? FindByRecordKey(string workspaceId, string key)
    {
        lock (_gate)
        {
            var activation = StateLocked(Workspace(workspaceId)).Activations
                .FirstOrDefault(value => value.TeamMemberId == key || value.InstanceId == key);
            return activation is null ? null : Project(activation, Now);
        }
    }

    internal string? ProjectName(TeamMemberActivationV1 activation)
        => activation.Place is { Kind: TeamMemberPlaces.Project } place ? _findProject(place.Id)?.DisplayName : null;

    internal TeamMemberActivationV1 RequireInstance(string workspaceId, string instanceId)
        => (instanceId.StartsWith("prs_", StringComparison.Ordinal) || instanceId.StartsWith('@'))
            && FindInstance(workspaceId, instanceId) is { } instance
            ? instance
            : throw new SecurityOperationException(404, "team-member-instance-not-found", "Team member instance not found.");

    public TeamMemberActivationV1 Create(string workspaceId, TeamMemberCreateRequest request, HumanPrincipal owner)
    {
        _security.RequireTeamMemberOwner(owner);
        if (request.Place is null || string.IsNullOrWhiteSpace(request.Place.Id))
            throw new SecurityOperationException(400, "invalid-team-member-place", "A place is required.");
        lock (_gate)
        {
            var source = request.CopyFromInstanceId is { } id ? RequireInstance(workspaceId, id) : null;
            var roleId = source?.RoleId ?? request.RoleId;
            if (string.IsNullOrWhiteSpace(roleId))
                throw new SecurityOperationException(400, "invalid-team-member-role", "An Agent role is required.");
            var settings = source?.Settings;
            var scope = source?.Place?.Kind == TeamMemberPlaces.Project && settings?.Scope is { } bound
                ? bound with { Projects = null } : settings?.Scope;
            var options = source is null
                ? new TeamMemberActivateRequest(request.Attributes, request.Allowance, request.Scope, request.Reason, request.SteeringConfirmation)
                : new TeamMemberActivateRequest(settings!.Attributes, settings.Allowance, scope, request.Reason, request.SteeringConfirmation);
            return Activate(workspaceId, roleId, options,
                owner.User.Id, () => _security.ConsumeTeamMemberActivationStepUp(owner), requestedPlace: request.Place,
                identity: new(request.DisplayName, request.Handle), copySource: source);
        }
    }

    public TeamMemberActivationV1 Reactivate(string workspaceId, string instanceId, TeamMemberActivateRequest request, HumanPrincipal owner)
    {
        _security.RequireTeamMemberOwner(owner);
        lock (_gate)
        {
            var current = RequireInstance(workspaceId, instanceId);
            RequireNormalLifecycle(current);
            if (CardStewardRole.Is(current) && current.State is TeamMemberStates.Shadow or TeamMemberStates.Active
                && request is { Attributes: null, Allowance: null, Scope: null })
            {
                if (current.State == TeamMemberStates.Active) return current;
                _security.ConsumeTeamMemberActivationStepUp(owner);
                return Transition(workspaceId, current.InstanceId!, new(request.Reason), owner.User.Id, "activate",
                    (activation, now) =>
                    {
                        var active = activation with { State = TeamMemberStates.Active, ShadowUntil = now };
                        _security.ActivateTeamMemberPrincipal(workspaceId, active, owner.User.Id);
                        return active;
                    });
            }
            var settings = current.Settings;
            var activation = current.Steering is null ? request with
            {
                Attributes = request.Attributes ?? settings.Attributes, Allowance = request.Allowance ?? settings.Allowance,
                Scope = request.Scope ?? settings.Scope,
            } : request;
            return Activate(workspaceId, current.RoleId!, activation, owner.User.Id,
                () => _security.ConsumeTeamMemberActivationStepUp(owner), requestedPlace: current.Place, existingInstanceId: current.InstanceId);
        }
    }

    private static TeamMemberPlace DefaultPlace(string workspaceId) => workspaceId == InstallationModelWatch.ScopeId
        ? new(TeamMemberPlaces.Installation, workspaceId)
        : new(TeamMemberPlaces.Workspace, workspaceId);

    private void ValidatePlacement(TeamMemberWorkspaceStateV1 state, TeamMemberDescriptorV1 role, TeamMemberPlace place, string? currentId)
    {
        if (!role.AllowsPlace(place.Kind))
            throw new SecurityOperationException(400, "team-member-place-not-allowed", "This Agent role cannot run at the requested place.");
        if (place != DefaultPlace(state.WorkspaceId) && (place.Kind != TeamMemberPlaces.Project ||
                state.WorkspaceId == InstallationModelWatch.ScopeId ||
                _findProject(place.Id) is not { Archived: false } project || project.Id != place.Id ||
                project.WorkspaceId != state.WorkspaceId))
            throw new SecurityOperationException(404, "team-member-place-not-found", "The requested place was not found in this team.");

        if (_states.Values.Where(value => value.WorkspaceId != state.WorkspaceId).SelectMany(value => value.Activations)
            .Concat(state.Activations).Count(value => value.RoleId == role.Id
            && value.InstanceId != currentId && value.Place == place && value.State != TeamMemberStates.Retired)
            >= (role.MaxPerPlace ?? 1))
            throw new SecurityOperationException(409, "team-member-place-limit", "This Agent role has reached its Team member limit at this place.");
    }

    private static TeamMemberScopeNarrowingV1 BindProject(TeamMemberDescriptorV1 descriptor, TeamMemberScopeNarrowingV1? request,
        string projectId, string? projectName)
    {
        var projectsInScope = ProjectScope(descriptor, projectId).Projects;
        bool IdentifiesProject(string value) => string.Equals(value, projectId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, projectName, StringComparison.OrdinalIgnoreCase);
        if (!projectsInScope.Contains("*") && !projectsInScope.Any(IdentifiesProject)
            || request?.Projects is { } projects && (projects.Count == 0 || !projects.All(IdentifiesProject)))
            throw new SecurityOperationException(400, "invalid-team-member-scope", "The Team member's scope must cover exactly its project.");
        // Narrow validates against the role's existing spelling. The effective scope is then pinned to the stable ID.
        return (request ?? new()) with { Projects = [projectsInScope.FirstOrDefault(IdentifiesProject) ?? projectId] };
    }

    private static TeamMemberScopeV1 ProjectScope(TeamMemberDescriptorV1 descriptor, string? projectId) =>
        projectId is not null && descriptor.ProjectPlacementScope == "destination"
            ? descriptor.Scope with { Projects = [projectId] }
            : descriptor.Scope;

    private static string? ProjectId(TeamMemberPlace? place) => place?.Kind == TeamMemberPlaces.Project ? place.Id : null;

    internal static string InstanceKey(string workspaceId, string recordKey) => recordKey.StartsWith("prs_", StringComparison.Ordinal)
        ? recordKey : InstanceId(workspaceId, "legacy", recordKey);

    private static string NewInstanceId(TeamMemberWorkspaceStateV1 state, string roleId, TeamMemberPlace place, bool legacy)
        => legacy ? InstanceKey(state.WorkspaceId, roleId)
            : InstanceId(state.WorkspaceId, place.Kind, place.Id, roleId,
                (state.Activations.Count(value => value.RoleId == roleId && value.Place == place) + 1)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static string InstanceId(params string[] parts)
        => "prs_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', parts))))[..32];
}
