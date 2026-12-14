using AgentStudio.DecisionRecords;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

internal sealed record DecisionDeskActionRequest(string? OccurrenceId, string? Revision, string? Reason,
    string? IdempotencyKey, string? Instruction = null, AcceptanceException? Acceptance = null,
    DeskGapRequest? Gap = null);

internal sealed record DecisionDeskIntent(string Project, string SubjectKey, string OccurrenceId,
    string SourceRevision, string CardRevision, string Action, string Reason, string? Instruction)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcceptanceException? Acceptance { get; init; }
}

internal sealed record DecisionDeskEffect(string Lane, string? FollowUp = null, string? NextRoundId = null);

internal sealed record DecisionDeskReceipt(string Id, DecisionDeskIntent Intent, string Actor, DateTimeOffset RecordedAtUtc)
{
    public string Status { get; init; } = "recorded";
    public string? Subject { get; init; }
    public bool JournalProjected { get; init; }
    public string? GapFindingId { get; init; }
    public DeskGapReceipt? Gap { get; init; }
    public string? TargetLane { get; init; }
    public string? SourceLane { get; init; }
    public string? ApprovalId { get; init; }
    public string? ApprovedBy { get; init; }
    public string? DelegatedBy { get; init; }
    public string? GrantId { get; init; }
    public string? ArmingId { get; init; }
    public string? Operation { get; init; }
    public long? AuditSequence { get; init; }
    public string? Timeline { get; init; }
    public IReadOnlyList<OperatorEvidenceLink> Evidence { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DecisionId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? SourceRunIds { get; init; }
    public IReadOnlyList<string> SourceDecisionIds { get; init; } = [];
    public string? SourceTaskId { get; init; }
    public HumanReviewDecisionEndpoints.ReviewerIdentity? Reviewer { get; init; }
    public DateTimeOffset? ResolvedAtUtc { get; init; }
    public DecisionDeskEffect? Effect { get; init; }
    public JsonElement? Failure { get; init; }
    public string? UncoveredPublication { get; init; }
    public string? ProofRoute { get; init; }

    public required string IntentDigest { get; init; }
    public int HttpStatus { get; init; } = 200;
}

/// <summary>Durable command identity lives beside the installation's other operator state.</summary>
internal sealed class DecisionDeskReceiptStore(IConfiguration configuration, IAtomicJsonFileWriter writer,
    StudioDecisionStore decisions)
{
    internal SemaphoreSlim Gate { get; } = new(1, 1);

    internal static string Id(string actor, string key)
        => ControlPlaneAuditLog.Sha256Hex(JsonSerializer.Serialize(new[] { actor, key }));

    internal DecisionDeskReceipt? Read(string id)
    {
        if (id.Length != 64 || !id.All(Uri.IsHexDigit)) return null;
        try
        {
            return JsonSerializer.Deserialize<DecisionDeskReceipt>(File.ReadAllText(PathFor(id)))
                ?? throw new IOException("The decision receipt is empty.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal void Save(DecisionDeskReceipt receipt)
    {
        if (receipt is { DecisionId: { } id, ResolvedAtUtc: { } at, Status: "applied" or "failed" })
        {
            decisions.Append(id, "settled", Step(receipt, at, StudioDecisionStatuses.Decided), _ =>
            {
                Write(receipt);
                return true;
            });
            return;
        }
        Write(receipt);
    }

    internal DecisionDeskReceipt Record(DecisionDeskReceipt receipt)
    {
        decisions.WriteChoice(StudioDecisionWriter.Source("decision-desk", receipt.Id), receipt.Intent.Project,
            $"Decision Desk action for {receipt.Intent.SubjectKey}", receipt.Intent.SubjectKey,
            Step(receipt, receipt.RecordedAtUtc, StudioDecisionStatuses.Open), id =>
            {
                receipt = receipt with { DecisionId = id };
                Write(receipt);
                return true;
            });
        return receipt;
    }

    private static StudioDecisionStep Step(DecisionDeskReceipt receipt, DateTimeOffset at, string status) =>
        StudioDecisionWriter.Step(receipt.Status, at.UtcDateTime, receipt.Intent.Action,
            receipt.Intent.Reason, receipt.Actor, StudioDecisionDecider.ActorKind(receipt.Actor), status);

    private void Write(DecisionDeskReceipt receipt) => writer.WriteJson(PathFor(receipt.Id), receipt);

    internal IEnumerable<string> ReceiptIds()
    {
        if (string.IsNullOrWhiteSpace(configuration["TaskRepository"])) return [];
        var folder = Path.GetDirectoryName(PathFor(""))!;
        return Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*.json").Select(Path.GetFileNameWithoutExtension).OfType<string>()
            : [];
    }

    private string PathFor(string id) => Path.Combine(configuration["TaskRepository"]
        ?? throw new InvalidOperationException("TaskRepository is required."), ".operator", "decision-desk", id + ".json");
}
