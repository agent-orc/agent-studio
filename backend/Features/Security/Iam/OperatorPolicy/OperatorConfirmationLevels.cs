using System.Text.Json.Serialization;

namespace AgentStudio.Security;

/// <summary>
/// What an operator principal's catalogued operation asks of the Owner before
/// it runs (Owner decision 06.12.2026, AGT-4747). The role decides what is
/// possible; the level decides what is asked.
/// </summary>
public static class OperatorConfirmationLevels
{
    /// <summary>Runs at once and is audited.</summary>
    public const string Free = "free";
    /// <summary>Waits for an Owner click in Studio.</summary>
    public const string Click = "click";
    /// <summary>Waits for an Owner confirmation with a second factor.</summary>
    public const string SecondFactor = "second-factor";

    public static readonly IReadOnlyList<string> All = [Free, Click, SecondFactor];

    /// <summary>Where the Owner flips a level; every refusal names it.</summary>
    public const string Switch = "Settings > Access > Confirmation levels";

    /// <summary>The page link of the switch, relative to the Studio origin.</summary>
    public const string SwitchLink = "/#/workspace/settings/access?section=confirmation-levels";

    public static bool IsKnown(string? level) => level is Free or Click or SecondFactor;

    /// <summary>The rank of a level: free 0, click 1, second-factor 2; unknown reads as second-factor.</summary>
    public static int Rank(string? level) => level switch { Free => 0, Click => 1, _ => 2 };

    public static string Stricter(string? left, string? right) => Rank(left) >= Rank(right) ? Normalize(left) : Normalize(right);

    /// <summary>A stored or recorded level; an unknown or missing value fails closed to second-factor.</summary>
    public static string Normalize(string? level) => IsKnown(level) ? level! : SecondFactor;

    /// <summary>
    /// The Owner's defaults of 06.12.2026. Card work, review step models,
    /// gate reruns, host drain and resume, service restarts and stage deploys
    /// with full gate evidence run at once; override acceptances and
    /// production promotion wait for a click; secrets, keys, access, exposure,
    /// deletion, history, gate bypass, enrollment and grants need a second
    /// factor. An operation the Owner's list does not name keeps its old
    /// weight: routine (T1) host credentials and configuration wait for a
    /// click, other high-risk (T2) operations for a second factor.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> Defaults = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [OperatorOperationIds.ToolUseRead] = Free,
        [OperatorOperationIds.Observe] = Free,
        [OperatorOperationIds.HostInspect] = Free,
        [OperatorOperationIds.RouteRequestPreview] = Free,
        [OperatorOperationIds.RouteRequestApply] = Free,
        [OperatorOperationIds.CardRequeue] = Free,
        [OperatorOperationIds.CardSteer] = Free,
        [OperatorOperationIds.CardAttention] = Free,
        [OperatorOperationIds.CardArchive] = Free,
        // AGT-5883 (Owner decision 02.01.2027): archiving is not an Owner matter, unintegrated delivery included.
        [OperatorOperationIds.CardArchiveOverride] = Free,
        [OperatorOperationIds.CardAccept] = Free,
        [OperatorOperationIds.CardRoute] = Free,
        [OperatorOperationIds.CardExclusive] = Free,
        [OperatorOperationIds.CardImprovement] = Free,
        [OperatorOperationIds.CardPromptAppend] = Free,
        [OperatorOperationIds.StepRouteSet] = Free,
        [OperatorOperationIds.ProviderPreferenceSet] = Free,
        [OperatorOperationIds.DistributionApply] = Free,
        [OperatorOperationIds.GoalChange] = Free,
        [OperatorOperationIds.AttentionDismiss] = Free,
        [OperatorOperationIds.OperatorArtifactRetry] = Free,
        [OperatorOperationIds.OperatorLogAppend] = Free,
        // AGT-4761: Dossier authoring runs at once; archiving a Dossier is routine.
        [OperatorOperationIds.DossierCreate] = Free,
        [OperatorOperationIds.DossierPublish] = Free,
        [OperatorOperationIds.DossierSet] = Free,
        [OperatorOperationIds.DossierMove] = Free,
        [OperatorOperationIds.DossierDecision] = Free,
        // AGT-5024: milestones record the development; the team lead decides them.
        [OperatorOperationIds.MilestonePropose] = Free,
        [OperatorOperationIds.MilestoneDecide] = Free,
        [OperatorOperationIds.MilestoneSeen] = Free,
        [OperatorOperationIds.MilestoneCourseCorrect] = Free,
        [OperatorOperationIds.ServiceRestart] = Free,
        [OperatorOperationIds.HostDrain] = Free,
        [OperatorOperationIds.HostResume] = Free,
        [OperatorOperationIds.HostLogsCollect] = Free,
        [OperatorOperationIds.GateRerun] = Free,
        [OperatorOperationIds.StageDeploy] = Free,
        [OperatorOperationIds.DeployRecord] = Free,

        [OperatorOperationIds.CardAcceptOverride] = Click,
        [OperatorOperationIds.ProductionPromote] = Click,
        [OperatorOperationIds.HostConfigurationApply] = Click,
        [OperatorOperationIds.HostCertificateIssue] = Click,
        [OperatorOperationIds.HostCertificateRevoke] = Click,
        [OperatorOperationIds.HostedGitCreate] = Free,
        [OperatorOperationIds.ProjectTestingSet] = Click,
        [OperatorOperationIds.RunnerCapacityTrial] = Click,
        [OperatorOperationIds.PostMergeStopLift] = Click,

        [OperatorOperationIds.SecretsChange] = SecondFactor,
        [OperatorOperationIds.KeysRotate] = SecondFactor,
        [OperatorOperationIds.AccessChange] = SecondFactor,
        [OperatorOperationIds.ExposureChange] = SecondFactor,
        [OperatorOperationIds.DataDelete] = SecondFactor,
        [OperatorOperationIds.HistoryRewrite] = SecondFactor,
        [OperatorOperationIds.GateBypass] = SecondFactor,
        [OperatorOperationIds.HostEnrollment] = SecondFactor,
        [OperatorOperationIds.GrantChange] = SecondFactor,
        [OperatorOperationIds.CatalogueChange] = SecondFactor,
        [OperatorOperationIds.DeployBlockerOverride] = SecondFactor,
        [OperatorOperationIds.TeamMemberChangeRequest] = SecondFactor,
    };

    /// <summary>
    /// Levels the Owner cannot change. Reads are never asked. Access, grants
    /// and the levels themselves stay with the Owner's second factor: changing
    /// a level is itself <c>second-factor</c>.
    /// </summary>
    private static readonly IReadOnlySet<string> Fixed = new HashSet<string>(StringComparer.Ordinal)
    {
        OperatorOperationIds.ToolUseRead, OperatorOperationIds.Observe, OperatorOperationIds.AccessChange, OperatorOperationIds.GrantChange,
        OperatorOperationIds.CatalogueChange,
        OperatorOperationIds.TeamMemberChangeRequest,
    };

    /// <summary>
    /// The lowest level an operation may take, because its handler acts only
    /// on an Owner's approval of the exact request: an override acceptance gains
    /// <c>project.cards.override</c> only from it (ES-D8 A), a gate bypass and
    /// a blocker override record the approving Owner, and only the Owner lifts
    /// a develop stop (AGT-4760).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> Floors = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [OperatorOperationIds.CardAcceptOverride] = Click,
        [OperatorOperationIds.GateBypass] = Click,
        [OperatorOperationIds.DeployBlockerOverride] = Click,
        [OperatorOperationIds.PostMergeStopLift] = Click,
        [OperatorOperationIds.TeamMemberChangeRequest] = SecondFactor,
    };

    /// <summary>
    /// True for an operation an operator token or operator session asks by
    /// level. Team member and Steering operations keep their team member grants and
    /// scoped admission (SM-4).
    /// </summary>
    public static bool Applies(string operationId)
        => !OperatorOperationIds.TeamMemberAll.Contains(operationId)
           && !OperatorOperationCatalog.ScopedTeamMemberOperations.Contains(operationId)
           && OperatorOperationCatalog.Find(operationId) is not null;

    /// <summary>The Owner's default for an operation; an uncatalogued id fails closed to second-factor.</summary>
    public static string Default(string operationId) => Defaults.TryGetValue(operationId, out var level) ? level : SecondFactor;

    /// <summary>True when the Owner's defaults name the operation; the inventory requires it for every level-gated one.</summary>
    public static bool HasExplicitDefault(string operationId) => Defaults.ContainsKey(operationId);

    public static bool IsFixed(string operationId) => Fixed.Contains(operationId);

    public static string Floor(string operationId) => Floors.TryGetValue(operationId, out var level) ? level : Free;

    /// <summary>
    /// The level that applies: the Owner's stored choice where it is allowed,
    /// otherwise the default. A stored level below the floor or on a fixed
    /// operation never applies.
    /// </summary>
    public static string Effective(string operationId, string? stored)
        => IsFixed(operationId) || !IsKnown(stored) ? Default(operationId)
            : Rank(stored) < Rank(Floor(operationId)) ? Floor(operationId)
            : stored!;

    /// <summary>The level as a refusal names it, with the switch that changes it.</summary>
    public static string Describe(string operationId, string level)
        => $"'{operationId}' is at confirmation level {level} ({Switch}).";
}

/// <summary>The Owner's stored choice of a level for one operation; an operation without one has its default.</summary>
public sealed record OperatorConfirmationLevelSetting
{
    public required string Operation { get; init; }
    public required string Level { get; init; }
    public DateTime ChangedAt { get; init; }
    public string? ChangedBy { get; init; }
    public string? Note { get; init; }
}

/// <summary>One operation as the levels page and <c>studio-op auth status</c> read it.</summary>
public sealed record OperatorConfirmationLevelView(
    string Operation,
    string Title,
    OperatorTier Tier,
    string Level,
    string DefaultLevel,
    bool Changeable,
    string Floor,
    [property: JsonPropertyName("refusedToOperatorSessions")] bool RefusedToOperatorSessions,
    DateTime? ChangedAt,
    string? ChangedBy);

public sealed record SetOperatorConfirmationLevelRequest(string? Level, string? Note);

/// <summary>
/// One save of the levels page (AGT-4748): several changes, one note, one
/// second factor (<c>PUT /api/auth/iam/operator-confirmation-levels</c>).
/// </summary>
public sealed record SetOperatorConfirmationLevelsRequest(IReadOnlyList<OperatorConfirmationLevelChange>? Changes, string? Note);

public sealed record OperatorConfirmationLevelChange(string? Operation, string? Level);

/// <summary>What an operator principal may do and what Studio asks of the Owner first (<c>GET /api/operator/access</c>).</summary>
public sealed record OperatorAccessView(
    string Actor,
    string Kind,
    string? DelegatedBy,
    IReadOnlyList<OperatorAccessRole> Roles,
    IReadOnlyList<OperatorConfirmationLevelView> Levels,
    string Switch);

public sealed record OperatorAccessRole(string Role, string Scope, string? Project);

/// <summary>A waiting or decided approval as its requesting principal reads it (<c>GET /api/operator/approvals/{id}</c>).</summary>
public sealed record OperatorOwnApprovalView(
    string Id,
    string Operation,
    string Level,
    string State,
    string Link,
    DateTime RequestedAt,
    DateTime ExpiresAt,
    string? DecidedBy,
    DateTime? DecidedAt,
    string? DecisionNote,
    DateTime? ApprovalExpiresAt);
