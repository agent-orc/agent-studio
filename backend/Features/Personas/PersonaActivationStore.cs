using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Cli;
using System.Text.RegularExpressions;
using AgentStudio.Security;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Shared;

namespace AgentStudio.Personas;

public static class PersonaStates
{
    /// <summary>The first report period after activation: the persona publishes to its own feed only.</summary>
    public const string Shadow = "shadow";
    public const string Active = "active";
    /// <summary>Scheduling stops; the grants stay.</summary>
    public const string Paused = "paused";
    /// <summary>Deactivated: grants revoked, history kept.</summary>
    public const string Inactive = "inactive";
    /// <summary>Terminal archive: feed and stats stay readable, and the principal is revoked.</summary>
    public const string Retired = "retired";
}

public static class PersonaSources
{
    public const string Catalogue = "catalogue";
    public const string Fork = "fork";
}

public sealed record PersonaAttributesOverrideV1(
    IReadOnlyDictionary<string, int>? Focus = null,
    string? Autonomy = null,
    string? RiskAppetite = null,
    int? Thoroughness = null,
    int? SignalThreshold = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelCategory = null);

public sealed record PersonaAllowanceOverrideV1(
    int? TokensPerWeek = null,
    int? SessionsPerWeek = null,
    int? ProposalsPerWeek = null,
    int? DraftCardsPerWeek = null,
    int? MinutesPerSession = null,
    int? InvestigationsPerWeek = null);

/// <summary>Narrows the descriptor scope: projects and areas pick a subset, excluded paths add to the descriptor's.</summary>
public sealed record PersonaScopeNarrowingV1(
    IReadOnlyList<string>? Projects = null,
    IReadOnlyList<string>? Areas = null,
    IReadOnlyList<string>? ExcludedPaths = null,
    IReadOnlyList<string>? Hosts = null);

public sealed record PersonaActivateRequest(
    PersonaAttributesOverrideV1? Attributes = null,
    PersonaAllowanceOverrideV1? Allowance = null,
    PersonaScopeNarrowingV1? Scope = null,
    string? Reason = null,
    string? SteeringConfirmation = null);

public sealed record PersonaChangeRequest(string? Reason = null);
public sealed record PersonaAttributeChangeRequest(PersonaAttributesOverrideV1 Attributes, string? Reason = null,
    bool ResetModelCategory = false);

public sealed record PersonaForkRequest(
    string Id,
    string? Title = null,
    string? Charter = null,
    PersonaAttributesOverrideV1? Attributes = null,
    PersonaAllowanceOverrideV1? Budget = null,
    PersonaScopeNarrowingV1? Scope = null,
    string? Reason = null);

/// <summary>What the Owner set at activation; re-applied when the activation adopts a new descriptor revision.</summary>
public sealed record PersonaActivationSettingsV1(
    PersonaAttributesOverrideV1? Attributes,
    PersonaAllowanceOverrideV1? Allowance,
    PersonaScopeNarrowingV1? Scope);

public sealed record PersonaActivationEventV1(
    DateTime At, string Actor, string Action, string State, int ActivationRevision,
    string DescriptorRevision, string DescriptorDigest, string? Reason);

/// <summary>
/// One persona's activation in one workspace. <see cref="Descriptor"/> is the
/// snapshot the activation runs, so a later catalogue revision never changes a
/// running persona until the Owner adopts it.
/// </summary>
public sealed record PersonaActivationV1(
    string PersonaId,
    string Source,
    string State,
    int ActivationRevision,
    string DescriptorRevision,
    string DescriptorDigest,
    PersonaDescriptorV1 Descriptor,
    PersonaActivationSettingsV1 Settings,
    PersonaAttributesV1 Attributes,
    PersonaBudgetV1 Allowance,
    PersonaScopeV1 Scope,
    IReadOnlyList<string> Operations,
    DateTime ActivatedAt,
    string ActivatedBy,
    DateTime ShadowUntil,
    DateTime? PausedAt,
    DateTime? DeactivatedAt,
    IReadOnlyList<PersonaActivationEventV1> History)
{
    /// <summary>Stable instance identity. PersonaId also accepts the historical workspace record key.</summary>
    public string? InstanceId { get; init; }
    public string? RoleId { get; init; }
    public PersonaPlace? Place { get; init; }
    public string? DisplayName { get; init; }
    public string? Handle { get; init; }
    public SteeringBinding? Steering { get; init; }
    public IReadOnlyList<string> PreviousHandles { get; init; } = [];

    internal bool OwnsRecord(string personaId, string? instanceId)
        => InstanceId is not null && instanceId is not null ? InstanceId == instanceId : PersonaId == personaId;
}

public sealed record PersonaForkOverridesV1(
    string? Title,
    string? Charter,
    PersonaAttributesOverrideV1? Attributes,
    PersonaAllowanceOverrideV1? Budget,
    PersonaScopeNarrowingV1? Scope);

public sealed record PersonaForkRevisionV1(
    string Revision, string Digest, string BasedOnRevision, string BasedOnDigest, PersonaDescriptorV1 Descriptor,
    DateTime CreatedAt, string CreatedBy, string? Reason);

/// <summary>A workspace's custom Agent role: a catalogue descriptor plus the Owner's changes, with its own revision chain.</summary>
public sealed record PersonaForkV1(
    string Id, string ForkOf, PersonaForkOverridesV1 Overrides, IReadOnlyList<PersonaForkRevisionV1> Revisions,
    DateTime CreatedAt, string CreatedBy);

public sealed record PersonaWorkspaceStateV1(
    int SchemaVersion, string WorkspaceId, IReadOnlyList<PersonaActivationV1> Activations, IReadOnlyList<PersonaForkV1> Forks);

/// <summary>
/// One row of <c>GET /api/workspaces/{id}/personas</c>. <see cref="AdoptableRevision"/>
/// names a newer catalogue revision the Owner may adopt into a fork or a live activation.
/// </summary>
public sealed record PersonaEntryV1(
    string Id, string Source, string Title, string Aspect, string Kind, bool StartsActive, string Revision, string Digest,
    string? ForkOf, string? AdoptableRevision, PersonaDescriptorV1 Descriptor, PersonaActivationV1? Activation);

public sealed record PersonaListResponse(string WorkspaceId, IReadOnlyList<PersonaEntryV1> Personas)
{
    public IReadOnlyList<PersonaActivationV1> Instances { get; init; } = [];
}

/// <summary>
/// Application-owned persona activations and forks per workspace (persona team
/// PT-1, decision PT-D1 option B), stored under
/// <c>.metadata/personas/&lt;workspace&gt;.json</c> and written only through
/// <c>/api/workspaces/{id}/personas</c>. Activation needs the Owner and a fresh
/// step-up, records the descriptor revision and digest, and starts in
/// <see cref="PersonaStates.Shadow"/> for one report period. Pause, resume,
/// deactivate, fork and adopt need the Owner; adopting into a live activation
/// also needs a step-up, because it changes what runs. Every change goes to
/// the IAM audit. PT-2 creates its principal and grant during activation;
/// scheduling (PT-3) reads these records. No occurrence runs from here.
/// </summary>
public sealed partial class PersonaActivationStore
{
    public const int MaxReasonLength = 500;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string? _root;
    private readonly PersonaCatalogue _catalogue;
    private readonly AccessSecurityStore _security;
    private readonly Func<string, string?> _resolveWorkspace;
    private readonly TimeProvider _time;
    private readonly PersonaSchedulingService? _scheduling;
    private readonly PersonaNotesService? _notes;
    private readonly WorkspaceQuotaService? _quota;
    private readonly SteeringScopeResolver? _steering;
    private readonly PersonaCatalogue? _installationCatalogue;
    private readonly Func<string, ProjectRecord?> _findProject;
    private readonly Func<string, string?> _workspaceName;
    private bool _migrated;
    private readonly Dictionary<string, PersonaWorkspaceStateV1> _states = new(StringComparer.Ordinal);

    public PersonaActivationStore(IConfiguration config, PersonaCatalogue catalogue, AccessSecurityStore security,
        AgentStudio.Registry.WorkspaceRegistry workspaces, TimeProvider time,
        PersonaSchedulingService scheduling, WorkspaceQuotaService quota, SteeringScopeResolver steering,
        ProjectRegistry projects, PersonaNotesService? notes = null)
        : this(string.IsNullOrWhiteSpace(config["TaskRepository"]) ? null
            : Path.Combine(config["TaskRepository"]!, ".metadata", "personas"),
            catalogue, security, id => workspaces.Find(id)?.Id, time, projects.FindById,
            id => workspaces.Find(id)?.DisplayName)
    {
        _scheduling = scheduling;
        _notes = notes;
        _quota = quota;
        _steering = steering;
        _installationCatalogue = InstallationModelWatch.InstallationCatalogue(catalogue);
    }

    /// <param name="resolveWorkspace">Returns the canonical workspace id, or null for an unknown workspace.</param>
    public PersonaActivationStore(string? root, PersonaCatalogue catalogue, AccessSecurityStore security,
        Func<string, string?> resolveWorkspace, TimeProvider time,
        Func<string, ProjectRecord?>? findProject = null, Func<string, string?>? workspaceName = null)
    {
        _root = root;
        _catalogue = catalogue;
        _security = security;
        _resolveWorkspace = resolveWorkspace;
        _time = time;
        _findProject = findProject ?? (_ => null);
        _workspaceName = workspaceName ?? (_ => null);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private void ValidatePool(PersonaWorkspaceStateV1 state, string personaId, PersonaBudgetV1 allowance)
    {
        if (_scheduling is null || _quota is null || state.WorkspaceId == InstallationModelWatch.ScopeId) return;
        var active = state.Activations.Where(a => (a.State is PersonaStates.Active or PersonaStates.Shadow)
            && a.PersonaId != personaId).ToArray();
        var snapshot = _quota.Snapshot(state.WorkspaceId);
        var pool = _scheduling.Budget(state.WorkspaceId, Now,
            snapshot.Limits?.ModelTokensPerWeek, active).PoolTokens;
        if (active.Sum(a => (long)a.Allowance.TokensPerWeek) + allowance.TokensPerWeek > pool)
            throw new SecurityOperationException(409, "persona-pool-overallocated",
                "Active persona allowances exceed the workspace persona pool.");
    }

    public PersonaListResponse List(string workspaceId) => WithSnapshot(workspaceId, snapshot => snapshot);

    internal IDisposable? TryGuardAssignmentPublication(Func<IDisposable?> acquire)
        => AssignmentPublicationGuard.TryEnter(_gate, acquire);

    /// <summary>Keep activation mutations excluded until a short, synchronous dependent write completes.</summary>
    internal T WithSnapshot<T>(string workspaceId, Func<PersonaListResponse, T> use)
    {
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var now = Now;
            var entries = new List<PersonaEntryV1>();
            foreach (var entry in Catalogue(state).Entries)
            {
                if (entry.Descriptor.Id == SteeringPolicy.Id && HasSteeringIdFork(state)) continue;
                var activation = ActivationOf(state, entry.Descriptor.Id);
                var adoptable = activation is not null && activation.State is not (PersonaStates.Inactive or PersonaStates.Retired)
                                && activation.DescriptorDigest != entry.Digest ? entry.Descriptor.Revision : null;
                entries.Add(Entry(entry.Descriptor, entry.Digest, PersonaSources.Catalogue, null, adoptable, activation, now));
            }
            foreach (var fork in state.Forks.OrderBy(fork => fork.Id, StringComparer.Ordinal))
            {
                var latest = fork.Revisions[^1];
                var basis = _catalogue.Find(fork.ForkOf);
                var activation = ActivationOf(state, fork.Id);
                var adoptable = basis is not null && basis.Digest != latest.BasedOnDigest ? basis.Descriptor.Revision
                    : activation is { State: not (PersonaStates.Inactive or PersonaStates.Retired) } &&
                        activation.DescriptorDigest != latest.Digest ? latest.Revision : null;
                entries.Add(Entry(latest.Descriptor, latest.Digest, PersonaSources.Fork, fork.ForkOf, adoptable,
                    activation, now));
            }
            return use(new PersonaListResponse(state.WorkspaceId, entries)
            {
                Instances = state.Activations.Select(activation => Project(activation, now)).ToArray(),
            });
        }
    }

    public PersonaActivationV1 Activate(string workspaceId, string personaId, PersonaActivateRequest request, HumanPrincipal owner)
        => Activate(workspaceId, personaId, request, owner.User.Id, () => _security.ConsumePersonaActivationStepUp(owner));

    private PersonaActivationV1 Activate(string workspaceId, string personaId, PersonaActivateRequest request,
        string ownerId, Action? stepUp, PersonaSteeringChangePreview? approvedSteering = null,
        PersonaPlace? requestedPlace = null, PersonaRenameRequest? identity = null,
        string? existingInstanceId = null, PersonaActivationV1? copySource = null)
    {
        var reason = Reason(request.Reason);
        _security.RequirePersonaOwner(ownerId);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var (source, descriptor, digest) = Descriptor(state, personaId);
            var existing = existingInstanceId is not null ? RequireInstance(workspaceId, existingInstanceId)
                : requestedPlace is null ? ActivationOf(state, personaId) : null;
            if (existing?.State == PersonaStates.Retired) throw NotActive();
            if (existing is not null && existing.State != PersonaStates.Inactive)
                throw new SecurityOperationException(409, "persona-active",
                    "This persona is already activated. Deactivate it first, or adopt a newer revision.");
            var steering = personaId == SteeringPolicy.Id && source == PersonaSources.Catalogue
                ? ConfirmSteering(state.WorkspaceId, request, approvedSteering) : null;
            if (approvedSteering is not null && steering is null)
                throw new SecurityOperationException(409, "steering-preview-required", "The Steering scope has changed.");
            var place = steering is null ? requestedPlace ?? DefaultPlace(state.WorkspaceId)
                : new PersonaPlace(PersonaPlaces.Project, steering.ProjectId);
            if (requestedPlace is not null && requestedPlace != place)
                throw new SecurityOperationException(409, "steering-preview-required", "The requested place must match the Steering preview.");
            if (existing?.Place is { } savedPlace && savedPlace != place)
                throw new SecurityOperationException(409, "persona-place-fixed",
                    "Create a persona at the new place after retiring the previous persona.");
            ValidatePlacement(state, descriptor, place, existing?.InstanceId);
            var project = place.Kind == PersonaPlaces.Project ? _findProject(place.Id) : null;
            var settings = new PersonaActivationSettingsV1(request.Attributes, request.Allowance,
                steering is not null ? new([steering.ProjectId], [steering.Area])
                    : place.Kind == PersonaPlaces.Project ? BindProject(descriptor, request.Scope, place.Id, project?.DisplayName)
                    : request.Scope);
            var (attributes, allowance, scope) = Effective(descriptor, settings, "invalid-activation");
            if (place.Kind == PersonaPlaces.Project && steering is null)
                scope = scope with { Projects = [place.Id] };
            ValidatePool(state, existing?.PersonaId ?? "", allowance);
            var legacyKey = (place.Kind is PersonaPlaces.Workspace or PersonaPlaces.Installation || steering is not null)
                && !state.Activations.Any(value => value.PersonaId == personaId);
            var instanceId = existing?.InstanceId ?? NewInstanceId(state, descriptor.Id, place, legacyKey);
            var recordKey = existing?.PersonaId ?? (legacyKey ? personaId : instanceId);
            var (displayName, handle) = existing is not null ? (existing.DisplayName!, existing.Handle!)
                : PersonaIdentity(descriptor, place, instanceId, identity);
            stepUp?.Invoke();
            var now = Now;
            var lastRevision = existing?.ActivationRevision ?? 0;
            if (steering is not null)
                lastRevision = state.Activations.Where(value => value.Steering is not null)
                    .Select(value => value.ActivationRevision).DefaultIfEmpty().Max();
            var revision = lastRevision + 1;
            var operations = PersonaAutonomy.Grantable(descriptor, attributes.Autonomy);
            var activation = new PersonaActivationV1(recordKey, source, PersonaStates.Shadow, revision, descriptor.Revision, digest,
                descriptor, settings, attributes, allowance, scope, operations, now, ownerId,
                descriptor.Id == CardStewardRole.Id ? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)
                    : now + (descriptor.Id == "operations-warden" ? TimeSpan.FromDays(14)
                        : PersonaDescriptorValidator.ReportPeriod(descriptor.Cadence)), null, null,
                [.. (existing?.History ?? []), new PersonaActivationEventV1(now, ownerId, "activate", PersonaStates.Shadow,
                    revision, descriptor.Revision, digest, reason)])
            {
                InstanceId = instanceId, Place = place, DisplayName = displayName, Handle = handle,
                RoleId = descriptor.Id, Steering = steering, PreviousHandles = existing?.PreviousHandles ?? [],
            };
            if (copySource is not null)
            {
                try { _notes?.CopyPreferences(copySource, activation, now); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    SilentCatch.Warn(ex, "Could not copy the persona's owner preferences.");
                    throw new SecurityOperationException(503, "persona-notes-unavailable",
                        "The owner preferences could not be copied. Check the project checkout and try again.");
                }
            }
            _security.ActivatePersonaPrincipal(state.WorkspaceId, activation, ownerId);
            SaveLocked(state with { Activations = Replace(state.Activations, activation) });
            _security.AppendPersonaAudit(ownerId, "persona.activate", state.WorkspaceId, recordKey, new
            {
                instanceId, source, state = activation.State, activationRevision = revision, descriptorRevision = descriptor.Revision,
                descriptorDigest = digest, attributes, allowance, scope, operations, activation.ShadowUntil, reason, steering,
            });
            return activation;
        }
    }

    public PersonaActivationV1 ChangeAttributes(string workspaceId, string personaId,
        PersonaAttributeChangeRequest request, HumanPrincipal owner)
        => ChangeAttributes(workspaceId, personaId, request, owner.User.Id,
            () => _security.ConsumePersonaActivationStepUp(owner), patch: false);

    internal PersonaActivationV1 ApplyApprovedChange(string workspaceId, string personaId,
        PersonaOperatorChangeRequest request, string ownerId)
    {
        var change = new PersonaChangeRequest(request.Reason);
        return request switch
        {
            { Action: "activate", Attributes: null } when request.Steering is null || personaId == SteeringPolicy.Id =>
                Activate(workspaceId, personaId, new(Reason: request.Reason, SteeringConfirmation: request.Steering?.Confirmation),
                    ownerId, stepUp: null, approvedSteering: request.Steering),
            { Action: "pause", Attributes: null, Steering: null } => Pause(workspaceId, personaId, change, ownerId),
            { Action: "resume", Attributes: null, Steering: null } => Resume(workspaceId, personaId, change, ownerId),
            { Action: "deactivate", Attributes: null, Steering: null } => Deactivate(workspaceId, personaId, change, ownerId),
            { Action: "attributes", Attributes: { } attributes, Steering: null } when IsSingleAttribute(attributes) =>
                ChangeAttributes(workspaceId, personaId, new(attributes, request.Reason), ownerId, stepUp: null, patch: true),
            _ => throw new SecurityOperationException(400, "invalid-persona-change",
                "Choose activate, pause, resume, deactivate, or a change to one attribute."),
        };
    }

    private static bool IsSingleAttribute(PersonaAttributesOverrideV1 attributes)
        => attributes.ModelCategory is null && new object?[] { attributes.Focus, attributes.Autonomy, attributes.RiskAppetite,
            attributes.Thoroughness, attributes.SignalThreshold }.Count(value => value is not null) == 1;

    private PersonaActivationV1 ChangeAttributes(string workspaceId, string personaId,
        PersonaAttributeChangeRequest request, string ownerId, Action? stepUp, bool patch)
    {
        _security.RequirePersonaOwner(ownerId);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var current = ActivationOf(state, personaId) ?? throw NotActive();
            if (current.Steering is not null) throw SteeringReactivationRequired();
            if (current.State is PersonaStates.Inactive or PersonaStates.Retired) throw NotActive();
            if (request.Attributes is null || request.ResetModelCategory && request.Attributes.ModelCategory is not null)
                throw new SecurityOperationException(400, "invalid-persona-attributes",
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
                && changes == new PersonaAttributesOverrideV1())
                changes = saved ?? changes;
            var settings = current.Settings with { Attributes = changes with { ModelCategory = modelCategory } };
            var (attributes, _, _) = Effective(current.Descriptor, settings, "invalid-persona-attributes");
            stepUp?.Invoke();
            var now = Now;
            var revision = current.ActivationRevision + 1;
            var changed = current with
            {
                ActivationRevision = revision, Settings = settings, Attributes = attributes,
                Operations = PersonaAutonomy.Grantable(current.Descriptor, attributes.Autonomy),
                History = [.. current.History, new PersonaActivationEventV1(now, ownerId,
                    "attributes", current.State, revision, current.DescriptorRevision,
                    current.DescriptorDigest, Reason(request.Reason))],
            };
            _security.ActivatePersonaPrincipal(state.WorkspaceId, changed, ownerId);
            SaveLocked(state with { Activations = Replace(state.Activations, changed) });
            _security.AppendPersonaAudit(ownerId, "persona.attributes.change", state.WorkspaceId,
                personaId, new { revision, attributes, modelCategory, request.Reason });
            return changed;
        }
    }

    public PersonaActivationV1 Pause(string workspaceId, string personaId, PersonaChangeRequest request, HumanPrincipal owner)
        => Pause(workspaceId, personaId, request, owner.User.Id);

    private PersonaActivationV1 Pause(string workspaceId, string personaId, PersonaChangeRequest request, string ownerId)
        => Transition(workspaceId, personaId, request, ownerId, "pause", (activation, now) => activation.State switch
        {
            PersonaStates.Paused => null,
            PersonaStates.Inactive or PersonaStates.Retired => throw NotActive(),
            _ => activation with { State = PersonaStates.Paused, PausedAt = now },
        });

    public (PersonaActivationV1 From, PersonaActivationV1 To) Rebalance(
        string workspaceId, string fromId, string toId, int tokens, string actor, DateTime now)
    {
        if (tokens <= 0 || fromId == toId)
            throw new PersonaManagerRefusal("budget-target-forbidden");
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var source = ActivationOf(state, fromId) ?? throw new PersonaManagerRefusal("persona-not-active");
            var to = ActivationOf(state, toId) ?? throw new PersonaManagerRefusal("persona-not-active");
            if ((source.RoleId ?? source.Descriptor.Id) is "budget-steward" or "chief-of-staff"
                || (to.RoleId ?? to.Descriptor.Id) is "budget-steward" or "chief-of-staff")
                throw new PersonaManagerRefusal("budget-target-forbidden");
            if (source.State is not (PersonaStates.Active or PersonaStates.Shadow)
                || to.State is not (PersonaStates.Active or PersonaStates.Shadow)
                || tokens > source.Allowance.TokensPerWeek)
                throw new PersonaManagerRefusal("allowance-unavailable");
            var nextFrom = source with { Allowance = source.Allowance with
                { TokensPerWeek = source.Allowance.TokensPerWeek - tokens },
                History = [.. source.History, new PersonaActivationEventV1(now, actor, "rebalance-out",
                    source.State, source.ActivationRevision, source.DescriptorRevision, source.DescriptorDigest, tokens.ToString())] };
            var nextTo = to with { Allowance = to.Allowance with
                { TokensPerWeek = to.Allowance.TokensPerWeek + tokens },
                History = [.. to.History, new PersonaActivationEventV1(now, actor, "rebalance-in",
                    to.State, to.ActivationRevision, to.DescriptorRevision, to.DescriptorDigest, tokens.ToString())] };
            SaveLocked(state with { Activations = Replace(Replace(state.Activations, nextFrom), nextTo) });
            return (nextFrom, nextTo);
        }
    }

    public PersonaActivationV1 ManagerPause(string workspaceId, string personaId, string actor, DateTime now)
    {
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var current = ActivationOf(state, personaId) ?? throw new PersonaManagerRefusal("persona-not-active");
            if (current.State is not (PersonaStates.Active or PersonaStates.Shadow))
                throw new PersonaManagerRefusal("persona-not-active");
            var next = current with { State = PersonaStates.Paused, PausedAt = now,
                History = [.. current.History, new PersonaActivationEventV1(now, actor, "manager-pause",
                    PersonaStates.Paused, current.ActivationRevision, current.DescriptorRevision,
                    current.DescriptorDigest, null)] };
            SaveLocked(state with { Activations = Replace(state.Activations, next) });
            return next;
        }
    }

    public PersonaActivationV1 Resume(string workspaceId, string personaId, PersonaChangeRequest request, HumanPrincipal owner)
        => Resume(workspaceId, personaId, request, owner.User.Id);

    private PersonaActivationV1 Resume(string workspaceId, string personaId, PersonaChangeRequest request, string ownerId)
        => Transition(workspaceId, personaId, request, ownerId, "resume", (activation, now) => activation.State switch
        {
            PersonaStates.Paused => activation with
            {
                State = now < activation.ShadowUntil ? PersonaStates.Shadow : PersonaStates.Active, PausedAt = null,
            },
            PersonaStates.Inactive or PersonaStates.Retired => throw NotActive(),
            _ => null,
        });

    /// <summary>Needs no step-up: taking authority away never waits for a second factor.</summary>
    public PersonaActivationV1 Deactivate(string workspaceId, string personaId, PersonaChangeRequest request, HumanPrincipal owner)
        => Deactivate(workspaceId, personaId, request, owner.User.Id);

    private PersonaActivationV1 Deactivate(string workspaceId, string personaId, PersonaChangeRequest request, string ownerId)
        => Transition(workspaceId, personaId, request, ownerId, "deactivate", (activation, now) => activation.State switch
        {
            PersonaStates.Inactive => null,
            PersonaStates.Retired => throw NotActive(),
            _ => activation with { State = PersonaStates.Inactive, PausedAt = null, DeactivatedAt = now },
        });

    public PersonaActivationV1 Retire(string workspaceId, string personaId, PersonaChangeRequest request, HumanPrincipal owner)
        => Transition(workspaceId, personaId, request, owner.User.Id, "retire", (activation, now) => activation.State switch
        {
            PersonaStates.Retired => null,
            _ => activation with { State = PersonaStates.Retired, PausedAt = null, DeactivatedAt = now },
        });

    /// <summary>Emergency team stop leaves descriptor snapshots and history available for later reactivation.</summary>
    public IReadOnlyList<string> StopAll(string workspaceId, HumanPrincipal owner)
    {
        _security.RequirePersonaOwner(owner);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var principalIds = _security.StopAllPersonaPrincipals(state.WorkspaceId, owner.User.Id);
            var now = Now;
            var activations = state.Activations.Select(activation => activation.State is PersonaStates.Inactive or PersonaStates.Retired
                ? activation : activation with
                {
                    State = PersonaStates.Inactive, PausedAt = null, DeactivatedAt = now,
                    History = [.. activation.History, new PersonaActivationEventV1(now, owner.User.Id, "stop-all",
                        PersonaStates.Inactive, activation.ActivationRevision, activation.DescriptorRevision,
                        activation.DescriptorDigest, "Emergency team stop")],
                }).ToList();
            SaveLocked(state with { Activations = activations });
            return principalIds;
        }
    }

    /// <summary>Copies a catalogue descriptor into a custom Agent role of this workspace with its own revision chain.</summary>
    public PersonaForkV1 Fork(string workspaceId, string personaId, PersonaForkRequest request, HumanPrincipal owner)
    {
        var reason = Reason(request.Reason);
        _security.RequirePersonaOwner(owner);
        if (personaId == SteeringPolicy.Id)
            throw new SecurityOperationException(409, "persona-fork-denied", "Steering is bound to the approved workspace role.");
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var basis = _catalogue.Find(personaId);
            if (basis is null)
                throw state.Forks.Any(fork => fork.Id == personaId)
                    ? new SecurityOperationException(409, "fork-source-not-catalogue", "Choose a catalogue Agent role to fork.")
                    : PersonaNotFound(personaId);
            var id = request.Id?.Trim() ?? "";
            if (id.Length > 64 || !PersonaSlug.Pattern().IsMatch(id))
                throw new SecurityOperationException(400, "invalid-fork", "A custom Agent role ID is a lowercase slug of at most 64 characters.");
            if (_catalogue.Find(id) is not null || state.Forks.Any(fork => fork.Id == id))
                throw new SecurityOperationException(409, "persona-exists", $"An Agent role with ID '{id}' already exists.");
            var overrides = new PersonaForkOverridesV1(request.Title, request.Charter, request.Attributes, request.Budget, request.Scope);
            var now = Now;
            var revision = ForkRevision(now, 1);
            var descriptor = ForkDescriptor(basis.Descriptor, id, revision, overrides, "invalid-fork");
            var fork = new PersonaForkV1(id, personaId, overrides,
                [new PersonaForkRevisionV1(revision, PersonaDescriptorDigest.Compute(descriptor), basis.Descriptor.Revision,
                    basis.Digest, descriptor, now, owner.User.Id, reason)], now, owner.User.Id);
            SaveLocked(state with { Forks = [.. state.Forks, fork] });
            _security.AppendPersonaAudit(owner.User.Id, "persona.fork", state.WorkspaceId, id, new
            {
                forkOf = personaId, revision, digest = fork.Revisions[0].Digest, basedOnRevision = basis.Descriptor.Revision,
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
    public PersonaEntryV1 Adopt(string workspaceId, string personaId, PersonaChangeRequest request, HumanPrincipal owner)
    {
        var reason = Reason(request.Reason);
        _security.RequirePersonaOwner(owner);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var activation = ActivationOf(state, personaId);
            personaId = activation?.RoleId ?? personaId;
            if (personaId == SteeringPolicy.Id && !HasSteeringIdFork(state)) throw SteeringReactivationRequired();
            var now = Now;
            var fork = state.Forks.FirstOrDefault(candidate => candidate.Id == personaId);
            var catalogueEntry = fork is null ? _catalogue.Find(personaId) ?? throw PersonaNotFound(personaId) : null;
            var basis = fork is null ? catalogueEntry! : _catalogue.Find(fork.ForkOf)
                ?? throw new SecurityOperationException(409, "catalogue-entry-missing",
                    $"The catalogue no longer has '{fork.ForkOf}', so there is no revision to adopt.");
            var live = activation is not null && activation.State is not (PersonaStates.Inactive or PersonaStates.Retired);

            PersonaDescriptorV1 descriptor;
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
                    digest = PersonaDescriptorDigest.Compute(descriptor);
                    forks = [.. state.Forks.Where(candidate => candidate.Id != fork.Id), fork with
                    {
                        Revisions = [.. fork.Revisions, new PersonaForkRevisionV1(revision, digest, basis.Descriptor.Revision,
                            basis.Digest, descriptor, now, owner.User.Id, reason)],
                    }];
                }
            }
            else
            {
                if (!live || activation!.DescriptorDigest == basis.Digest) throw AlreadyCurrent();
                (descriptor, digest) = (basis.Descriptor, basis.Digest);
            }

            var activations = state.Activations;
            if (live)
            {
                var place = activation!.Place!;
                ValidatePlacement(state, descriptor, place, activation.InstanceId);
                var settings = activation.Settings;
                if (place.Kind == PersonaPlaces.Project)
                    settings = settings with { Scope = BindProject(descriptor, settings.Scope is { } saved
                        ? saved with { Projects = null } : null, place.Id, _findProject(place.Id)?.DisplayName) };
                var (attributes, allowance, scope) = Effective(descriptor, settings, "adopt-conflict");
                if (place.Kind == PersonaPlaces.Project)
                    scope = scope with { Projects = [place.Id] };
                ValidatePool(state, activation.PersonaId, allowance);
                _security.ConsumePersonaActivationStepUp(owner);
                var activationRevision = activation.ActivationRevision + 1;
                activations = Replace(activations, activation with
                {
                    ActivationRevision = activationRevision, DescriptorRevision = descriptor.Revision, DescriptorDigest = digest,
                    Descriptor = descriptor, Settings = settings, Attributes = attributes, Allowance = allowance, Scope = scope,
                    Operations = PersonaAutonomy.Grantable(descriptor, attributes.Autonomy),
                    History = [.. activation.History, new PersonaActivationEventV1(now, owner.User.Id, "adopt",
                        Project(activation, now).State, activationRevision, descriptor.Revision, digest, reason)],
                });
            }
            var next = state with { Activations = activations, Forks = forks };
            if (live && ActivationOf(next, activation!.InstanceId!) is { } updated)
                _security.ActivatePersonaPrincipal(state.WorkspaceId, updated, owner.User.Id);
            SaveLocked(next);
            _security.AppendPersonaAudit(owner.User.Id, "persona.adopt", state.WorkspaceId, personaId, new
            {
                source = fork is null ? PersonaSources.Catalogue : PersonaSources.Fork, catalogueRevision = basis.Descriptor.Revision,
                descriptorRevision = descriptor.Revision, descriptorDigest = digest, activationUpdated = live, reason,
            });
            return Entry(descriptor, digest, fork is null ? PersonaSources.Catalogue : PersonaSources.Fork, fork?.ForkOf, null,
                ActivationOf(next, activation?.InstanceId ?? personaId), now);
        }
    }

    private PersonaActivationV1 Transition(string workspaceId, string personaId, PersonaChangeRequest request,
        string ownerId, string action, Func<PersonaActivationV1, DateTime, PersonaActivationV1?> change)
    {
        var reason = Reason(request.Reason);
        _security.RequirePersonaOwner(ownerId);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var now = Now;
            var stored = ActivationOf(state, personaId);
            if (stored is null)
            {
                if (!personaId.StartsWith("prs_", StringComparison.Ordinal)) Descriptor(state, personaId);
                throw NotActive();
            }
            var current = Project(stored, now);
            var changed = change(current, now);
            if (changed is null) return current;
            if (action is "deactivate" or "retire") _security.StopPersonaPrincipal(state.WorkspaceId, current.InstanceId ?? current.PersonaId, ownerId,
                action == "retire" ? "persona retired" : "persona deactivated");
            changed = changed with
            {
                History = [.. current.History, new PersonaActivationEventV1(now, ownerId, action, changed.State,
                    current.ActivationRevision, current.DescriptorRevision, current.DescriptorDigest, reason)],
            };
            SaveLocked(state with { Activations = Replace(state.Activations, changed) });
            _security.AppendPersonaAudit(ownerId, "persona." + action, state.WorkspaceId, personaId, new
            {
                from = current.State, state = changed.State, activationRevision = current.ActivationRevision,
                descriptorRevision = current.DescriptorRevision, descriptorDigest = current.DescriptorDigest, reason,
            });
            return changed;
        }
    }

    /// <summary>The shadow period ends by time; reads report it as active from then on.</summary>
    private static PersonaActivationV1 Project(PersonaActivationV1 activation, DateTime now)
        => activation.State == PersonaStates.Shadow && now >= activation.ShadowUntil
            ? activation with { State = PersonaStates.Active }
            : activation;

    private static PersonaEntryV1 Entry(PersonaDescriptorV1 descriptor, string digest, string source, string? forkOf,
        string? adoptable, PersonaActivationV1? activation, DateTime now)
        => new(descriptor.Id, source, descriptor.Title, descriptor.Aspect, descriptor.Kind, descriptor.StartsActive == true,
            descriptor.Revision, digest, forkOf, adoptable, descriptor, activation is null ? null : Project(activation, now));

    private (string Source, PersonaDescriptorV1 Descriptor, string Digest) Descriptor(PersonaWorkspaceStateV1 state, string personaId)
    {
        if (Catalogue(state).Find(personaId) is { } entry && (personaId != SteeringPolicy.Id || !HasSteeringIdFork(state)))
            return (PersonaSources.Catalogue, entry.Descriptor, entry.Digest);
        var fork = state.Forks.FirstOrDefault(candidate => candidate.Id == personaId) ?? throw PersonaNotFound(personaId);
        return (PersonaSources.Fork, fork.Revisions[^1].Descriptor, fork.Revisions[^1].Digest);
    }

    private static PersonaActivationV1? ActivationOf(PersonaWorkspaceStateV1 state, string personaId)
        => state.Activations.FirstOrDefault(activation => activation.InstanceId == personaId)
            ?? state.Activations.Where(activation => activation.RoleId == personaId &&
                    (activation.Place == DefaultPlace(state.WorkspaceId) || activation.Steering is not null))
                .OrderBy(activation => activation.State == PersonaStates.Retired)
                .ThenBy(activation => activation.History.FirstOrDefault()?.At ?? activation.ActivatedAt)
                .ThenBy(activation => activation.InstanceId, StringComparer.Ordinal).FirstOrDefault();

    private PersonaCatalogue Catalogue(PersonaWorkspaceStateV1 state)
        => state.WorkspaceId == InstallationModelWatch.ScopeId ? _installationCatalogue ?? _catalogue : _catalogue;

    private static IReadOnlyList<PersonaActivationV1> Replace(IReadOnlyList<PersonaActivationV1> activations, PersonaActivationV1 next)
        => [.. activations.Where(activation => activation.InstanceId != next.InstanceId), next];

    /// <summary>
    /// The attributes, allowance and scope an activation runs: the descriptor
    /// defaults with the Owner's settings applied. Focus areas stay those the
    /// descriptor names, A2 stays with managers, and scope only narrows.
    /// </summary>
    private static (PersonaAttributesV1, PersonaBudgetV1, PersonaScopeV1) Effective(
        PersonaDescriptorV1 descriptor, PersonaActivationSettingsV1 settings, string code)
    {
        var focus = settings.Attributes?.Focus;
        if (focus is not null && (descriptor.Attributes.Focus is null
                                  || focus.Keys.Any(key => !descriptor.Attributes.Focus.ContainsKey(key))))
            throw new SecurityOperationException(400, code, "Focus weights may only name the descriptor's focus areas.");
        var attributes = ApplyAttributes(descriptor.Attributes, settings.Attributes);
        var allowance = ApplyBudget(descriptor.Budget, settings.Allowance);
        var scope = Narrow(descriptor.Scope, settings.Scope, code);
        var errors = new List<string>();
        PersonaDescriptorValidator.ValidateAttributes(descriptor.Kind, attributes, errors);
        if (settings.Attributes?.ModelCategory is { } category && !PersonaModelCategory.IsValid(category))
            errors.Add("Model category must be a published Token Economy capability tier.");
        PersonaDescriptorValidator.ValidateBudget(allowance, errors);
        PersonaDescriptorValidator.ValidateScope(scope, errors);
        if (errors.Count > 0) throw new SecurityOperationException(400, code, string.Join(" ", errors));
        return (attributes, allowance, scope);
    }

    private static PersonaAttributesV1 ApplyAttributes(PersonaAttributesV1 basis, PersonaAttributesOverrideV1? change)
        => change is null ? basis : new PersonaAttributesV1(
            change.Autonomy ?? basis.Autonomy, change.RiskAppetite ?? basis.RiskAppetite, change.Thoroughness ?? basis.Thoroughness,
            change.SignalThreshold ?? basis.SignalThreshold, change.Focus ?? basis.Focus);

    private static PersonaBudgetV1 ApplyBudget(PersonaBudgetV1 basis, PersonaAllowanceOverrideV1? change)
        => change is null ? basis : new PersonaBudgetV1(
            change.TokensPerWeek ?? basis.TokensPerWeek, change.SessionsPerWeek ?? basis.SessionsPerWeek,
            change.ProposalsPerWeek ?? basis.ProposalsPerWeek, change.DraftCardsPerWeek ?? basis.DraftCardsPerWeek,
            change.MinutesPerSession ?? basis.MinutesPerSession, change.InvestigationsPerWeek ?? basis.InvestigationsPerWeek);

    private static PersonaScopeV1 Narrow(PersonaScopeV1 basis, PersonaScopeNarrowingV1? narrowing, string code)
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
        return new PersonaScopeV1(projects ?? basis.Projects, narrowing.Areas ?? basis.Areas,
            excluded.Count == 0 ? null : excluded, hosts ?? (basis.Hosts is null ? null : []));
    }

    private static PersonaDescriptorV1 ForkDescriptor(PersonaDescriptorV1 basis, string id, string revision,
        PersonaForkOverridesV1 overrides, string code)
    {
        var (attributes, budget, scope) = Effective(basis,
            new PersonaActivationSettingsV1(overrides.Attributes, overrides.Budget, overrides.Scope), code);
        var descriptor = basis with
        {
            Id = id, Revision = revision, StartsActive = null, Title = overrides.Title?.Trim() ?? basis.Title,
            Charter = overrides.Charter?.Trim() ?? basis.Charter, Attributes = attributes, Budget = budget, Scope = scope,
            Model = basis.Model with { CapabilityClass = overrides.Attributes?.ModelCategory ?? basis.Model.CapabilityClass },
        };
        var errors = PersonaDescriptorValidator.Validate(descriptor);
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

    private PersonaWorkspaceStateV1 StateLocked(string workspaceId)
    {
        MigrateLocked();
        return LoadLocked(workspaceId);
    }

    private PersonaWorkspaceStateV1 LoadLocked(string workspaceId)
    {
        if (_states.TryGetValue(workspaceId, out var cached)) return cached;
        var empty = new PersonaWorkspaceStateV1(1, workspaceId, [], []);
        var path = PathFor(workspaceId);
        if (path is null || !File.Exists(path)) return _states[workspaceId] = empty;
        try
        {
            var loaded = JsonSerializer.Deserialize<PersonaWorkspaceStateV1>(File.ReadAllText(path), Json)
                ?? throw new JsonException("empty persona state");
            var migrated = PersonaModelCategoryMigration.Apply(loaded);
            if (migrated != loaded) SaveLocked(migrated);
            return _states[workspaceId] = migrated;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new SecurityOperationException(500, "persona-store-unreadable",
                $"The persona records of workspace '{workspaceId}' could not be read: {ex.Message}");
        }
    }

    private void SaveLocked(PersonaWorkspaceStateV1 state)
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
        _states[state.WorkspaceId] = state;
    }

    private string? PathFor(string workspaceId) => _root is null ? null
        : workspaceId == InstallationModelWatch.ScopeId && _installationCatalogue is not null
            ? Path.Combine(Path.GetDirectoryName(_root)!, workspaceId, workspaceId + ".json")
            : Path.Combine(_root, workspaceId + ".json");

    private static SecurityOperationException PersonaNotFound(string personaId)
        => new(404, "persona-not-found", $"Agent role '{personaId}' was not found in the catalogue or this workspace.");

    private static SecurityOperationException NotActive()
        => new(409, "persona-not-active", "This persona is not activated in this workspace.");

    private static SecurityOperationException AlreadyCurrent()
        => new(409, "persona-current", "This persona already runs the current catalogue revision.");

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$")]
    private static partial Regex SafeId();
}
