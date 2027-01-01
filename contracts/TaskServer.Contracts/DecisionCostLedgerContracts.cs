namespace AgentStudio.TaskServer.Contracts;

public sealed record DecisionCostLedgerTarget(string Kind, string Id, string? Card = null, string? Run = null);
public sealed record DecisionCostLedgerRequest(string DecisionId, IReadOnlyList<DecisionCostLedgerTarget> Targets);
public sealed record DecisionCostLedgerResult(IReadOnlyList<ModelCallGroup> ByDecider,
    IReadOnlyList<ModelCallGroup> ByTarget, ModelCallTotals Consequences);
