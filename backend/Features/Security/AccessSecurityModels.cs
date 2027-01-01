using System.Text.Json.Serialization;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Security;

public static class SecurityProfiles
{
    public const string Local = "local";
    public const string Networked = "networked";
    public const string PublicDemo = ExecutionAdmissionPolicy.PublicDemoProfile;

    public static bool IsNetworked(IConfiguration configuration)
        => string.Equals(ActiveProfile(configuration), Networked, StringComparison.OrdinalIgnoreCase);

    public static bool IsPublicDemo(IConfiguration configuration)
        => string.Equals(ActiveProfile(configuration), PublicDemo, StringComparison.OrdinalIgnoreCase);

    public static bool IsLocal(IConfiguration configuration)
        => !IsNetworked(configuration) && !IsPublicDemo(configuration);

    public static bool PublicCloudflareEdgeEnabled(IConfiguration configuration)
    {
        var value = configuration["Security:PublicCloudflareEdge"];
        return value switch
        {
            null or "false" => false,
            "true" => true,
            _ => throw new InvalidOperationException(
                "Security:PublicCloudflareEdge must be exactly 'true' or 'false'.")
        };
    }

    public static string ActiveProfile(IConfiguration configuration)
    {
        var configured = configuration["Security:Profile"]?.Trim();
        if (string.IsNullOrEmpty(configured)) return Local;
        if (string.Equals(configured, Local, StringComparison.OrdinalIgnoreCase)) return Local;
        if (string.Equals(configured, Networked, StringComparison.OrdinalIgnoreCase)) return Networked;
        if (string.Equals(configured, PublicDemo, StringComparison.OrdinalIgnoreCase)) return PublicDemo;
        throw new InvalidOperationException($"Unsupported Security:Profile '{configured}'.");
    }
}

public static class StudioRoles
{
    public const string Owner = "owner";
    public const string Operator = "operator";
    public const string Contributor = "contributor";
    public const string ContributorDisplayName = "Product";
    public const string Viewer = "viewer";

    public static bool IsValid(string? value) => value is Owner or Operator or Contributor or Viewer;
}

public static class RunnerScopes
{
    public const string Orchestration = "orchestration.write";
    public const string Claim = "runner.claim";
    public const string Lease = "runner.lease";
    public const string Logs = "runner.logs";
    public const string Events = "runner.events";
    public const string Artifacts = "runner.artifacts";
    public const string Completion = "runner.completion";
    public const string Deploy = "runner.deploy";
    public const string Release = "runner.release";
    public const string Gate = "gate.execute";
    /// <summary>May fetch short-lived GitHub App tokens that read every registered repository.</summary>
    public const string RepositoryRead = "repository.read";
    /// <summary>May fetch short-lived GitHub App tokens that push to every registered repository.</summary>
    public const string RepositoryWrite = "repository.write";

    /// <summary>
    /// The public-demo replay scope. It admits nothing but pre-signed simulated
    /// events on fixture tasks and is deliberately absent from
    /// <see cref="Minimum"/>: a credential only carries it when an operator asks
    /// for it explicitly, and then it may carry nothing else.
    /// </summary>
    public const string DemoReplay = "demo.replay";

    public static readonly string[] Minimum = [Claim, Lease, Logs, Events, Artifacts, Completion];
    public static readonly HashSet<string> All = new([.. Minimum, DemoReplay, Orchestration, Deploy, Release, Gate, RepositoryRead, RepositoryWrite], StringComparer.Ordinal);

    public static string? RepositoryAccess(IEnumerable<string> scopes)
        => scopes.Contains(RepositoryWrite, StringComparer.Ordinal) ? TaskServer.Contracts.GitHubApp.RepositoryAccess.Write
            : scopes.Contains(RepositoryRead, StringComparer.Ordinal) ? TaskServer.Contracts.GitHubApp.RepositoryAccess.Read : null;

    /// <summary>Replay, engine, deploy, release, and pull gate credentials each have one role; none is also an execution credential.</summary>
    public static bool IsExclusive(string scope) => scope is DemoReplay or Orchestration or Deploy or Release or Gate;
}

/// <summary>How a run host (runner.deploy) reached Studio; see <see cref="AccessSecurityStore.RecordDeployHostContact"/>.</summary>
public enum DeployHostContact
{
    /// <summary>An empty claim, a desired-state poll, a lease renewal or a log line.</summary>
    Poll,
    /// <summary>A claim that returned a deploy job.</summary>
    Claim,
    /// <summary>A job report or an observed-state report.</summary>
    Report,
}

public sealed record StudioUser
{
    public required string Id { get; init; }
    public required string Username { get; init; }
    public required string DisplayName { get; init; }
    public required string Role { get; init; }
    public required string PasswordHash { get; init; }
    public List<string> Projects { get; init; } = [];
    public List<string> ProductionApprovalProjects { get; init; } = [];
    public bool Disabled { get; init; }
    public bool MustChangePassword { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime PasswordChangedAt { get; init; }
    public string? TotpSecret { get; init; }
    public DateTime? FactorChangedAt { get; init; }
    public long? LastAcceptedTotpStep { get; init; }
    public List<string> RecoveryCodeHashes { get; init; } = [];
    public List<StudioPasskey> Passkeys { get; init; } = [];
}

public sealed record StudioPasskey(string Id, string Name, string PublicKey, uint SignCount, DateTime CreatedAt)
{
    // A missing flag on a legacy registration cannot establish device binding.
    public bool DeviceBound { get; init; }
}

public sealed record StudioSession
{
    public required string Id { get; init; }
    public required string UserId { get; init; }
    public required string TokenHash { get; init; }
    public required string CsrfHash { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required DateTime LastSeenAt { get; init; }
    public required DateTime ExpiresAt { get; init; }
    public required DateTime AbsoluteExpiresAt { get; init; }
    public string? Device { get; init; }
    public string? Address { get; init; }
    public bool SecondFactorEnrollmentOnly { get; init; }
    public string? VerifiedDeviceId { get; init; }
    public string? VerifiedKeyId { get; init; }
    public bool VerifiedRecoveryCode { get; init; }
    public string? ConfirmationRequestId { get; init; }
    public bool ConfirmedEnrollmentStarted { get; init; }
    public DateTime? StepUpVerifiedAt { get; init; }
    /// <summary>What the confirmation at <see cref="StepUpVerifiedAt"/> admits. A mark without one admits nothing.</summary>
    public StepUpPurpose? StepUpPurpose { get; init; }
    public DateTime? RecoveryCodeUsedAt { get; init; }
    public int? RecoveryCodesRemaining { get; init; }
    public bool RecoveryEnrollmentAllowed { get; init; }
}

public sealed record RunnerCredential
{
    public required string Id { get; init; }
    public required string SecretHash { get; init; }
    public required List<string> Scopes { get; init; }
    public required DateTime CreatedAt { get; init; }
    public DateTime? ExpiresAt { get; init; }
    public DateTime? LastUsedAt { get; init; }
    public DateTime? RevokedAt { get; init; }
    public string? PredecessorId { get; init; }
    public DateTime? RenewalProvenAt { get; init; }
    public DateTime? SupersededAt { get; init; }
    public DateTime? RenewalReplayAt { get; init; }
    public DateTime? RenewalFailingSince { get; init; }
    public string? RenewalFailure { get; init; }
}

public sealed record RunnerServiceIdentity
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required DateTime CreatedAt { get; init; }
    /// <summary>
    /// The projects this runner may claim, read and review (SM-9). Empty grants
    /// none and <c>*</c> grants all. Null marks an identity enrolled before
    /// project binding: it keeps all projects and its owner sees a notice.
    /// </summary>
    public List<string>? Projects { get; init; }
    public DateTime? RevokedAt { get; init; }
    public DateTime? DrainRequestedAt { get; init; }
    public DateTime? RetireRequestedAt { get; init; }
    public DateTime? RetiredAt { get; init; }
    public DateTime? LastSeenAt { get; init; }
    public DateTime? LastClaimAt { get; init; }
    /// <summary>The last deploy job report of a run host (runner.deploy).</summary>
    public DateTime? LastReportAt { get; init; }
    public int ActiveSlots { get; init; }
    public int AvailableSlots { get; init; }
    public string? AuthenticationMode { get; init; }
    public bool RenewalDisabled { get; init; }
    public List<RunnerCredential> Credentials { get; init; } = [];
}

public sealed record RunnerEnrollment
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string CodeHash { get; init; }
    public required List<string> Scopes { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required DateTime ExpiresAt { get; init; }
    public DateTime? CredentialExpiresAt { get; init; }
    public DateTime? UsedAt { get; init; }
    /// <summary>
    /// The projects the enrolled runner is bound to; see <see cref="RunnerServiceIdentity.Projects"/>.
    /// Null only on a code created before project binding.
    /// </summary>
    public List<string>? Projects { get; init; }
}

public sealed record ConfirmingDevice(string Id, string UserId, string Hash, DateTime MarkedAt);

public sealed record SecurityState
{
    // One staged decision on a detached mutation. Only a successful state file replacement spends it.
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? ConfirmationToSpend { get; set; }

    /// <summary>
    /// Rights-model schema. 0 is the legacy role-per-user state; loading it
    /// migrates every user to role bindings (see <see cref="LegacyRoleMapping"/>).
    /// </summary>
    public int IamVersion { get; set; }
    public List<ConfirmingDevice> ConfirmingDevices { get; init; } = [];
    public List<StudioUser> Users { get; init; } = [];
    public List<StudioInvitation> Invitations { get; init; } = [];
    public List<StudioSession> Sessions { get; init; } = [];
    public List<RunnerServiceIdentity> Runners { get; init; } = [];
    public List<RunnerEnrollment> Enrollments { get; init; } = [];
    public List<PendingRunnerEnrollment> RunnerEnrollmentRequests { get; init; } = [];
    public List<StudioGroup> Groups { get; init; } = [];
    public List<RoleBinding> RoleBindings { get; init; } = [];
    public List<ServiceAccount> ServiceAccounts { get; init; } = [];
    /// <summary>
    /// API tokens as AGT-3186 stored them. Loading migrates them into
    /// <see cref="ServiceAccounts"/> (same token id and secret hash), so the
    /// list stays empty in a current state file.
    /// </summary>
    public List<StudioApiToken> ApiTokens { get; init; } = [];
    public List<TelemetryIngestToken> TelemetryIngestTokens { get; init; } = [];
    [System.Text.Json.Serialization.JsonInclude]
    internal List<TelemetryCollectorCredential> TelemetryCollectors { get; init; } = [];
    [System.Text.Json.Serialization.JsonInclude]
    internal List<TelemetryNamespaceMapping> TelemetryNamespaceMappings { get; init; } = [];
    /// <summary>Deploy reporter tokens of the instance deploy record API (AGT-3879).</summary>
    public List<DeployReporterToken> DeployReporterTokens { get; init; } = [];
    public List<UsageReaderToken> UsageReaderTokens { get; init; } = [];
    /// <summary>Operator agents' T1 authority (security model SM-4); only the Owner changes it.</summary>
    public List<StandingGrant> StandingGrants { get; init; } = [];
    /// <summary>The Owner's duration of team grants per workspace (AGT-5466); a state without entries has the default.</summary>
    public List<TeamGrantDurationSetting> TeamGrantDurations { get; init; } = [];
    /// <summary>Owner approvals of T2 operator requests (security model SM-5).</summary>
    public List<OperatorApproval> OperatorApprovals { get; init; } = [];
    public List<OperatorBatch> OperatorBatches { get; init; } = [];
    [JsonInclude]
    internal List<OperatorElevationRateAudit> PendingElevationRateAudits { get; init; } = [];
    /// <summary>Terminal sign-ins (ES-3): pending ones and the outcome of recent ones.</summary>
    public List<OperatorSignIn> OperatorSignIns { get; init; } = [];
    public OperatorSessionLimits OperatorSessionLimits { get; set; } = new();
    /// <summary>
    /// The Owner's confirmation levels per catalogued operation (AGT-4747).
    /// An operation without an entry has its default; a state written before
    /// the levels loads with none.
    /// </summary>
    public List<OperatorConfirmationLevelSetting> OperatorConfirmationLevels { get; init; } = [];
    /// <summary>Hash of the Owner's once-shown offline break-glass credential.</summary>
    public string? BreakGlassCredentialHash { get; set; }
    public List<BreakGlassWindow> BreakGlassWindows { get; init; } = [];
}

public sealed record StudioInvitation
{
    public required string Id { get; init; }
    public required string UserId { get; init; }
    public required string TokenHash { get; init; }
    public required DateTime ExpiresAt { get; init; }
    public DateTime? UsedAt { get; init; }
    public string? InvitedBy { get; init; }
}

public sealed record StudioApiToken
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Role { get; init; }
    public required List<string> Projects { get; init; }
    public required string SecretHash { get; init; }
    public required string CreatedBy { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required DateTime ExpiresAt { get; init; }
    public DateTime? LastUsedAt { get; init; }
    public DateTime? RevokedAt { get; init; }
}

/// <summary>
/// OTLP ingest credential of one project environment (IP-15). Only the hash is
/// stored; the plaintext is returned once by the create operation.
/// </summary>
public sealed record TelemetryIngestToken
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Project { get; init; }
    public required string Environment { get; init; }
    public required List<string> Signals { get; init; }
    public required string SecretHash { get; init; }
    public required DateTime CreatedAt { get; init; }
    public string? CreatedBy { get; init; }
    public DateTime? ExpiresAt { get; init; }
    public DateTime? LastUsedAt { get; init; }
    public DateTime? RevokedAt { get; init; }
}

/// <summary><see cref="ExpiresAt"/> is optional: without it a token lives 30 days, at most 365 (OP-1).</summary>
public sealed record CreateApiTokenRequest(string Name, string Role, IReadOnlyList<string>? Projects, DateTime? ExpiresAt = null);
public sealed record ApiTokenResponse(string Id, string Name, string Role, IReadOnlyList<string> Projects,
    string CreatedBy, DateTime CreatedAt, DateTime ExpiresAt, DateTime? LastUsedAt, DateTime? RevokedAt);
public sealed record CreatedApiTokenResponse(ApiTokenResponse Token, string Secret);
public sealed record RunnerEnrollmentResponse(string Id, string Name, IReadOnlyList<string> Scopes,
    DateTime CreatedAt, DateTime ExpiresAt, DateTime? UsedAt, IReadOnlyList<string>? Projects = null);
public static class TelemetrySignals
{
    public const string Metrics = "metrics";
    public const string Logs = "logs";
    public const string Traces = "traces";
    public static readonly string[] All = [Metrics, Logs, Traces];
}

/// <summary>
/// Credential of the operator deploy scripts (AGT-3879). It has one scope:
/// <see cref="DeployReporterScopes.Report"/> records instance deploy runs and
/// steps, <see cref="DeployReporterScopes.Quick"/> claims and reports quick
/// interface changes (AGT-5570). It grants no Studio session or workspace write.
/// Only the hash is stored; the plaintext is returned once.
/// </summary>
public sealed record DeployReporterToken
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string SecretHash { get; init; }
    public required DateTime CreatedAt { get; init; }
    public string? CreatedBy { get; init; }
    public DateTime? ExpiresAt { get; init; }
    public DateTime? LastUsedAt { get; init; }
    public DateTime? RevokedAt { get; init; }
    /// <summary>Null in tokens from before AGT-5570, which only report deploys.</summary>
    public string? Scope { get; init; }
}

public static class DeployReporterScopes
{
    public const string Report = "deploy.report";
    public const string Quick = "quick";

    public static string Of(DeployReporterToken token) => token.Scope ?? Report;
}

public sealed record DeployReporterPrincipal(string TokenId, string Name, string Scope = DeployReporterScopes.Report);

public sealed record TelemetryIngestPrincipal(string TokenId, string Project, string Environment, IReadOnlySet<string> Signals);

public sealed record HumanPrincipal(StudioUser User, StudioSession Session)
{
    /// <summary>
    /// The parameter digest of the running request, set while the session
    /// holds an unspent step-up confirmation; the store compares the two.
    /// </summary>
    public string? RequestDigest { get; init; }
    internal StepUpPurposeRequest? ConfirmationContent { get; init; }
    internal string? DeviceHash { get; init; }
}
/// <summary>
/// An authenticated runner credential with its SM-9 binding: the enrolled host
/// identity, its scopes (the role) and the projects it may work on.
/// </summary>
public sealed record RunnerPrincipal(string RunnerId, string RunnerName, string CredentialId, IReadOnlySet<string> Scopes)
{
    /// <summary>Bound projects; <c>*</c> grants every project. The default keeps hand-built principals unbound.</summary>
    public IReadOnlyList<string> Projects { get; init; } = [];
    public DateTime? CredentialExpiresAt { get; init; }
    internal string AuthenticationMode { get; init; } = HostCertificateProtocol.Bearer;
    public string? CredentialRenewalState { get; init; }
}

public sealed record AuthStatusResponse(string Profile, bool BootstrapRequired, bool Authenticated, AuthUserResponse? User = null, string? CsrfToken = null, bool BootstrapCodeRequired = false, bool SecondFactorEnrollmentRequired = false, int? RecoveryCodesRemaining = null, bool RecoveryEnrollmentAllowed = false, RestoreNotice? RestoreNotice = null);
public sealed record RestoreNoticeAcknowledgeRequest(string ArchiveId);
public sealed record AuthUserResponse(string Id, string Username, string DisplayName, string Role, IReadOnlyList<string> Projects, bool Disabled, bool MustChangePassword, IReadOnlyList<string>? ProductionApprovalProjects = null, bool HasFactor = false, DateTime? FactorChangedAt = null, IReadOnlyList<string>? ReviewerProjects = null, bool HasPasskey = false);
public sealed record BootstrapRequest(string Username, string Password, string? DisplayName, string? BootstrapCode = null);
public sealed record LoginRequest(string Username, string Password, string? SecondFactorCode = null,
    PasskeyAssertionProof? Passkey = null);
public sealed record ConfirmTotpRequest(string Code);
public sealed record PasskeyAssertionOptionsRequest(string Username);
/// <summary>A code names its purpose here; a passkey named it with <see cref="StepUpOptionsRequest"/>.</summary>
public sealed record StepUpRequest(string? Code = null, PasskeyAssertionProof? Passkey = null, StepUpPurposeRequest? Purpose = null);
public sealed record StepUpOptionsRequest(StepUpPurposeRequest? Purpose = null);
public sealed record SessionResponse(string Id, string? Device, string? Address, DateTime CreatedAt, DateTime LastUseAt, bool Current);
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);
public sealed record CreateUserRequest(string Username, string DisplayName, string Role, IReadOnlyList<string>? Projects, string? TemporaryPassword, IReadOnlyList<IamGrantRequest>? Bindings = null);
public sealed record UpdateUserRequest(string? DisplayName, string? Role, IReadOnlyList<string>? Projects, bool? Disabled, IReadOnlyList<string>? ProductionApprovalProjects = null);
/// <summary>
/// <see cref="Bindings"/>, when present, replaces the legacy <see cref="Role"/>
/// and <see cref="Projects"/> pair with explicit role bindings.
/// </summary>
public sealed record InviteUserRequest(string Username, string DisplayName, string Role, IReadOnlyList<string>? Projects, IReadOnlyList<IamGrantRequest>? Bindings = null);
public sealed record AcceptInvitationRequest(string Token, string NewPassword);
public sealed record PasswordResetRequest(string? TemporaryPassword);
public sealed record RunnerEnrollmentRequest(string Name, IReadOnlyList<string>? Scopes, DateTime? ExpiresAt, DateTime? CredentialExpiresAt,
    IReadOnlyList<string>? Projects = null);
public sealed record RunnerProjectsRequest(IReadOnlyList<string>? Projects);
public sealed record RunnerRenewalPolicyRequest(bool? Enabled);
public sealed record RunnerEnrollRequest(string Code);
public sealed record RunnerRotateRequest(IReadOnlyList<string>? Scopes, DateTime? ExpiresAt);
public sealed record OneTimeSecretResponse(string RunnerId, string RunnerName, string CredentialId, string Secret, IReadOnlyList<string> Scopes, DateTime? ExpiresAt);
public sealed record OneTimeEnrollmentResponse(string EnrollmentCode, string Name, IReadOnlyList<string> Scopes, DateTime ExpiresAt,
    IReadOnlyList<string>? Projects = null)
{
    public string RepositoryAccess => RunnerScopes.RepositoryAccess(Scopes) ?? "none";
}
public sealed record PasswordResetResponse(string UserId, string TemporaryPassword, bool MustChangePassword);

internal sealed record LoginAttempt(int Failures, DateTime WindowStartedAt, DateTime? LockedUntil);

public sealed record RunSecurityAuditEvent(
    DateTime Timestamp,
    string Action,
    string TaskKey,
    string? Project,
    string InitiatingPrincipal,
    string ExecutingRunnerPrincipal,
    string? CredentialId,
    long? FencingToken = null,
    string? Outcome = null);

public sealed record UsageReaderToken
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Project { get; init; }
    public required string SecretHash { get; init; }
    public DateTime CreatedAt { get; init; }
    public string? CreatedBy { get; init; }
    public DateTime? ExpiresAt { get; init; }
    public DateTime? RevokedAt { get; init; }
}
