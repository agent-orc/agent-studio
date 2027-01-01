using AgentStudio.TaskServer.Contracts;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.TeamMembers;

public static class SteeringCaseStates
{
    /// <summary>The intent is durable; the ordinary task API has not yet confirmed the card.</summary>
    public const string Creating = "creating";
    public const string Created = "created";
    /// <summary>The recheck before the effect refused it; no card exists for this record.</summary>
    public const string Refused = "refused";

    public const string Pending = "pending";
    public const string Applied = "applied";
}

/// <summary>One steering update sent through the card's ordinary continuation, keyed by a stable operation ID.</summary>
public sealed record SteeringUpdateRecord(string OperationId, string EvidenceDigest, string State, DateTime AtUtc,
    IReadOnlyList<SteeringSourceRef> Sources, string? Reason = null);

/// <summary>
/// The linkage between one Steering condition and its one ordinary card. A
/// revert card has its own record whose <see cref="RevertOf"/> names the
/// condition of the tested change; its allowed paths are the tested paths.
/// </summary>
public sealed record SteeringCaseRecord(
    string ConditionKey, string WorkspaceId, string ProjectId, string Area, string CardId, int ActivationRevision,
    string OccurrenceId, string State, DateTime CreatedAtUtc, string EvidenceDigest,
    IReadOnlyList<SteeringSourceRef> Sources, SteeringIdentity Identity, string? FailureClass,
    IReadOnlyList<string> AllowedPaths, string RevertTarget, string BaseRevision,
    IReadOnlyList<SteeringUpdateRecord> Updates, string? Reason = null, SteeringBaseline? Baseline = null,
    SteeringExperimentRecord? Experiment = null, string? RevertOf = null);

public static class SteeringExperimentStates
{
    /// <summary>The tested change is integrated; no gate receipt has proved the declaration in use yet.</summary>
    public const string AwaitingDeployment = "awaiting-deployment";
    public const string Trial = "trial";
    /// <summary>A stop or a measured regression requested the revert; the trial is paused.</summary>
    public const string Reverting = "reverting";
    public const string Retained = "retained";
    public const string Inconclusive = "inconclusive";
    public const string Reverted = "reverted";
    /// <summary>The Owner kept a newer human revision of a tested path instead of reverting.</summary>
    public const string Superseded = "superseded";

    public static bool IsOpen(string state) => state is AwaitingDeployment or Trial or Reverting;
}

public static class SteeringRevertStates
{
    public const string Held = "held";
    public const string Requested = "requested";
    public const string Restored = "restored";
    public const string KeptHumanRevision = "kept-human-revision";
}

/// <summary>The first gate-stage receipt that proves the declaration at the trial revision is in use.</summary>
public sealed record SteeringDeploymentEvidence(string Attempt, string Revision, string StageId, string Host,
    string DeclarationSource, DateTimeOffset AtUtc);

/// <summary>One arm of a comparison with the gate attempts (gate run IDs) it counted.</summary>
public sealed record SteeringArmReceipt(DateTimeOffset FromUtc, DateTimeOffset ToUtc, SteeringArm Facts,
    IReadOnlyList<string> Attempts);

/// <summary>The latest GP-D9 B evaluation, with the exact evidence that produced it.</summary>
public sealed record SteeringOutcomeReceipt(string Verdict, string Reason, IReadOnlyList<string> Regressions,
    bool Improved, SteeringArmReceipt? Baseline, SteeringArmReceipt? Trial, DateTimeOffset? EvidenceThroughUtc,
    string EvidenceDigest, DateTime AtUtc);

public sealed record SteeringInterveningEdit(string Commit, IReadOnlyList<string> Paths);

/// <summary>The revert request of one experiment. The revert card has its own case record.</summary>
public sealed record SteeringRevertRecord(string State, string Reason, DateTime AtUtc, string ConditionKey,
    string? CardId = null, IReadOnlyList<SteeringInterveningEdit>? InterveningEdits = null,
    string? AcknowledgedHead = null, string? RecoveryCard = null, string? RestoredRevision = null,
    string? RestoredVerification = null);

/// <summary>
/// GP-D9 B experiment receipt of one integrated Steering card. The trial
/// revision, revert target, stage cohort, tested paths, rule, denominators and
/// stop rules are pinned when the card's delivery is integrated; the
/// deployment receipt, window bounds and host cohort are pinned once when a
/// gate receipt proves the declaration is in use. Later passes only add the
/// outcome and the revert.
/// </summary>
public sealed record SteeringExperimentRecord(
    string ExperimentId, string State, DateTime PinnedAtUtc, string CardId, string TrialRevision,
    DateTime IntegratedAtUtc, string? RevertTarget, string? RevertTargetEvidence,
    IReadOnlyList<string> StageCohort, IReadOnlyList<string> TestedPaths, string TestedPathsSource,
    SteeringOutcomeRule Rule, IReadOnlyList<string> Denominators, IReadOnlyList<string> StopRules,
    SteeringDeploymentEvidence? Deployment = null, IReadOnlyList<string>? HostCohort = null,
    DateTimeOffset? BaselineFromUtc = null, DateTimeOffset? TrialFromUtc = null, DateTimeOffset? TrialToUtc = null,
    SteeringOutcomeReceipt? Outcome = null, SteeringRevertRecord? Revert = null,
    DateTime? StoppedAtUtc = null, DateTime? ClosedAtUtc = null);

/// <summary>The latest decision for one condition, including holds with their reason and unknowns.</summary>
public sealed record SteeringDecisionRecord(string ConditionKey, string Action, string Reason,
    IReadOnlyList<SteeringSourceRef> Sources, SteeringIdentity Identity, string EvidenceDigest, DateTime AtUtc);

public sealed record SteeringLedgerV1(int SchemaVersion, IReadOnlyList<SteeringCaseRecord> Cases,
    IReadOnlyList<SteeringDecisionRecord> Decisions)
{
    internal static SteeringLedgerV1 Empty { get; } = new(1, [], []);
}

/// <summary>
/// Application-owned Steering linkage per workspace under
/// <c>TaskRepository/.metadata/steering-cases</c>. The record of a card or
/// update is written before its effect, so a restart or a duplicate delivery
/// reconciles by condition key and operation ID instead of acting twice.
/// </summary>
public sealed class SteeringCaseLedger
{
    private const int MaximumDecisions = 200;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = TeamMemberDataNames.StorageResolver,
        WriteIndented = true };
    private readonly object _gate = new();
    private readonly string? _root;
    private readonly IAtomicJsonFileWriter _writer = new AtomicJsonFileWriter();

    public SteeringCaseLedger(IConfiguration configuration) : this(
        string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null
            : Path.Combine(configuration["TaskRepository"]!, ".metadata", "steering-cases")) { }

    public SteeringCaseLedger(string? root) => _root = root;

    public SteeringLedgerV1 Read(string workspaceId)
    {
        lock (_gate) return Load(workspaceId);
    }

    internal SteeringLedgerV1 Update(string workspaceId, Func<SteeringLedgerV1, SteeringLedgerV1> change)
    {
        lock (_gate)
        {
            var next = change(Load(workspaceId));
            next = next with { Decisions = next.Decisions.OrderByDescending(row => row.AtUtc).Take(MaximumDecisions).ToArray() };
            var path = PathFor(workspaceId) ?? throw new InvalidOperationException("TaskRepository is required.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _writer.Write(path, JsonSerializer.Serialize(next, Json));
            return next;
        }
    }

    internal SteeringCaseRecord? Find(string workspaceId, string conditionKey)
        => Read(workspaceId).Cases.FirstOrDefault(row => row.ConditionKey == conditionKey);

    internal void Put(SteeringCaseRecord record)
        => Update(record.WorkspaceId, ledger => ledger with
        {
            Cases = [.. ledger.Cases.Where(row => row.ConditionKey != record.ConditionKey), record],
        });

    internal void Decide(string workspaceId, SteeringDecisionRecord decision)
        => Update(workspaceId, ledger => ledger with
        {
            Decisions = [.. ledger.Decisions.Where(row => row.ConditionKey != decision.ConditionKey), decision],
        });

    private SteeringLedgerV1 Load(string workspaceId)
    {
        var path = PathFor(workspaceId);
        return path is not null && File.Exists(path)
            ? JsonSerializer.Deserialize<SteeringLedgerV1>(File.ReadAllText(path), Json) ?? SteeringLedgerV1.Empty
            : SteeringLedgerV1.Empty;
    }

    private string? PathFor(string workspaceId)
    {
        if (_root is null) return null;
        if (!TeamMemberSlug.Pattern().IsMatch(workspaceId))
            throw new ArgumentException("Invalid workspace id.");
        return Path.Combine(_root, workspaceId + ".json");
    }
}
