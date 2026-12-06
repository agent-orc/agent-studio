using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

public sealed record ModelCallSeriesPoint(long OffsetMs, long FromMs, long UntilMs, ModelCallTotals Totals);
public sealed record ModelCallPointTotal(string Unit, decimal Amount, long Calls);

public sealed record ModelCallExplorerCoverage(
    string Snapshot, long DetailFromMs, long AtomMs, IReadOnlyList<ModelCallSeriesPoint> Series,
    IReadOnlyList<ModelCallPointTotal> ProviderPoints, long CallsWithPoints);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ModelCallScenarioRequest(
    long FromMs, long UntilMs, string? Card = null, int? Run = null, string? Host = null, string? Model = null,
    string? Level = null, string? Step = null, string? Cause = null, string? Kind = null, string? CardClass = null,
    string? Snapshot = null, long? Bucket = null, bool RemoveWaiting = false, string? LinkedResponse = null,
    string? TargetModel = null, string? TargetLevel = null);

public sealed record ModelCallScenarioSample(long Calls, long KnownTokens, long PricedCalls,
    long UnpricedKnownTokens, long MissingUsage, decimal? ListUsd);

public sealed record ModelCallScenarioResult(
    string Snapshot, ModelCallScenarioSample Baseline, ModelCallScenarioSample Scenario, long RemovedCalls,
    long WaitingMatches, long RoundMatches, long Overlap, long ComparableCalls, decimal? ComparableDeltaUsd,
    long DetailFromMs, IReadOnlyList<string> Assumptions);
