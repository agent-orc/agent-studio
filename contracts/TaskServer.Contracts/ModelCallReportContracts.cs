namespace AgentStudio.TaskServer.Contracts;

public sealed record ModelCallReportBreakdown(string Dimension, IReadOnlyList<ModelCallGroup> Groups, ModelCallTotals? Other);

public sealed record ModelCallReportCard(string Card, ModelCallTotals Totals,
    IReadOnlyList<ModelCallGroup> LeadingSteps, long OneShots);

public sealed record ModelCallReportSource(string Host, long Streams, long LaggingStreams, long GapStreams,
    long RejectedFrames, long Quarantined, long? LastSourceMs, long LastReceiptMs, long LongestLagMs = 0);

public sealed record ModelCallReportRound(string Aspect, string Attribution, long Rounds, ModelCallTotals Totals);

public sealed record ModelCallReportOneShotCard(string Card, long Executions);

public sealed record ModelCallReportEvidence(
    IReadOnlyList<ModelCallReportBreakdown> Breakdowns, IReadOnlyList<ModelCallReportCard> TopCards,
    IReadOnlyList<ModelCallReportSource> Sources, IReadOnlyList<ModelCallReportRound> FindingRounds,
    long TechnicalRepeatRuns, long OneShots, long CardsWithOneShots, long UnsplitReviewOrLegacyReceipts,
    long ReasoningTokens, long CacheWriteTokens, long ReasoningReportedCalls, long CacheWriteReportedCalls,
    IReadOnlyList<ModelCallReportOneShotCard>? OneShotsByCard = null, long SharedOneShots = 0);

public sealed record ModelCallReportPolicy(string Workspace, long ErasedBeforeMs, int DetailRetentionDays);

public sealed record ModelCallReportQuery(string Project, ModelCallReportPolicy Policy, ModelCallWindow Window,
    ModelCallReportEvidence Evidence);
