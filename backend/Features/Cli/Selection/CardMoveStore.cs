using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Cli;

public sealed record CardMove(string Id, string CardKey, string Project, string TargetCli, string Model,
    string ThinkingLevel, DateTime Until, int? EndsAtUsedPct, string RoundId, string DecisionRecordId,
    string Reason, string SetBy, DateTime SetAt, SelectionRoute From, DistributionAction Action,
    string? EndReason = null, DateTime? EndedAt = null, string? EndedBy = null, bool ApplyRecorded = false, bool EndRecorded = false);

/// <summary>Status values of a step move or a tail allowance (AGT-5244).</summary>
public static class DistributionMoveStatus
{
    public const string Active = "active";
    public const string Restored = "restored";
    public const string Superseded = "superseded";
    public const string Failed = "failed";
}

/// <summary>
/// A time-boxed review step route change (AGT-5244). <see cref="ChangeId"/> is the step-route
/// writer's change id; it is null only between the durable record and a confirmed write.
/// </summary>
public sealed record StepMove(string Id, string Project, string PipelineType, string StepId, string TargetCli,
    string Model, string ThinkingLevel, DateTime Until, string RoundId, string DecisionRecordId, string Reason,
    string SetBy, DateTime SetAt, string Status, string? ChangeId = null, string? EndReason = null,
    DateTime? EndedAt = null, string? EndedBy = null, bool ApplyRecorded = false, bool EndRecorded = false);

/// <summary>
/// A time-boxed weekly cap allowance for the reset tail (AGT-5244). <see cref="ChangeId"/> is the
/// quota change request id; <see cref="Applied"/> turns true once the cap change is acknowledged.
/// </summary>
public sealed record TailAllowance(string Id, string Project, string Provider, string SubscriptionKey,
    string WindowLabel, DateTime ResetAt, int Ceiling, DateTime Until, string RoundId, string DecisionRecordId,
    string Reason, string SetBy, DateTime SetAt, string Status, Guid ChangeId, bool Applied = false,
    string? EndReason = null, DateTime? EndedAt = null, bool ApplyRecorded = false, bool EndRecorded = false)
{
    public bool SameWindow(string provider, string? subscriptionKey, string windowLabel) =>
        string.Equals(Provider, provider, StringComparison.OrdinalIgnoreCase) && SubscriptionKey == subscriptionKey
        && string.Equals(WindowLabel, windowLabel, StringComparison.OrdinalIgnoreCase);

    /// <summary>True while the approved cap holds and the coding reserve is lifted for this exact window.</summary>
    public bool Lifts(string provider, string? subscriptionKey, string windowLabel, DateTime? resetAt, DateTime now) =>
        Status == DistributionMoveStatus.Active && Applied && now < Until && resetAt == ResetAt
        && SameWindow(provider, subscriptionKey, windowLabel);
}

/// <summary>
/// The quota distribution move store under <c>.runtime/quota-distribution/</c>: card moves
/// (AGT-5243), review step moves and reset-tail allowances (AGT-5244), one file per kind.
/// </summary>
public sealed class CardMoveStore(IConfiguration configuration, IAtomicJsonFileWriter writer)
{
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string Directory => Path.Combine(configuration["TaskRepository"] ?? LocalStateRoot.Combine("agent-taskboard"),
        ".runtime", "quota-distribution");

    public IReadOnlyList<CardMove> Read() => Transact<IReadOnlyList<CardMove>>(rows => (null, rows));

    public IReadOnlyList<StepMove> ReadStepMoves() => TransactStepMoves<IReadOnlyList<StepMove>>(rows => (null, rows));

    public IReadOnlyList<TailAllowance> ReadAllowances() => TransactAllowances<IReadOnlyList<TailAllowance>>(rows => (null, rows));

    internal T Transact<T>(Func<CardMove[], (CardMove[]? Update, T Result)> change) => Transact("card-moves.json", change);

    internal T TransactStepMoves<T>(Func<StepMove[], (StepMove[]? Update, T Result)> change) => Transact("step-moves.json", change);

    internal T TransactAllowances<T>(Func<TailAllowance[], (TailAllowance[]? Update, T Result)> change) =>
        Transact("allowances.json", change);

    private T Transact<TRow, T>(string file, Func<TRow[], (TRow[]? Update, T Result)> change)
    {
        var path = Path.Combine(Directory, file);
        lock (_gate)
        {
            var rows = File.Exists(path)
                ? JsonSerializer.Deserialize<TRow[]>(File.ReadAllText(path), Json)
                    ?? throw new InvalidDataException($"Invalid quota distribution store {file}.") : [];
            var (update, result) = change(rows);
            if (update is not null) writer.WriteJson(path, update, Json);
            return result;
        }
    }
}
