using AgentStudio.TaskServer.Contracts;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Cli;
using System.Text.RegularExpressions;
using AgentStudio.Security;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

public static class TeamMemberStates
{
    /// <summary>The first report period after activation: the team member publishes to its own feed only.</summary>
    public const string Shadow = "shadow";
    public const string Active = "active";
    /// <summary>Scheduling stops; the grants stay.</summary>
    public const string Paused = "paused";
    /// <summary>Deactivated: grants revoked, history kept.</summary>
    public const string Inactive = "inactive";
    /// <summary>Terminal archive: feed and stats stay readable, and the principal is revoked.</summary>
    public const string Retired = "retired";
}

public static class TeamMemberSources
{
    public const string Catalogue = "catalogue";
    public const string Fork = "fork";
}

public sealed record TeamMemberAttributesOverrideV1(
    IReadOnlyDictionary<string, int>? Focus = null,
    string? Autonomy = null,
    string? RiskAppetite = null,
    int? Thoroughness = null,
    int? SignalThreshold = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelCategory = null);

public sealed record TeamMemberAllowanceOverrideV1(
    int? TokensPerWeek = null,
    int? SessionsPerWeek = null,
    int? ProposalsPerWeek = null,
    int? DraftCardsPerWeek = null,
    int? MinutesPerSession = null,
    int? InvestigationsPerWeek = null);

/// <summary>Narrows the descriptor scope: projects and areas pick a subset, excluded paths add to the descriptor's.</summary>
public sealed record TeamMemberScopeNarrowingV1(
    IReadOnlyList<string>? Projects = null,
    IReadOnlyList<string>? Areas = null,
    IReadOnlyList<string>? ExcludedPaths = null,
    IReadOnlyList<string>? Hosts = null)
{
    /// <summary>Source kinds the member no longer reads, set by an accepted trim proposal (AGT-4984).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ExcludedSources { get; init; }
}

public sealed record TeamMemberActivateRequest(
    TeamMemberAttributesOverrideV1? Attributes = null,
    TeamMemberAllowanceOverrideV1? Allowance = null,
    TeamMemberScopeNarrowingV1? Scope = null,
    string? Reason = null,
    string? SteeringConfirmation = null);

public sealed record TeamMemberChangeRequest(string? Reason = null);
public sealed record TeamMemberAttributeChangeRequest(TeamMemberAttributesOverrideV1 Attributes, string? Reason = null,
    bool ResetModelCategory = false);

public sealed record TeamMemberForkRequest(
    string Id,
    string? Title = null,
    string? Charter = null,
    TeamMemberAttributesOverrideV1? Attributes = null,
    TeamMemberAllowanceOverrideV1? Budget = null,
    TeamMemberScopeNarrowingV1? Scope = null,
    string? Reason = null);

/// <summary>What the Owner set at activation; re-applied when the activation adopts a new descriptor revision.</summary>
public sealed record TeamMemberActivationSettingsV1(
    TeamMemberAttributesOverrideV1? Attributes,
    TeamMemberAllowanceOverrideV1? Allowance,
    TeamMemberScopeNarrowingV1? Scope);

public sealed record TeamMemberActivationEventV1(
    DateTime At, string Actor, string Action, string State, int ActivationRevision,
    string DescriptorRevision, string DescriptorDigest, string? Reason,
    string? OldName = null, string? NewName = null)
{
    /// <summary>The action of a revision Studio took over by itself; the Owner's adoption is <c>adopt</c>.</summary>
    public const string Adopted = "adopted";

    /// <summary>The revision before a change Studio made by itself.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousRevision { get; init; }

    /// <summary>The descriptor fields that change replaced.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ChangedFields { get; init; }
}

/// <summary>
/// One team member's activation in one workspace. <see cref="Descriptor"/> is the
/// snapshot the activation runs. Studio replaces it by itself when a later catalogue
/// revision changes only knowledge (<see cref="TeamMemberRoleChanges"/>); any other
/// revision, and every revision of a custom role, waits until the Owner adopts it.
/// </summary>
public sealed record TeamMemberActivationV1(
    string TeamMemberId,
    string Source,
    string State,
    int ActivationRevision,
    string DescriptorRevision,
    string DescriptorDigest,
    TeamMemberDescriptorV1 Descriptor,
    TeamMemberActivationSettingsV1 Settings,
    TeamMemberAttributesV1 Attributes,
    TeamMemberBudgetV1 Allowance,
    TeamMemberScopeV1 Scope,
    IReadOnlyList<string> Operations,
    DateTime ActivatedAt,
    string ActivatedBy,
    DateTime ShadowUntil,
    DateTime? PausedAt,
    DateTime? DeactivatedAt,
    IReadOnlyList<TeamMemberActivationEventV1> History)
{
    /// <summary>Stable instance identity. TeamMemberId also accepts the historical workspace record key.</summary>
    public string? InstanceId { get; init; }
    public string? RoleId { get; init; }
    public TeamMemberPlace? Place { get; init; }
    public string? DisplayName { get; init; }
    public string? Name { get; init; }
    public IReadOnlyList<TeamMemberNameEvent> NameHistory { get; init; } = [];
    public string? Handle { get; init; }
    public SteeringBinding? Steering { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TeamMemberHiring? Hiring { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentStudio.Benchmarks.BenchMemberSettings? BenchmarkSettings { get; init; }

    public IReadOnlyList<string> PreviousHandles { get; init; } = [];

    /// <summary>The look the team file sets, attached to a response only; the stored record never has it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TeamMemberPresentationView? Presentation { get; init; }

    /// <summary>What a newer role revision asks the Owner for, attached to a response only like <see cref="Presentation"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TeamMemberRoleFieldChange>? NeedsOwner { get; init; }

    internal bool OwnsRecord(string teamMemberId, string? instanceId)
        => InstanceId is not null && instanceId is not null ? InstanceId == instanceId : TeamMemberId == teamMemberId;
}

public sealed record TeamMemberForkOverridesV1(
    string? Title,
    string? Charter,
    TeamMemberAttributesOverrideV1? Attributes,
    TeamMemberAllowanceOverrideV1? Budget,
    TeamMemberScopeNarrowingV1? Scope);

public sealed record TeamMemberForkRevisionV1(
    string Revision, string Digest, string BasedOnRevision, string BasedOnDigest, TeamMemberDescriptorV1 Descriptor,
    DateTime CreatedAt, string CreatedBy, string? Reason);

/// <summary>A workspace's custom Agent role: a catalogue descriptor plus the Owner's changes, with its own revision chain.</summary>
public sealed record TeamMemberForkV1(
    string Id, string ForkOf, TeamMemberForkOverridesV1 Overrides, IReadOnlyList<TeamMemberForkRevisionV1> Revisions,
    DateTime CreatedAt, string CreatedBy);

public sealed record TeamMemberWorkspaceStateV1(
    int SchemaVersion, string WorkspaceId, IReadOnlyList<TeamMemberActivationV1> Activations, IReadOnlyList<TeamMemberForkV1> Forks)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonInclude]
    internal PendingTeamPublication? PendingPublication { get; init; }
}

/// <summary>
/// One row of <c>GET /api/workspaces/{id}/team-members</c>. <see cref="AdoptableRevision"/>
/// names a newer catalogue revision the Owner may adopt into a fork or a live activation.
/// </summary>
public sealed record TeamMemberEntryV1(
    string Id, string Source, string Title, string Aspect, string Kind, bool StartsActive, string Revision, string Digest,
    string? ForkOf, string? AdoptableRevision, TeamMemberDescriptorV1 Descriptor, TeamMemberActivationV1? Activation)
{
    /// <summary>The fields of <see cref="AdoptableRevision"/> that need the Owner (AGT-5654); null when none do or for a custom role.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TeamMemberRoleFieldChange>? NeedsOwner { get; init; }
}

public sealed record TeamMemberListResponse(string WorkspaceId, IReadOnlyList<TeamMemberEntryV1> TeamMembers)
{
    public IReadOnlyList<TeamMemberActivationV1> Instances { get; init; } = [];
    /// <summary>The model categories a team member's settings can choose (AGT-4977).</summary>
    public IReadOnlyList<string> ModelCategories { get; init; } = AgentStudio.Cli.TeamMemberModelCategory.Categories;
    /// <summary>When the first dated standing grant of a serving member ends (AGT-5417); null without one.</summary>
    public DateTime? PermissionEndsAtUtc { get; init; }
    /// <summary>The Owner's duration of this team's grants (AGT-5466), one of <see cref="TeamGrantDurations"/>.</summary>
    public string PermissionDuration { get; init; } = TeamGrantDurations.Default;
    /// <summary>True when a serving member holds a grant that lasts until the Owner ends it.</summary>
    public bool PermissionUntilEnded { get; init; }
    /// <summary>The serving members whose grant paused after 30 days without a completed run.</summary>
    public IReadOnlyList<PausedTeamGrant> PausedPermissions { get; init; } = [];
    /// <summary>Why the team stands still (AGT-5391); null while it works.</summary>
    public TeamStandstill? Standstill { get; init; }
}

/// <summary>
/// Application-owned team member activations and forks per workspace (team member team
/// PT-1, decision PT-D1 option B), stored under
/// <c>.metadata/team-members/&lt;workspace&gt;.json</c> and written only through
/// <c>/api/workspaces/{id}/team-members</c>. Activation needs the Owner and a fresh
/// step-up, records the descriptor revision and digest, and starts in
/// <see cref="TeamMemberStates.Shadow"/> for one report period. Pause, resume,
/// deactivate, fork and adopt need the Owner; adopting into a live activation
/// also needs a step-up, because it changes what runs. A catalogue revision that
/// changes only knowledge needs neither: Studio takes it over at its start
/// (<see cref="TakeOverKnowledge"/>). Every change goes to the IAM audit. PT-2 creates its principal and grant during activation;
/// scheduling (PT-3) reads these records. No occurrence runs from here.
/// </summary>
public sealed partial class TeamMemberActivationStore
{
    public const int MaxReasonLength = 500;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = TeamMemberDataNames.StorageResolver,
        WriteIndented = true };

    private readonly object _gate = new();
    private readonly string? _root;
    private readonly TeamMemberCatalogue _catalogue;
    private readonly AccessSecurityStore _security;
    private readonly Func<string, string?> _resolveWorkspace;
    private readonly TimeProvider _time;
    private readonly TeamMemberSchedulingService? _scheduling;
    private readonly TeamMemberNotesService? _notes;
    private readonly string? _studioDataRoot;
    private readonly WorkspaceQuotaService? _quota;
    private readonly SteeringScopeResolver? _steering;
    private readonly TeamMemberCatalogue? _installationCatalogue;
    private readonly Func<string, ProjectRecord?> _findProject;
    private readonly Func<string, string?> _workspaceName;
    private readonly TeamMemberNameJournal _nameJournal;
    private readonly TeamMemberNamingSettings? _namingSettings;
    private readonly AgentStudio.DecisionRecords.StudioDecisionStore? _versions;
    private bool _identitiesMigrated;
    private bool _namesMigrated;
    private readonly Dictionary<string, TeamMemberWorkspaceStateV1> _states = new(StringComparer.Ordinal);

    public TeamMemberActivationStore(IConfiguration config, TeamMemberCatalogue catalogue, AccessSecurityStore security,
        AgentStudio.Registry.WorkspaceRegistry workspaces, TimeProvider time,
        TeamMemberSchedulingService scheduling, WorkspaceQuotaService quota, SteeringScopeResolver steering,
        ProjectRegistry projects, TeamMemberNotesService? notes = null, TeamMemberNamingSettings? namingSettings = null,
        AgentStudio.DecisionRecords.StudioDecisionStore? versions = null)
        : this(string.IsNullOrWhiteSpace(config["TaskRepository"]) ? null
            : TeamMemberStorageFolders.Migrate(Path.Combine(config["TaskRepository"]!, ".metadata", "team-members")),
            catalogue, security, id => workspaces.Find(id)?.Id, time, projects.FindById,
            id => workspaces.Find(id)?.DisplayName, namingSettings)
    {
        _scheduling = scheduling;
        _notes = notes;
        _studioDataRoot = StudioDataGit.Root(config);
        _quota = quota;
        _steering = steering;
        _installationCatalogue = InstallationModelWatch.InstallationCatalogue(catalogue);
        _versions = versions;
    }

    /// <param name="resolveWorkspace">Returns the canonical workspace id, or null for an unknown workspace.</param>
    public TeamMemberActivationStore(string? root, TeamMemberCatalogue catalogue, AccessSecurityStore security,
        Func<string, string?> resolveWorkspace, TimeProvider time,
        Func<string, ProjectRecord?>? findProject = null, Func<string, string?>? workspaceName = null,
        TeamMemberNamingSettings? namingSettings = null)
    {
        _root = root;
        _nameJournal = new(root);
        _namingSettings = namingSettings;
        _catalogue = catalogue;
        _security = security;
        _resolveWorkspace = resolveWorkspace;
        _time = time;
        _findProject = findProject ?? (_ => null);
        _workspaceName = workspaceName ?? (_ => null);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private void ValidatePool(TeamMemberWorkspaceStateV1 state, string teamMemberId, TeamMemberBudgetV1 allowance)
    {
        if (_scheduling is null || _quota is null || state.WorkspaceId == InstallationModelWatch.ScopeId) return;
        var active = state.Activations.Where(a => (a.State is TeamMemberStates.Active or TeamMemberStates.Shadow)
            && a.TeamMemberId != teamMemberId).ToArray();
        var snapshot = _quota.Snapshot(state.WorkspaceId);
        var pool = _scheduling.Budget(state.WorkspaceId, Now,
            snapshot.Limits?.ModelTokensPerWeek, active).PoolTokens;
        if (active.Sum(a => (long)a.Allowance.TokensPerWeek) + allowance.TokensPerWeek > pool)
            throw new SecurityOperationException(409, "team-member-pool-overallocated",
                "Active team member allowances exceed the workspace team member pool.");
    }

    public TeamMemberListResponse List(string workspaceId) => WithSnapshot(workspaceId, snapshot => snapshot);

    internal IDisposable? TryGuardAssignmentPublication(Func<IDisposable?> acquire)
        => AssignmentPublicationGuard.TryEnter(_gate, acquire);

    /// <summary>Keep activation mutations excluded until a short, synchronous dependent write completes.</summary>
    internal T WithSnapshot<T>(string workspaceId, Func<TeamMemberListResponse, T> use)
    {
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var now = Now;
            var entries = new List<TeamMemberEntryV1>();
            foreach (var entry in Catalogue(state).Entries)
            {
                if (entry.Descriptor.Id == SteeringPolicy.Id && HasSteeringIdFork(state)) continue;
                var activation = ActivationOf(state, entry.Descriptor.Id);
                var adoptable = activation is not null && NewerRole(state, activation) is not null ? entry.Descriptor.Revision : null;
                entries.Add(Entry(entry.Descriptor, entry.Digest, TeamMemberSources.Catalogue, null, adoptable, activation, now) with
                    { NeedsOwner = activation is null ? null : OwnerFields(state, activation) });
            }
            foreach (var fork in state.Forks.OrderBy(fork => fork.Id, StringComparer.Ordinal))
            {
                var latest = fork.Revisions[^1];
                var basis = _catalogue.Find(fork.ForkOf);
                var activation = ActivationOf(state, fork.Id);
                var adoptable = basis is not null && basis.Digest != latest.BasedOnDigest ? basis.Descriptor.Revision
                    : activation is { State: not (TeamMemberStates.Inactive or TeamMemberStates.Retired) } &&
                        activation.DescriptorDigest != latest.Digest ? latest.Revision : null;
                entries.Add(Entry(latest.Descriptor, latest.Digest, TeamMemberSources.Fork, fork.ForkOf, adoptable,
                    activation, now));
            }
            return use(new TeamMemberListResponse(state.WorkspaceId, entries)
            {
                Instances = state.Activations.Select(activation => Project(activation, now) with
                    { NeedsOwner = OwnerFields(state, activation) }).ToArray(),
            });
        }
    }

    public TeamMemberActivationV1 Activate(string workspaceId, string teamMemberId, TeamMemberActivateRequest request, HumanPrincipal owner)
        => Activate(workspaceId, teamMemberId, request, owner.User.Id, () => _security.ConsumeTeamMemberActivationStepUp(owner));

    private TeamMemberActivationV1 Activate(string workspaceId, string teamMemberId, TeamMemberActivateRequest request,
        string ownerId, Action? stepUp, TeamMemberSteeringChangePreview? approvedSteering = null,
        TeamMemberPlace? requestedPlace = null, TeamMemberRenameRequest? identity = null,
        string? existingInstanceId = null, TeamMemberActivationV1? copySource = null, TeamMemberHiring? hiring = null)
    {
        var reason = Reason(request.Reason);
        _security.RequireTeamMemberOwner(ownerId);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var (source, descriptor, digest) = Descriptor(state, teamMemberId);
            var existing = existingInstanceId is not null ? RequireInstance(workspaceId, existingInstanceId)
                : requestedPlace is null ? ActivationOf(state, teamMemberId) : null;
            if (existing?.State == TeamMemberStates.Retired) throw NotActive();
            if (existing is not null && existing.State != TeamMemberStates.Inactive)
                throw new SecurityOperationException(409, "team-member-active",
                    "This team member is already activated. Deactivate it first, or adopt a newer revision.");
            var steering = teamMemberId == SteeringPolicy.Id && source == TeamMemberSources.Catalogue
                ? ConfirmSteering(state.WorkspaceId, request, approvedSteering) : null;
            if (approvedSteering is not null && steering is null)
                throw new SecurityOperationException(409, "steering-preview-required", "The Steering scope has changed.");
            var place = steering is null ? requestedPlace ?? DefaultPlace(state.WorkspaceId)
                : new TeamMemberPlace(TeamMemberPlaces.Project, steering.ProjectId);
            if (requestedPlace is not null && requestedPlace != place)
                throw new SecurityOperationException(409, "steering-preview-required", "The requested place must match the Steering preview.");
            if (existing?.Place is { } savedPlace && savedPlace != place)
                throw new SecurityOperationException(409, "team-member-place-fixed",
                    "Create a team member at the new place after retiring the previous team member.");
            hiring ??= existing?.Hiring;
            if (hiring is not null)
            {
                descriptor = hiring.Apply(descriptor);
                digest = TeamMemberDescriptorDigest.Compute(descriptor);
            }
            var startsActive = hiring is null && descriptor.Id == "deployment-hosting" && descriptor.StartsActive == true;
            var activation = BuildActivation(state, request, ownerId, source, descriptor, digest, existing, steering, place, identity,
                startsActive: startsActive);
            if (hiring is not null)
                activation = activation with { Hiring = hiring, ShadowUntil = hiring.IsShadow
                    ? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc) : activation.ShadowUntil };
            stepUp?.Invoke();
            if (copySource is not null)
            {
                try { _notes?.CopyPreferences(copySource, activation, activation.ActivatedAt); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    SilentCatch.Warn(ex, "Could not copy the team member's owner preferences.");
                    throw new SecurityOperationException(503, "team-member-notes-unavailable",
                        "The owner preferences could not be copied. Check the project checkout and try again.");
                }
            }
            _security.ActivateTeamMemberPrincipal(state.WorkspaceId, activation, ownerId);
            SaveLocked(state with { Activations = Replace(state.Activations, activation) });
            AuditActivation(state.WorkspaceId, activation, reason);
            return activation;
        }
    }

    private TeamMemberActivationV1 BuildActivation(TeamMemberWorkspaceStateV1 state,
        TeamMemberActivateRequest request, string ownerId, string source, TeamMemberDescriptorV1 descriptor, string digest,
        TeamMemberActivationV1? existing, SteeringBinding? steering, TeamMemberPlace place, TeamMemberRenameRequest? identity,
        bool preview = false, IReadOnlySet<string>? reservedHandles = null, bool startsActive = false)
    {
        var project = place.Kind == TeamMemberPlaces.Project ? _findProject(place.Id) : null;
        if (!preview) ValidatePlacement(state, descriptor, place, existing?.InstanceId);
        var settings = new TeamMemberActivationSettingsV1(request.Attributes, request.Allowance,
            steering is not null ? new([steering.ProjectId], [steering.Area])
                : place.Kind == TeamMemberPlaces.Project ? BindProject(descriptor, request.Scope, place.Id, project?.DisplayName)
                : request.Scope);
        var (attributes, allowance, scope) = Effective(descriptor, settings, "invalid-activation", ProjectId(place));
        if (place.Kind == TeamMemberPlaces.Project && steering is null)
            scope = scope with { Projects = [place.Id] };
        if (!preview) ValidatePool(state, existing?.TeamMemberId ?? "", allowance);
        var legacyKey = (place.Kind is TeamMemberPlaces.Workspace or TeamMemberPlaces.Installation || steering is not null)
            && !state.Activations.Any(value => value.TeamMemberId == descriptor.Id);
        var instanceId = existing?.InstanceId ?? NewInstanceId(state, descriptor.Id, place, legacyKey);
        var recordKey = existing?.TeamMemberId ?? (legacyKey ? descriptor.Id : instanceId);
        // A random naming strategy needs a stable draw when template checks rebuild the planned instance.
        var namingRandom = preview ? new Random(int.Parse(instanceId.AsSpan(4, 7),
            System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture)) : null;
        var (name, handle, alias) = existing is not null ? (existing.Name!, existing.Handle!, null)
            : NewTeamMemberIdentity(state, descriptor, place, instanceId, identity, reservedHandles, namingRandom);
        var now = Now;
        var lastRevision = existing?.ActivationRevision ?? 0;
        if (steering is not null)
            lastRevision = state.Activations.Where(value => value.Steering is not null)
                .Select(value => value.ActivationRevision).DefaultIfEmpty().Max();
        var revision = lastRevision + 1;
        var operations = TeamMemberAutonomy.Grantable(descriptor, attributes.Autonomy);
        var activationState = startsActive ? TeamMemberStates.Active : TeamMemberStates.Shadow;
        var shadowUntil = startsActive ? now.AddTicks(-1)
            : descriptor.Id == CardStewardRole.Id ? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)
            : now + (descriptor.Id == "operations-warden" ? TimeSpan.FromDays(14)
                : TeamMemberDescriptorValidator.ReportPeriod(descriptor.Cadence));
        return new TeamMemberActivationV1(recordKey, source, activationState, revision, descriptor.Revision, digest,
            descriptor, settings, attributes, allowance, scope, operations, now, ownerId,
            shadowUntil, null, null,
            [.. (existing?.History ?? []), new TeamMemberActivationEventV1(now, ownerId, "activate", activationState,
                revision, descriptor.Revision, digest, Reason(request.Reason))])
        {
            InstanceId = instanceId, Place = place, Name = name, DisplayName = name, Handle = handle,
            RoleId = descriptor.Id, Steering = steering,
            PreviousHandles = existing?.PreviousHandles ?? (alias is null ? [] : [alias]),
            NameHistory = existing?.NameHistory ?? [],
        };
    }

    private void AuditActivation(string workspaceId, TeamMemberActivationV1 activation, string? reason) =>
        _security.AppendTeamMemberAudit(activation.ActivatedBy, "team-member.activate", workspaceId, activation.TeamMemberId, new
        {
            instanceId = activation.InstanceId, source = activation.Source, state = activation.State,
            activationRevision = activation.ActivationRevision, descriptorRevision = activation.DescriptorRevision,
            descriptorDigest = activation.DescriptorDigest, attributes = activation.Attributes, allowance = activation.Allowance,
            scope = activation.Scope, operations = activation.Operations, activation.ShadowUntil, reason, steering = activation.Steering,
        });

    public TeamMemberActivationV1 ChangeAttributes(string workspaceId, string teamMemberId,
        TeamMemberAttributeChangeRequest request, HumanPrincipal owner, int? expectedRevision = null)
        => ChangeAttributes(workspaceId, teamMemberId, request, owner.User.Id,
            () => _security.ConsumeTeamMemberActivationStepUp(owner), patch: false, expectedRevision);

    internal TeamMemberActivationV1 ApplyApprovedChange(string workspaceId, string teamMemberId,
        TeamMemberOperatorChangeRequest request, string ownerId)
    {
        var change = new TeamMemberChangeRequest(request.Reason);
        return request switch
        {
            { Action: "activate", Attributes: null } when request.Steering is null || teamMemberId == SteeringPolicy.Id =>
                Activate(workspaceId, teamMemberId, new(Reason: request.Reason, SteeringConfirmation: request.Steering?.Confirmation),
                    ownerId, stepUp: null, approvedSteering: request.Steering),
            { Action: "pause", Attributes: null, Steering: null } => Pause(workspaceId, teamMemberId, change, ownerId),
            { Action: "resume", Attributes: null, Steering: null } => Resume(workspaceId, teamMemberId, change, ownerId),
            { Action: "deactivate", Attributes: null, Steering: null } => Deactivate(workspaceId, teamMemberId, change, ownerId),
            { Action: "attributes", Attributes: { } attributes, Steering: null } when IsSingleAttribute(attributes) =>
                ChangeAttributes(workspaceId, teamMemberId, new(attributes, request.Reason), ownerId, stepUp: null, patch: true),
            _ => throw new SecurityOperationException(400, "invalid-team-member-change",
                "Choose activate, pause, resume, deactivate, or a change to one attribute."),
        };
    }

    private static bool IsSingleAttribute(TeamMemberAttributesOverrideV1 attributes)
        => attributes.ModelCategory is null && new object?[] { attributes.Focus, attributes.Autonomy, attributes.RiskAppetite,
            attributes.Thoroughness, attributes.SignalThreshold }.Count(value => value is not null) == 1;

    private TeamMemberActivationV1 ChangeAttributes(string workspaceId, string teamMemberId,
        TeamMemberAttributeChangeRequest request, string ownerId, Action? stepUp, bool patch, int? expectedRevision = null)
    {
        _security.RequireTeamMemberOwner(ownerId);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var current = ActivationOf(state, teamMemberId) ?? throw NotActive();
            RequireNormalLifecycle(current);
            if (current.Steering is not null) throw SteeringReactivationRequired();
            if (current.State is TeamMemberStates.Inactive or TeamMemberStates.Retired) throw NotActive();
            if (expectedRevision is not null && current.ActivationRevision != expectedRevision)
                throw new SecurityOperationException(409, "team-member-settings-changed", "The member settings changed. Propose the change again.");
            if (request.Attributes is null || request.ResetModelCategory && request.Attributes.ModelCategory is not null)
                throw new SecurityOperationException(400, "invalid-team-member-attributes",
                    "Provide attributes and either set or reset the model category.");
            var saved = current.Settings.Attributes;
            var modelCategory = request.ResetModelCategory ? null
                : request.Attributes.ModelCategory ?? saved?.ModelCategory;
            var changes = request.Attributes with { ModelCategory = null };
            if (patch && saved is not null)
                changes = new(changes.Focus ?? saved.Focus, changes.Autonomy ?? saved.Autonomy,
                    changes.RiskAppetite ?? saved.RiskAppetite, changes.Thoroughness ?? saved.Thoroughness,
                    changes.SignalThreshold ?? saved.SignalThreshold);
            else if ((request.ResetModelCategory || request.Attributes.ModelCategory is not null)
                && changes == new TeamMemberAttributesOverrideV1())
                changes = saved ?? changes;
            var settings = current.Settings with { Attributes = changes with { ModelCategory = modelCategory } };
            var (attributes, _, _) = Effective(current.Descriptor, settings, "invalid-team-member-attributes", ProjectId(current.Place));
            stepUp?.Invoke();
            var now = Now;
            var revision = current.ActivationRevision + 1;
            var changed = current with
            {
                ActivationRevision = revision, Settings = settings, Attributes = attributes,
                Operations = TeamMemberAutonomy.Grantable(current.Descriptor, attributes.Autonomy),
                History = [.. current.History, new TeamMemberActivationEventV1(now, ownerId,
                    "attributes", current.State, revision, current.DescriptorRevision,
                    current.DescriptorDigest, Reason(request.Reason))],
            };
            _security.ActivateTeamMemberPrincipal(state.WorkspaceId, changed, ownerId);
            SaveLocked(state with { Activations = Replace(state.Activations, changed) });
            _security.AppendTeamMemberAudit(ownerId, "team-member.attributes.change", state.WorkspaceId,
                teamMemberId, new { revision, attributes, modelCategory, request.Reason });
            return changed;
        }
    }

    public TeamMemberActivationV1 Pause(string workspaceId, string teamMemberId, TeamMemberChangeRequest request, HumanPrincipal owner)
        => Pause(workspaceId, teamMemberId, request, owner.User.Id);

    private TeamMemberActivationV1 Pause(string workspaceId, string teamMemberId, TeamMemberChangeRequest request, string ownerId)
        => Transition(workspaceId, teamMemberId, request, ownerId, "pause", (activation, now) => activation.State switch
        {
            TeamMemberStates.Paused => null,
            TeamMemberStates.Inactive or TeamMemberStates.Retired => throw NotActive(),
            _ => activation with { State = TeamMemberStates.Paused, PausedAt = now },
        });

    public (TeamMemberActivationV1 From, TeamMemberActivationV1 To) Rebalance(
        string workspaceId, string fromId, string toId, int tokens, string actor, DateTime now)
    {
        if (tokens <= 0 || fromId == toId)
            throw new TeamMemberManagerRefusal("budget-target-forbidden");
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var source = ActivationOf(state, fromId) ?? throw new TeamMemberManagerRefusal("team-member-not-active");
            var to = ActivationOf(state, toId) ?? throw new TeamMemberManagerRefusal("team-member-not-active");
            if ((source.RoleId ?? source.Descriptor.Id) is "budget-steward" or "chief-of-staff"
                || (to.RoleId ?? to.Descriptor.Id) is "budget-steward" or "chief-of-staff")
                throw new TeamMemberManagerRefusal("budget-target-forbidden");
            if (source.State is not (TeamMemberStates.Active or TeamMemberStates.Shadow)
                || to.State is not (TeamMemberStates.Active or TeamMemberStates.Shadow)
                || tokens > source.Allowance.TokensPerWeek)
                throw new TeamMemberManagerRefusal("allowance-unavailable");
            var nextFrom = source with { Allowance = source.Allowance with
                { TokensPerWeek = source.Allowance.TokensPerWeek - tokens },
                History = [.. source.History, new TeamMemberActivationEventV1(now, actor, "rebalance-out",
                    source.State, source.ActivationRevision, source.DescriptorRevision, source.DescriptorDigest, tokens.ToString())] };
            var nextTo = to with { Allowance = to.Allowance with
                { TokensPerWeek = to.Allowance.TokensPerWeek + tokens },
                History = [.. to.History, new TeamMemberActivationEventV1(now, actor, "rebalance-in",
                    to.State, to.ActivationRevision, to.DescriptorRevision, to.DescriptorDigest, tokens.ToString())] };
            SaveLocked(state with { Activations = Replace(Replace(state.Activations, nextFrom), nextTo) });
            return (nextFrom, nextTo);
        }
    }

    public TeamMemberActivationV1 ManagerPause(string workspaceId, string teamMemberId, string actor, DateTime now)
    {
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var current = ActivationOf(state, teamMemberId) ?? throw new TeamMemberManagerRefusal("team-member-not-active");
            if (current.State is not (TeamMemberStates.Active or TeamMemberStates.Shadow))
                throw new TeamMemberManagerRefusal("team-member-not-active");
            var next = current with { State = TeamMemberStates.Paused, PausedAt = now,
                History = [.. current.History, new TeamMemberActivationEventV1(now, actor, "manager-pause",
                    TeamMemberStates.Paused, current.ActivationRevision, current.DescriptorRevision,
                    current.DescriptorDigest, null)] };
            SaveLocked(state with { Activations = Replace(state.Activations, next) });
            return next;
        }
    }

    public TeamMemberActivationV1 Resume(string workspaceId, string teamMemberId, TeamMemberChangeRequest request, HumanPrincipal owner)
        => Resume(workspaceId, teamMemberId, request, owner.User.Id);

    private TeamMemberActivationV1 Resume(string workspaceId, string teamMemberId, TeamMemberChangeRequest request, string ownerId)
        => Transition(workspaceId, teamMemberId, request, ownerId, "resume", (activation, now) => activation.State switch
        {
            TeamMemberStates.Paused => activation with
            {
                State = now < activation.ShadowUntil ? TeamMemberStates.Shadow : TeamMemberStates.Active, PausedAt = null,
            },
            TeamMemberStates.Inactive or TeamMemberStates.Retired => throw NotActive(),
            _ => null,
        });

    /// <summary>Needs no step-up: taking authority away never waits for a second factor.</summary>
    public TeamMemberActivationV1 Deactivate(string workspaceId, string teamMemberId, TeamMemberChangeRequest request, HumanPrincipal owner)
        => Deactivate(workspaceId, teamMemberId, request, owner.User.Id);

    private TeamMemberActivationV1 Deactivate(string workspaceId, string teamMemberId, TeamMemberChangeRequest request, string ownerId)
        => Transition(workspaceId, teamMemberId, request, ownerId, "deactivate", (activation, now) => activation.State switch
        {
            TeamMemberStates.Inactive => null,
            TeamMemberStates.Retired => throw NotActive(),
            _ => activation with { State = TeamMemberStates.Inactive, PausedAt = null, DeactivatedAt = now },
        });

    public TeamMemberActivationV1 Retire(string workspaceId, string teamMemberId, TeamMemberChangeRequest request, HumanPrincipal owner)
        => RetireAuthorized(workspaceId, teamMemberId, request, owner.User.Id);

    internal TeamMemberActivationV1 RetireAuthorized(string workspaceId, string teamMemberId, TeamMemberChangeRequest request,
        string ownerId, string? actingIdentity = null)
        => Transition(workspaceId, teamMemberId, request, ownerId, "retire", (activation, now) => activation.State switch
        {
            TeamMemberStates.Retired => null,
            _ => activation with { State = TeamMemberStates.Retired, PausedAt = null, DeactivatedAt = now },
        }, actingIdentity);

    /// <summary>Emergency team stop leaves descriptor snapshots and history available for later reactivation.</summary>
    public IReadOnlyList<string> StopAll(string workspaceId, HumanPrincipal owner)
    {
        _security.RequireTeamMemberOwner(owner);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var principalIds = _security.StopAllTeamMemberPrincipals(state.WorkspaceId, owner.User.Id);
            var now = Now;
            var activations = state.Activations.Select(activation => activation.State is TeamMemberStates.Inactive or TeamMemberStates.Retired
                ? activation : activation with
                {
                    State = TeamMemberStates.Inactive, PausedAt = null, DeactivatedAt = now,
                    History = [.. activation.History, new TeamMemberActivationEventV1(now, owner.User.Id, "stop-all",
                        TeamMemberStates.Inactive, activation.ActivationRevision, activation.DescriptorRevision,
                        activation.DescriptorDigest, "Emergency team stop")],
                }).ToList();
            SaveLocked(state with { Activations = activations });
            return principalIds;
        }
    }

    /// <summary>Copies a catalogue descriptor into a custom Agent role of this workspace with its own revision chain.</summary>
    public TeamMemberForkV1 Fork(string workspaceId, string teamMemberId, TeamMemberForkRequest request, HumanPrincipal owner)
    {
        var reason = Reason(request.Reason);
        _security.RequireTeamMemberOwner(owner);
        if (teamMemberId == SteeringPolicy.Id)
            throw new SecurityOperationException(409, "team-member-fork-denied", "Steering is bound to the approved workspace role.");
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var basis = _catalogue.Find(teamMemberId);
            if (basis is null)
                throw state.Forks.Any(fork => fork.Id == teamMemberId)
                    ? new SecurityOperationException(409, "fork-source-not-catalogue", "Choose a catalogue Agent role to fork.")
                    : TeamMemberNotFound(teamMemberId);
            var id = request.Id?.Trim() ?? "";
            if (id.Length > 64 || !TeamMemberSlug.Pattern().IsMatch(id))
                throw new SecurityOperationException(400, "invalid-fork", "A custom Agent role ID is a lowercase slug of at most 64 characters.");
            if (_catalogue.Find(id) is not null || state.Forks.Any(fork => fork.Id == id))
                throw new SecurityOperationException(409, "team-member-exists", $"An Agent role with ID '{id}' already exists.");
            var overrides = new TeamMemberForkOverridesV1(request.Title, request.Charter, request.Attributes, request.Budget, request.Scope);
            var now = Now;
            var revision = ForkRevision(now, 1);
            var descriptor = ForkDescriptor(basis.Descriptor, id, revision, overrides, "invalid-fork");
            var fork = new TeamMemberForkV1(id, teamMemberId, overrides,
                [new TeamMemberForkRevisionV1(revision, TeamMemberDescriptorDigest.Compute(descriptor), basis.Descriptor.Revision,
                    basis.Digest, descriptor, now, owner.User.Id, reason)], now, owner.User.Id);
            SaveLocked(state with { Forks = [.. state.Forks, fork] });
            _security.AppendTeamMemberAudit(owner.User.Id, "team-member.fork", state.WorkspaceId, id, new
            {
                forkOf = teamMemberId, revision, digest = fork.Revisions[0].Digest, basedOnRevision = basis.Descriptor.Revision,
                basedOnDigest = basis.Digest, reason,
            });
            return fork;
        }
    }

    /// <summary>
    /// Adopts the current catalogue revision: a fork gains a new revision built
    /// from it and the fork's own changes; a live activation then runs the new
    /// descriptor. Changing what a live activation runs needs a fresh step-up.
    /// </summary>
    public TeamMemberEntryV1 Adopt(string workspaceId, string teamMemberId, TeamMemberChangeRequest request, HumanPrincipal owner)
    {
        var reason = Reason(request.Reason);
        _security.RequireTeamMemberOwner(owner);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var activation = ActivationOf(state, teamMemberId);
            if (activation is not null) RequireNormalLifecycle(activation);
            teamMemberId = activation?.RoleId ?? teamMemberId;
            if (teamMemberId == SteeringPolicy.Id && !HasSteeringIdFork(state)) throw SteeringReactivationRequired();
            var now = Now;
            var fork = state.Forks.FirstOrDefault(candidate => candidate.Id == teamMemberId);
            var catalogueEntry = fork is null ? _catalogue.Find(teamMemberId) ?? throw TeamMemberNotFound(teamMemberId) : null;
            var basis = fork is null ? catalogueEntry! : _catalogue.Find(fork.ForkOf)
                ?? throw new SecurityOperationException(409, "catalogue-entry-missing",
                    $"The catalogue no longer has '{fork.ForkOf}', so there is no revision to adopt.");
            var live = activation is not null && IsLive(activation);

            TeamMemberDescriptorV1 descriptor;
            string digest;
            var forks = state.Forks;
            if (fork is not null)
            {
                var latest = fork.Revisions[^1];
                if (latest.BasedOnDigest == basis.Digest)
                {
                    if (!live || activation!.DescriptorDigest == latest.Digest) throw AlreadyCurrent();
                    (descriptor, digest) = (latest.Descriptor, latest.Digest);
                }
                else
                {
                    var revision = ForkRevision(now, fork.Revisions.Count + 1);
                    descriptor = ForkDescriptor(basis.Descriptor, fork.Id, revision, fork.Overrides, "adopt-conflict");
                    digest = TeamMemberDescriptorDigest.Compute(descriptor);
                    forks = [.. state.Forks.Where(candidate => candidate.Id != fork.Id), fork with
                    {
                        Revisions = [.. fork.Revisions, new TeamMemberForkRevisionV1(revision, digest, basis.Descriptor.Revision,
                            basis.Digest, descriptor, now, owner.User.Id, reason)],
                    }];
                }
            }
            else
            {
                if (!live || activation!.DescriptorDigest == RoleOf(activation, basis.Descriptor, basis.Digest).Digest) throw AlreadyCurrent();
                (descriptor, digest) = (basis.Descriptor, basis.Digest);
            }

            var activations = state.Activations;
            if (live)
            {
                var place = activation!.Place!;
                ValidatePlacement(state, descriptor, place, activation.InstanceId);
                (descriptor, digest) = RoleOf(activation, descriptor, digest);
                var adopted = RunRole(activation, descriptor, digest, now, owner.User.Id, "adopt", reason);
                ValidatePool(state, activation.TeamMemberId, adopted.Allowance);
                _security.ConsumeTeamMemberActivationStepUp(owner);
                activations = Replace(activations, adopted);
            }
            var next = state with { Activations = activations, Forks = forks };
            if (live && ActivationOf(next, activation!.InstanceId!) is { } updated)
                _security.ActivateTeamMemberPrincipal(state.WorkspaceId, updated, owner.User.Id);
            SaveLocked(next);
            _security.AppendTeamMemberAudit(owner.User.Id, "team-member.adopt", state.WorkspaceId, teamMemberId, new
            {
                source = fork is null ? TeamMemberSources.Catalogue : TeamMemberSources.Fork, catalogueRevision = basis.Descriptor.Revision,
                descriptorRevision = descriptor.Revision, descriptorDigest = digest, activationUpdated = live, reason,
            });
            return Entry(descriptor, digest, fork is null ? TeamMemberSources.Catalogue : TeamMemberSources.Fork, fork?.ForkOf, null,
                ActivationOf(next, activation?.InstanceId ?? teamMemberId), now);
        }
    }

    private TeamMemberActivationV1 Transition(string workspaceId, string teamMemberId, TeamMemberChangeRequest request,
        string ownerId, string action, Func<TeamMemberActivationV1, DateTime, TeamMemberActivationV1?> change,
        string? actingIdentity = null)
    {
        var reason = Reason(request.Reason);
        _security.RequireTeamMemberOwner(ownerId);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var now = Now;
            var stored = ActivationOf(state, teamMemberId);
            if (stored is null)
            {
                if (!teamMemberId.StartsWith("prs_", StringComparison.Ordinal)) Descriptor(state, teamMemberId);
                throw NotActive();
            }
            var current = Project(stored, now);
            var changed = change(current, now);
            if (changed is null) return current;
            if (action is "deactivate" or "retire") _security.StopTeamMemberPrincipal(state.WorkspaceId, current.InstanceId ?? current.TeamMemberId, ownerId,
                action == "retire" ? "team member retired" : "team member deactivated");
            changed = changed with
            {
                History = [.. current.History, new TeamMemberActivationEventV1(now, actingIdentity ?? ownerId, action, changed.State,
                    current.ActivationRevision, current.DescriptorRevision, current.DescriptorDigest, reason)],
            };
            SaveLocked(state with { Activations = Replace(state.Activations, changed) });
            _security.AppendTeamMemberAudit(ownerId, "team-member." + action, state.WorkspaceId, teamMemberId, new
            {
                from = current.State, state = changed.State, activationRevision = current.ActivationRevision,
                descriptorRevision = current.DescriptorRevision, descriptorDigest = current.DescriptorDigest, reason,
            });
            return changed;
        }
    }

    /// <summary>The shadow period ends by time; reads report it as active from then on.</summary>
    private static TeamMemberActivationV1 Project(TeamMemberActivationV1 activation, DateTime now)
        => activation.State == TeamMemberStates.Shadow && !IsHiringShadow(activation) && now >= activation.ShadowUntil
            ? activation with { State = TeamMemberStates.Active }
            : activation;

    private static TeamMemberEntryV1 Entry(TeamMemberDescriptorV1 descriptor, string digest, string source, string? forkOf,
        string? adoptable, TeamMemberActivationV1? activation, DateTime now)
        => new(descriptor.Id, source, descriptor.Title, descriptor.Aspect, descriptor.Kind, descriptor.StartsActive == true,
            descriptor.Revision, digest, forkOf, adoptable, descriptor, activation is null ? null : Project(activation, now));

    private (string Source, TeamMemberDescriptorV1 Descriptor, string Digest) Descriptor(TeamMemberWorkspaceStateV1 state, string teamMemberId)
    {
        if (Catalogue(state).Find(teamMemberId) is { } entry && (teamMemberId != SteeringPolicy.Id || !HasSteeringIdFork(state)))
            return (TeamMemberSources.Catalogue, entry.Descriptor, entry.Digest);
        var fork = state.Forks.FirstOrDefault(candidate => candidate.Id == teamMemberId) ?? throw TeamMemberNotFound(teamMemberId);
        return (TeamMemberSources.Fork, fork.Revisions[^1].Descriptor, fork.Revisions[^1].Digest);
    }

    private static TeamMemberActivationV1? ActivationOf(TeamMemberWorkspaceStateV1 state, string teamMemberId)
        => state.Activations.FirstOrDefault(activation => activation.InstanceId == teamMemberId)
            ?? state.Activations.Where(activation => activation.RoleId == teamMemberId &&
                    (activation.Place == DefaultPlace(state.WorkspaceId) || activation.Steering is not null))
                .OrderBy(activation => activation.State == TeamMemberStates.Retired)
                .ThenBy(activation => activation.History.FirstOrDefault()?.At ?? activation.ActivatedAt)
                .ThenBy(activation => activation.InstanceId, StringComparer.Ordinal).FirstOrDefault();

    private TeamMemberCatalogue Catalogue(TeamMemberWorkspaceStateV1 state)
        => state.WorkspaceId == InstallationModelWatch.ScopeId ? _installationCatalogue ?? _catalogue : _catalogue;

    private static IReadOnlyList<TeamMemberActivationV1> Replace(IReadOnlyList<TeamMemberActivationV1> activations, TeamMemberActivationV1 next)
        => [.. activations.Where(activation => activation.InstanceId != next.InstanceId), next];

    /// <summary>
    /// The attributes, allowance and scope an activation runs: the descriptor
    /// defaults with the Owner's settings applied. Focus areas stay those the
    /// descriptor names, A2 stays with managers, and scope only narrows.
    /// </summary>
    private static (TeamMemberAttributesV1, TeamMemberBudgetV1, TeamMemberScopeV1) Effective(
        TeamMemberDescriptorV1 descriptor, TeamMemberActivationSettingsV1 settings, string code, string? projectId = null)
    {
        var focus = settings.Attributes?.Focus;
        if (focus is not null && (descriptor.Attributes.Focus is null
                                  || focus.Keys.Any(key => !descriptor.Attributes.Focus.ContainsKey(key))))
            throw new SecurityOperationException(400, code, "Focus weights may only name the descriptor's focus areas.");
        var attributes = ApplyAttributes(descriptor.Attributes, settings.Attributes);
        var allowance = ApplyBudget(descriptor.Budget, settings.Allowance);
        var scope = Narrow(ProjectScope(descriptor, projectId), settings.Scope, code);
        var errors = new List<string>();
        TeamMemberDescriptorValidator.ValidateAttributes(descriptor.Kind, attributes, errors);
        if (settings.Attributes?.ModelCategory is { } category && !TeamMemberModelCategory.IsValid(category))
            errors.Add("Model category must be a published Token Economy capability tier.");
        TeamMemberDescriptorValidator.ValidateBudget(allowance, errors);
        TeamMemberDescriptorValidator.ValidateScope(scope, errors);
        if (errors.Count > 0) throw new SecurityOperationException(400, code, string.Join(" ", errors));
        return (attributes, allowance, scope);
    }

    private static TeamMemberAttributesV1 ApplyAttributes(TeamMemberAttributesV1 basis, TeamMemberAttributesOverrideV1? change)
        => change is null ? basis : new TeamMemberAttributesV1(
            change.Autonomy ?? basis.Autonomy, change.RiskAppetite ?? basis.RiskAppetite, change.Thoroughness ?? basis.Thoroughness,
            change.SignalThreshold ?? basis.SignalThreshold, change.Focus ?? basis.Focus);

    private static TeamMemberBudgetV1 ApplyBudget(TeamMemberBudgetV1 basis, TeamMemberAllowanceOverrideV1? change)
        => change is null ? basis : new TeamMemberBudgetV1(
            change.TokensPerWeek ?? basis.TokensPerWeek, change.SessionsPerWeek ?? basis.SessionsPerWeek,
            change.ProposalsPerWeek ?? basis.ProposalsPerWeek, change.DraftCardsPerWeek ?? basis.DraftCardsPerWeek,
            change.MinutesPerSession ?? basis.MinutesPerSession, change.InvestigationsPerWeek ?? basis.InvestigationsPerWeek);

    private static TeamMemberScopeV1 Narrow(TeamMemberScopeV1 basis, TeamMemberScopeNarrowingV1? narrowing, string code)
    {
        if (narrowing is null && basis.Hosts is null) return basis;
        narrowing ??= new();
        var projects = narrowing.Projects?.Select(project => project?.Trim() ?? "").ToList();
        if (projects is not null && !basis.Projects.Contains("*") && projects.Any(project => !basis.Projects.Contains(project)))
            throw new SecurityOperationException(400, code, "Scope may only narrow the descriptor's projects.");
        if (narrowing.Areas is not null && narrowing.Areas.Any(area => !basis.Areas.Contains(area)))
            throw new SecurityOperationException(400, code, "Scope may only narrow the descriptor's areas.");
        var excluded = (basis.ExcludedPaths ?? []).Concat(narrowing.ExcludedPaths ?? []).Distinct(StringComparer.Ordinal).ToList();
        var hosts = narrowing.Hosts?.Select(host => host?.Trim() ?? "").ToArray();
        if (hosts is not null && (basis.Hosts is null || !basis.Hosts.Contains("*") &&
            hosts.Any(host => !basis.Hosts.Contains(host, StringComparer.OrdinalIgnoreCase))))
            throw new SecurityOperationException(400, code, "Scope may only narrow the descriptor's hosts.");
        return new TeamMemberScopeV1(projects ?? basis.Projects, narrowing.Areas ?? basis.Areas,
            excluded.Count == 0 ? null : excluded, hosts ?? (basis.Hosts is null ? null : []));
    }

    private static TeamMemberDescriptorV1 ForkDescriptor(TeamMemberDescriptorV1 basis, string id, string revision,
        TeamMemberForkOverridesV1 overrides, string code)
    {
        var (attributes, budget, scope) = Effective(basis,
            new TeamMemberActivationSettingsV1(overrides.Attributes, overrides.Budget, overrides.Scope), code);
        var descriptor = basis with
        {
            Id = id, Revision = revision, StartsActive = null, Title = overrides.Title?.Trim() ?? basis.Title,
            // The scoped digest read belongs only to the shipped Operations warden.
            Operations = basis.Operations.Where(op => op != OperatorOperationIds.ToolUseRead).ToArray(),
            Charter = overrides.Charter?.Trim() ?? basis.Charter, Attributes = attributes, Budget = budget, Scope = scope,
            Model = basis.Model with { CapabilityClass = overrides.Attributes?.ModelCategory ?? basis.Model.CapabilityClass },
        };
        // Fork overrides cannot supply skills. The declarations come directly from the catalogue.
        var errors = TeamMemberDescriptorValidator.Validate(descriptor, fromPolicy: descriptor.Skills == basis.Skills);
        if (errors.Count > 0) throw new SecurityOperationException(400, code, string.Join(" ", errors));
        return descriptor;
    }

    /// <summary>A fork revision in the catalogue format; the sequence is the position in the fork's own chain.</summary>
    private static string ForkRevision(DateTime now, int sequence) => $"{now.Year}.{now.Month}.{sequence}";

    private static string? Reason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return null;
        var trimmed = reason.Trim();
        return trimmed.Length <= MaxReasonLength ? trimmed
            : throw new SecurityOperationException(400, "invalid-reason", $"A reason has at most {MaxReasonLength} characters.");
    }

    private string Workspace(string workspaceId)
        => workspaceId == InstallationModelWatch.ScopeId && _installationCatalogue is not null ? workspaceId
            : (string.IsNullOrWhiteSpace(workspaceId) ? null : _resolveWorkspace(workspaceId.Trim())) is { } id && SafeId().IsMatch(id)
            ? id
            : throw new SecurityOperationException(404, "workspace-not-found", $"Workspace '{workspaceId}' was not found.");

    private TeamMemberWorkspaceStateV1 StateLocked(string workspaceId)
    {
        MigrateIdentitiesLocked();
        MigrateNamesLocked();
        return RecoverTeamPublication(LoadLocked(workspaceId));
    }

    private TeamMemberWorkspaceStateV1 LoadLocked(string workspaceId)
    {
        if (_states.TryGetValue(workspaceId, out var cached)) return cached;
        var empty = new TeamMemberWorkspaceStateV1(1, workspaceId, [], []);
        var path = TeamMemberDataNames.ReadPath(PathFor(workspaceId));
        if (path is null || !File.Exists(path)) return _states[workspaceId] = empty;
        try
        {
            var loaded = JsonSerializer.Deserialize<TeamMemberWorkspaceStateV1>(File.ReadAllText(path), Json)
                ?? throw new JsonException("empty team member state");
            var migrated = TeamMemberModelCategoryMigration.Apply(loaded);
            if (migrated != loaded) SaveLocked(migrated);
            return _states[workspaceId] = migrated;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new SecurityOperationException(500, "team-member-store-unreadable",
                $"The team member records of workspace '{workspaceId}' could not be read: {ex.Message}");
        }
    }

    private void SaveLocked(TeamMemberWorkspaceStateV1 state)
    {
        using var change = _security?.BeginAuthorityChange();
        if (PathFor(state.WorkspaceId) is { } path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(state, Json));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }
        var previous = _states.GetValueOrDefault(state.WorkspaceId);
        _states[state.WorkspaceId] = state;
        RecordSettingsRevisions(previous, state);
    }

    /// <summary>
    /// AGT-4975: team member settings live only in this store, so every change of them gets
    /// the next revision in the version store and earlier revisions stay readable. A failed
    /// record is caught up by the next run capture, which compares the same digest.
    /// </summary>
    private void RecordSettingsRevisions(TeamMemberWorkspaceStateV1? previous, TeamMemberWorkspaceStateV1 state)
    {
        if (_versions is null) return;
        foreach (var activation in state.Activations)
        {
            var before = previous?.Activations.FirstOrDefault(row =>
                (row.InstanceId ?? row.TeamMemberId) == (activation.InstanceId ?? activation.TeamMemberId));
            var (digest, content) = AgentStudio.DecisionRecords.StudioVersionCapture.TeamMemberSettings(activation);
            if (before is not null && AgentStudio.DecisionRecords.StudioVersionCapture.TeamMemberSettings(before).Digest == digest)
                continue;
            try
            {
                _versions.Revision(AgentStudio.DecisionRecords.StudioVersionKinds.TeamMember,
                    activation.InstanceId ?? activation.TeamMemberId, digest, _time.GetUtcNow().UtcDateTime, content,
                    SettingsActor(before, activation));
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
            {
                SilentCatch.Warn(ex, "Team member settings revision could not be recorded.");
            }
        }
    }

    /// <summary>
    /// AGT-4976: the actor and reason of a settings change are those of the history event
    /// this save appended; a save without one (a migration) is the engine's.
    /// </summary>
    private static AgentStudio.DecisionRecords.StudioChangeActor SettingsActor(TeamMemberActivationV1? before,
        TeamMemberActivationV1 after)
    {
        var added = after.History.Skip(before?.History.Count ?? 0).LastOrDefault();
        return added is null
            ? new(AgentStudio.DecisionRecords.StudioChangeActorKinds.Engine, AgentStudio.DecisionRecords.StudioChangeActorKinds.Engine)
            : AgentStudio.DecisionRecords.StudioChangeActor.From(added.Actor, added.Reason);
    }

    private string? PathFor(string workspaceId) => _root is null ? null
        : workspaceId == InstallationModelWatch.ScopeId && _installationCatalogue is not null
            ? Path.Combine(Path.GetDirectoryName(_root)!, workspaceId, workspaceId + ".json")
            : Path.Combine(_root, workspaceId + ".json");

    private static SecurityOperationException TeamMemberNotFound(string teamMemberId)
        => new(404, "team-member-not-found", $"Agent role '{teamMemberId}' was not found in the catalogue or this workspace.");

    private static SecurityOperationException NotActive()
        => new(409, "team-member-not-active", "This team member is not activated in this workspace.");

    private static SecurityOperationException AlreadyCurrent()
        => new(409, "team-member-current", "This team member already runs the current catalogue revision.");

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$")]
    private static partial Regex SafeId();
}
