namespace AgentStudio.TaskServer.Contracts;

public sealed record ModelCallExample(string Card, int Run, string Response, string Kind);

public sealed record ModelCallWaiting(
    string Classifier, long Responses, long KnownTokens, ModelCallExample Example);

public sealed record ModelCallStandingRow(
    string Host, string Step, long FirstMs, long LastMs, ModelCallTotals? Totals = null,
    ModelCallExample? Example = null, ModelCallProvenance? Provenance = null, string? Source = null,
    long? Executions = null, long? ProcessMs = null, long? ProcessIntervals = null, long UsageGaps = 0, long UnsplitReceipts = 0,
    IReadOnlyList<ModelCallWaiting>? Waiting = null, IReadOnlyList<string>? Discoveries = null,
    string? Attempt = null, string? Outcome = null);

public sealed record ModelCallStandingGap(string Host, long FromMs, long? UntilMs);

public sealed record ModelCallStandingView(
    string Snapshot, long DetailFromMs, ModelCallTotals Totals, IReadOnlyList<ModelCallPointTotal> ProviderPoints,
    IReadOnlyList<ModelCallStandingRow> Rows, ModelCallTotals? Other, bool EvidenceTruncated, IReadOnlyList<ModelCallStandingGap>? CaptureGaps = null);
