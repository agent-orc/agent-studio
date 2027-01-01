using System.Text.Json.Serialization;

namespace AgentStudio.Security;

[JsonConverter(typeof(JsonStringEnumConverter<IamScopeKind>))]
public enum IamScopeKind
{
    [JsonStringEnumMemberName("workspace")] Workspace,
    [JsonStringEnumMemberName("project")] Project,
    [JsonStringEnumMemberName("environment")] Environment,
}

[JsonConverter(typeof(JsonStringEnumConverter<IamPrincipalKind>))]
public enum IamPrincipalKind
{
    [JsonStringEnumMemberName("user")] User,
    [JsonStringEnumMemberName("group")] Group,
    [JsonStringEnumMemberName("service-account")] ServiceAccount,
}

/// <summary>
/// Where a role binding applies: the workspace of this installation, one
/// project, or one environment of one project.
/// </summary>
public sealed record IamScope([property: JsonRequired] IamScopeKind Kind, string? Project = null, string? Environment = null)
{
    public static readonly IamScope Workspace = new(IamScopeKind.Workspace);
    public static IamScope ForProject(string project) => new(IamScopeKind.Project, project);
    public static IamScope ForEnvironment(string project, string environment) => new(IamScopeKind.Environment, project, environment);
}

/// <summary>
/// The canonical environment key of an environment scope: the kind an
/// environment declaration names in <c>docs/deployments/environments/*.json</c>
/// (<c>stage</c>, <c>production</c>, or <c>other</c>), never its id. Releases
/// address the stage environment, promotions the production environment, and a
/// route that names an environment id resolves it to its declaration's kind,
/// so every binding matches one key per environment kind.
/// </summary>
public static class IamEnvironments
{
    public const string Stage = "stage";
    public const string Production = "production";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All = [Stage, Production, Other];

    /// <summary>The canonical key for a scope value, or <c>null</c> when it names no environment kind.</summary>
    public static string? Canonical(string? value)
    {
        var key = value?.Trim().ToLowerInvariant();
        return key is Stage or Production or Other ? key : null;
    }

    /// <summary>
    /// The canonical key of the declaration whose id a route names, or
    /// <c>null</c> when the project declares no such environment.
    /// </summary>
    public static string? ForDeclaration(
        IEnumerable<AgentStudio.Projects.EnvironmentDeclaration>? declarations, string? environmentId)
        => string.IsNullOrWhiteSpace(environmentId)
            ? null
            : Canonical(declarations?.FirstOrDefault(declaration
                => string.Equals(declaration.Id, environmentId, StringComparison.Ordinal))?.Kind);
}

public static class IamBindingSources
{
    public const string Bootstrap = "bootstrap";
    public const string Migration = "migration";
    public const string RoleAssignment = "role-assignment";
    public const string Manual = "manual";
}

public sealed record RoleBinding
{
    public required string Id { get; init; }
    public required IamPrincipalKind PrincipalKind { get; init; }
    public required string PrincipalId { get; init; }
    public required string Role { get; init; }
    public required IamScope Scope { get; init; }
    public required string Source { get; init; }
    public DateTime CreatedAt { get; init; }
    public string? CreatedBy { get; init; }
}

public sealed record StudioGroup
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public List<string> Members { get; init; } = [];
    public DateTime CreatedAt { get; init; }
}

public static class ServiceAccountOrigins
{
    /// <summary>
    /// A Studio API token (AGT-3186), migrated or issued through
    /// <c>/api/auth/api-tokens</c>: one token, <c>api.*</c> secret, and
    /// valid only while the user who created it stays active.
    /// </summary>
    public const string ApiToken = "api-token";

    /// <summary>
    /// The operator agent (security model SM-1): a service account the Owner
    /// creates in the Access area whose only credentials are child sessions,
    /// each with its own <c>oas.*</c> bearer. Bound sessions have a chosen
    /// lifetime and device-signed key renewal; unbound sessions keep the eight-hour limit. It holds no <c>sat.*</c> token.
    /// </summary>
    public const string OperatorAgent = "operator-agent";
    public const string TeamMember = "team-member";
}

/// <summary>A non-human principal with its own API tokens, scopes, expiry, and revocation.</summary>
public sealed record ServiceAccount
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public DateTime CreatedAt { get; init; }
    public string? CreatedBy { get; init; }
    /// <summary><c>null</c> for an account created in the Access area, else <see cref="ServiceAccountOrigins"/>.</summary>
    public string? Origin { get; init; }
    public DateTime? DisabledAt { get; init; }
    public List<ServiceAccountToken> Tokens { get; init; } = [];
    /// <summary>Operator agent sessions; <c>null</c> for every other origin.</summary>
    public List<OperatorAgentSession>? Sessions { get; init; }
    /// <summary>
    /// Devices whose key the Owner confirmed in a terminal sign-in (ES-3);
    /// <c>null</c> until the first one. Forgetting a device removes it here.
    /// </summary>
    public List<OperatorDevice>? Devices { get; init; }
    public int? OperatorLifetimeLimitHours { get; init; }
    /// <summary><see cref="ServiceAccountPurposes.KillSwitchDrill"/> for a drill's test principal; <c>null</c> otherwise.</summary>
    public string? Purpose { get; init; }
    /// <summary>The workspace and team member activation represented by a team member principal.</summary>
    public string? TeamMemberWorkspaceId { get; init; }
    public string? TeamMemberId { get; init; }
    public string? TeamMemberRoleId { get; init; }
    public string? TeamMemberInstanceId { get; init; }
    public int? SteeringActivationRevision { get; init; }
    public List<string>? TeamMemberProjects { get; init; }
}

public static class ServiceAccountPurposes
{
    /// <summary>The test principal a kill switch drill creates and ends (security model SM-2); hidden from the operator list.</summary>
    public const string KillSwitchDrill = "kill-switch-drill";
}

/// <summary>
/// One interactive operator agent session: its own bearer (hash only), the
/// Owner who confirmed it, its chosen end and idle clock, and a separately
/// certified session key. The unbound Settings path retains its eight-hour cap.
/// </summary>
public sealed record OperatorAgentSession
{
    public required string Id { get; init; }
    public required string SecretHash { get; init; }
    public string? Name { get; init; }
    public DateTime CreatedAt { get; init; }
    /// <summary>The Owner's user id; every action of the session is delegated by this person.</summary>
    public required string CreatedBy { get; init; }
    public DateTime ExpiresAt { get; init; }
    public DateTime? RenewedAt { get; init; }
    public string? RenewedBy { get; init; }
    public DateTime? LastUsedAt { get; init; }
    public DateTime? RevokedAt { get; init; }
    public string? RevokedBy { get; init; }
    /// <summary>One platform occurrence; immutable for the life of a team member session.</summary>
    public string? OccurrenceId { get; init; }
    /// <summary>
    /// The device of a session a terminal sign-in created (ES-3); <c>null</c>
    /// for a session started in Settings &gt; Access. Its bearer exists only
    /// once the terminal collected it, so <see cref="SecretHash"/> is empty
    /// until then.
    /// </summary>
    public OperatorSessionDevice? Device { get; init; }
    /// <summary>The classes the Owner kept at confirmation; direct authority requires the corresponding Elevation arming.</summary>
    public List<string>? Classes { get; init; }
    public OperatorElevation? Elevation { get; init; }
    public DateTime? ElevationRateEndedAt { get; init; }
    public int? ChosenLifetimeHours { get; init; }
    public DateTime? ChosenEnd { get; init; }
    public DateTime? KeyExpiresAt { get; init; }
    public OperatorSessionLimits? LimitsAtConfirmation { get; init; }
    public int? EffectiveLimitHoursAtConfirmation { get; init; }
    public int? AgentLifetimeLimitHoursAtConfirmation { get; init; }
    public string? ConfirmingRole { get; init; }
    public string? LastAddress { get; init; }
    public List<string> UsedAddresses { get; init; } = [];
    public DateTime? NewAddressAt { get; init; }
    public DateTime? ReviewedAt { get; init; }
}

public sealed record ServiceAccountToken
{
    public required string Id { get; init; }
    public required string SecretHash { get; init; }
    public string? Name { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime? ExpiresAt { get; init; }
    public DateTime? LastUsedAt { get; init; }
    public DateTime? RevokedAt { get; init; }
}

public sealed record ServiceAccountPrincipal(
    string AccountId, string AccountName, string TokenId, string? Origin = null, string? CreatedBy = null,
    AgentStudio.Shared.OperatorActor? Operator = null, string? OccurrenceId = null,
    string? TeamMemberWorkspaceId = null, string? TeamMemberId = null, string? BoundKeyThumbprint = null,
    string? GraceKeyThumbprint = null)
{
    internal bool ScopedSteering { get; init; }

    /// <summary>
    /// How handlers, audit records, and card timelines attribute the account's
    /// actions: the one non-human actor id <c>service-account:&lt;id&gt;</c>,
    /// <c>operator-agent:&lt;id&gt;/session:&lt;sid&gt;</c> for an operator agent,
    /// or <c>team member:&lt;id&gt;/session:&lt;sid&gt;</c> for a team member occurrence.
    /// </summary>
    public string ActorId => Operator?.Actor ?? AgentStudio.Shared.TimelineActors.ServiceAccount(AccountId);
}

/// <summary>The principal an access decision is made for, with its group memberships.</summary>
public sealed record IamSubject(IamPrincipalKind Kind, string Id, IReadOnlySet<string> GroupIds)
{
    public static IamSubject ForServiceAccount(string id) => new(IamPrincipalKind.ServiceAccount, id, new HashSet<string>());
}

public sealed record IamBindingRequest(IamPrincipalKind PrincipalKind, string PrincipalId, string Role, IamScope Scope);
public sealed record IamGrantRequest(string Role, IamScope Scope);
public sealed record CreateGroupRequest(string Name, string? Description, IReadOnlyList<string>? Members);
public sealed record UpdateGroupRequest(string? Name, string? Description, IReadOnlyList<string>? Members);
public sealed record CreateServiceAccountRequest(string Name, string? Description, IReadOnlyList<IamGrantRequest>? Bindings = null);
public sealed record CreateServiceAccountTokenRequest(string? Name, DateTime? ExpiresAt);

public sealed record ServiceAccountTokenResponse(
    string Id, string? Name, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? LastUsedAt, DateTime? RevokedAt);
public sealed record ServiceAccountResponse(
    string Id, string Name, string? Description, DateTime CreatedAt, DateTime? DisabledAt,
    IReadOnlyList<ServiceAccountTokenResponse> Tokens, string? Origin = null, string? CreatedBy = null);
public sealed record OneTimeServiceAccountTokenResponse(
    string ServiceAccountId, string TokenId, string Token, DateTime? ExpiresAt);
public sealed record IamRoleResponse(
    string Id, string DisplayName, string Description, IReadOnlyList<string> Permissions,
    IReadOnlyList<IamScopeKind> BindableScopes, bool ServiceAccountBindable, bool UserBindable = true);
public sealed record IamPermissionResponse(string Name, PermissionLevel Level, string Description);
public sealed record IamInvitationResponse(string Id, string UserId, DateTime ExpiresAt, bool Used);
public sealed record IamOverviewResponse(
    IReadOnlyList<IamRoleResponse> Roles,
    IReadOnlyList<IamPermissionResponse> Permissions,
    IReadOnlyList<AuthUserResponse> Users,
    IReadOnlyList<StudioGroup> Groups,
    IReadOnlyList<ServiceAccountResponse> ServiceAccounts,
    IReadOnlyList<RoleBinding> Bindings,
    IReadOnlyList<IamInvitationResponse> Invitations,
    int IamVersion);
public sealed record IamCheckResponse(bool Allowed, string Permission, IReadOnlyList<string> GrantingBindings, string? Reason);

public sealed record CreateOperatorAgentRequest(string Name, string? Description, IReadOnlyList<IamGrantRequest>? Bindings = null);
public sealed record StartOperatorSessionRequest(string? Name, int? LifetimeHours);
public sealed record RenewOperatorSessionRequest(int? LifetimeHours);

public static class OperatorSessionStates
{
    public const string Active = "active";
    public const string Expired = "expired";
    public const string Revoked = "revoked";
    /// <summary>Confirmed in a terminal sign-in; the terminal has not collected its bearer yet.</summary>
    public const string Pending = "pending";
}

public sealed record OperatorSessionResponse(
    string Id, string OperatorAgentId, string? Name, string Actor, string DelegatedBy, DateTime CreatedAt, string CreatedBy,
    DateTime ExpiresAt, DateTime? RenewedAt, DateTime? LastUsedAt, DateTime? RevokedAt, string State,
    OperatorSessionDeviceResponse? Device = null, IReadOnlyList<string>? Classes = null,
    int? ChosenLifetimeHours = null, DateTime? ChosenEnd = null, DateTime? IdleEnd = null,
    DateTime? KeyExpiresAt = null, string? LastAddress = null, DateTime? NewAddressAt = null,
    DateTime? ReviewedAt = null, bool ReviewDue = false, OperatorElevation? Elevation = null, DateTime? ElevationRateEndedAt = null);
public sealed record OperatorAgentResponse(
    string Id, string Name, string? Description, DateTime CreatedAt, string? CreatedBy, DateTime? DisabledAt,
    IReadOnlyList<OperatorSessionResponse> Sessions, IReadOnlyList<OperatorDeviceResponse>? Devices = null, int? LifetimeLimitHours = null);
public sealed record OneTimeOperatorSessionResponse(
    string OperatorAgentId, string SessionId, string Token, string Actor, string DelegatedBy, DateTime ExpiresAt);
