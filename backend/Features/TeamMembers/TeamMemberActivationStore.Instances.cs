using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.Registry;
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
            MigrateLocked();
            var state = LoadLocked(Workspace(workspaceId));
            return state.Activations.Concat(
                state.PendingPublication is { } pending && (_publishingTemplate == state.WorkspaceId || PublicationCommitted(state.WorkspaceId, pending))
                    ? pending.Members : []).Select(member => Project(member, Now)).ToArray();
        }
        finally { Monitor.Exit(_gate); }
    }

    internal TeamMemberActivationV1? FindInstance(string workspaceId, string identifier)
    {
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var activation = ActivationOf(state, identifier)
                ?? state.Activations.FirstOrDefault(value => value.TeamMemberId == identifier);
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
        => instanceId.StartsWith("prs_", StringComparison.Ordinal) && FindInstance(workspaceId, instanceId) is { } instance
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
            if (CardStewardRole.Is(current) && current.State is TeamMemberStates.Shadow or TeamMemberStates.Active
                && request is { Attributes: null, Allowance: null, Scope: null })
            {
                if (current.State == TeamMemberStates.Active) return current;
                _security.ConsumeTeamMemberActivationStepUp(owner);
                return Transition(workspaceId, instanceId, new(request.Reason), owner.User.Id, "activate",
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
                () => _security.ConsumeTeamMemberActivationStepUp(owner), requestedPlace: current.Place, existingInstanceId: instanceId);
        }
    }

    public TeamMemberActivationV1 Rename(string workspaceId, string instanceId, TeamMemberRenameRequest request, HumanPrincipal owner)
    {
        _security.RequireTeamMemberOwner(owner);
        lock (_gate)
        {
            var current = RequireInstance(workspaceId, instanceId);
            if (current.State == TeamMemberStates.Retired) throw NotActive();
            var state = StateLocked(Workspace(workspaceId));
            var name = request.DisplayName is null ? current.DisplayName! : DisplayName(request.DisplayName);
            var handle = request.Handle is null ? current.Handle! : Handle(request.Handle);
            if (name == current.DisplayName && handle == current.Handle) return current;
            RequireFreeHandle(handle, instanceId);
            var updated = current with
            {
                DisplayName = name, Handle = handle,
                PreviousHandles = handle == current.Handle
                    ? current.PreviousHandles
                    : new[] { current.Handle! }.Concat(current.PreviousHandles).Where(old => old != handle)
                        .Distinct(StringComparer.Ordinal).ToArray(),
                History = [.. current.History, new(Now, owner.User.Id, "rename", current.State,
                    current.ActivationRevision, current.DescriptorRevision, current.DescriptorDigest, null)],
            };
            SaveLocked(state with { Activations = Replace(state.Activations, updated) });
            _security.AppendTeamMemberAudit(owner.User.Id, "team-member.rename", state.WorkspaceId, instanceId, new { name, handle });
            return updated;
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
        bool IdentifiesProject(string value) => string.Equals(value, projectId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, projectName, StringComparison.OrdinalIgnoreCase);
        if (!descriptor.Scope.Projects.Contains("*") && !descriptor.Scope.Projects.Any(IdentifiesProject)
            || request?.Projects is { } projects && (projects.Count == 0 || !projects.All(IdentifiesProject)))
            throw new SecurityOperationException(400, "invalid-team-member-scope", "The Team member's scope must cover exactly its project.");
        // Narrow validates against the role's existing spelling. The effective scope is then pinned to the stable ID.
        return (request ?? new()) with { Projects = [descriptor.Scope.Projects.FirstOrDefault(IdentifiesProject) ?? projectId] };
    }

    internal static string InstanceKey(string workspaceId, string recordKey) => recordKey.StartsWith("prs_", StringComparison.Ordinal)
        ? recordKey : InstanceId(workspaceId, "legacy", recordKey);

    private static string NewInstanceId(TeamMemberWorkspaceStateV1 state, string roleId, TeamMemberPlace place, bool legacy)
        => legacy ? InstanceKey(state.WorkspaceId, roleId)
            : InstanceId(state.WorkspaceId, place.Kind, place.Id, roleId,
                (state.Activations.Count(value => value.RoleId == roleId && value.Place == place) + 1)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static string InstanceId(params string[] parts)
        => "prs_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', parts))))[..32];

    private (string DisplayName, string Handle) TeamMemberIdentity(TeamMemberDescriptorV1 role, TeamMemberPlace place,
        string id, TeamMemberRenameRequest? request, IReadOnlySet<string>? reservedHandles = null)
    {
        var project = place.Kind == TeamMemberPlaces.Project ? _findProject(place.Id) : null;
        var placeName = place.Kind == TeamMemberPlaces.Installation ? "Installation"
            : project?.DisplayName ?? (place.Kind == TeamMemberPlaces.Workspace ? _workspaceName(place.Id) : null) ?? place.Id;
        var shortTitle = role.Id == "quality-lead" ? "Quality" : role.Title;
        var displayName = DisplayName(request?.DisplayName ?? $"{shortTitle} · {placeName}");
        if (request?.Handle is { } requested)
        {
            var handle = Handle(requested);
            RequireFreeHandle(handle, id);
            return (displayName, handle);
        }

        var basis = "@" + Slug(shortTitle, role.Id) + "-" + Slug(placeName, place.Id);
        if (basis.Length > 52) basis = basis[..52].TrimEnd('-');
        var candidate = basis;
        for (var suffix = 2; HandleTaken(candidate, id) || reservedHandles?.Contains(candidate) == true; suffix++)
            candidate = $"{basis}-{suffix}";
        return (displayName, candidate);
    }

    private static string Slug(string value, string fallback)
    {
        var slug = SlugSeparators().Replace(value.ToLowerInvariant(), "-").Trim('-');
        return slug.Length == 0 ? SlugSeparators().Replace(fallback.ToLowerInvariant(), "-").Trim('-') : slug;
    }

    private static string DisplayName(string value)
        => value.Trim() is { Length: >= 1 and <= 200 } name && !name.Any(char.IsControl) ? name
            : throw new SecurityOperationException(400, "invalid-team-member-name", "A Team member name must have 1 to 200 characters.");

    private static string Handle(string value)
        => value.Trim().ToLowerInvariant() is { Length: <= 64 } handle && HandlePattern().IsMatch(handle) ? handle
            : throw new SecurityOperationException(400, "invalid-team-member-handle", "Use an @handle with letters, numbers and single hyphens.");

    private bool HandleTaken(string handle, string id)
        => _states.Values.SelectMany(state => state.Activations)
            .Any(value => value.InstanceId != id && (value.Handle == handle || value.PreviousHandles.Contains(handle)));

    private void RequireFreeHandle(string handle, string id)
    {
        if (HandleTaken(handle, id))
            throw new SecurityOperationException(409, "team-member-handle-taken", "This Team member handle is already in use.");
    }

    // Each legacy key maps to the same ID after any retry. Records and IAM grants retain their original keys and timestamps.
    private void MigrateLocked()
    {
        if (_migrated) return;
        var workspaceIds = _root is not null && Directory.Exists(_root)
            ? Directory.EnumerateFiles(_root, "*.json").Select(Path.GetFileNameWithoutExtension).OfType<string>()
                .Where(id => SafeId().IsMatch(id)).Order(StringComparer.Ordinal).ToArray()
            : [];
        foreach (var id in workspaceIds) LoadLocked(id);
        if (_installationCatalogue is not null) LoadLocked(InstallationModelWatch.ScopeId);
        foreach (var state in _states.Values.OrderBy(value => value.WorkspaceId, StringComparer.Ordinal).ToArray())
        {
            foreach (var old in state.Activations.Where(value => value.InstanceId is null))
            {
                var place = old.Steering is { } binding ? new TeamMemberPlace(TeamMemberPlaces.Project, binding.ProjectId)
                    : DefaultPlace(state.WorkspaceId);
                var id = InstanceKey(state.WorkspaceId, old.TeamMemberId);
                var (name, handle) = TeamMemberIdentity(old.Descriptor, place, id, null);
                var migrated = old with
                {
                    InstanceId = id, RoleId = old.RoleId ?? old.Descriptor.Id, Place = place, DisplayName = name, Handle = handle,
                };
                _security?.BindTeamMemberInstance(state.WorkspaceId, old.TeamMemberId, id);
                var current = _states[state.WorkspaceId];
                SaveLocked(current with { Activations = current.Activations.Select(value =>
                    value.TeamMemberId == old.TeamMemberId ? migrated : value).ToArray() });
            }
        }
        _migrated = true;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugSeparators();

    [GeneratedRegex("^@[a-z0-9]+(?:-[a-z0-9]+)*$")]
    private static partial Regex HandlePattern();
}
