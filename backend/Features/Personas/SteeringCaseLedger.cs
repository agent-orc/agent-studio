using System.Text.Json;
using AgentStudio.Persistence;

namespace AgentStudio.Personas;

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

/// <summary>The linkage between one Steering condition and its one ordinary card.</summary>
public sealed record SteeringCaseRecord(
    string ConditionKey, string WorkspaceId, string ProjectId, string Area, string CardId, int ActivationRevision,
    string OccurrenceId, string State, DateTime CreatedAtUtc, string EvidenceDigest,
    IReadOnlyList<SteeringSourceRef> Sources, SteeringIdentity Identity, string? FailureClass,
    IReadOnlyList<string> AllowedPaths, string RevertTarget, string BaseRevision,
    IReadOnlyList<SteeringUpdateRecord> Updates, string? Reason = null, SteeringBaseline? Baseline = null);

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
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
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
        if (!PersonaDescriptorValidator.Slug().IsMatch(workspaceId))
            throw new ArgumentException("Invalid workspace id.");
        return Path.Combine(_root, workspaceId + ".json");
    }
}
