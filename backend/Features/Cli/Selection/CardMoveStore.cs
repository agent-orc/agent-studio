using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Cli;

public sealed record CardMove(string Id, string CardKey, string Project, string TargetCli, string Model,
    string ThinkingLevel, DateTime Until, int? EndsAtUsedPct, string RoundId, string DecisionRecordId,
    string Reason, string SetBy, DateTime SetAt, SelectionRoute From, DistributionAction Action,
    string? EndReason = null, DateTime? EndedAt = null, string? EndedBy = null, bool ApplyRecorded = false, bool EndRecorded = false);

public sealed class CardMoveStore(IConfiguration configuration, IAtomicJsonFileWriter writer)
{
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string PathName => Path.Combine(configuration["TaskRepository"] ?? LocalStateRoot.Combine("agent-taskboard"),
        ".runtime", "quota-distribution", "card-moves.json");

    public IReadOnlyList<CardMove> Read() => Transact<IReadOnlyList<CardMove>>(rows => (null, rows));

    internal T Transact<T>(Func<CardMove[], (CardMove[]? Update, T Result)> change)
    {
        lock (_gate)
        {
            var rows = File.Exists(PathName)
                ? JsonSerializer.Deserialize<CardMove[]>(File.ReadAllText(PathName), Json)
                    ?? throw new InvalidDataException("Invalid card move store.") : [];
            var (update, result) = change(rows);
            if (update is not null) writer.WriteJson(PathName, update, Json);
            return result;
        }
    }
}
