namespace AgentStudio.Diagnostics;

/// <summary>One of the largest answers a page loaded: the path without its query, and the unpacked bytes.</summary>
public sealed record PageSpeedAnswer(string Path, long Bytes);

/// <summary>
/// What the browser measured for one page. Requests and data cover the load and the ten idle
/// seconds after it; the heap is read at the end of them.
/// </summary>
public sealed record PageSpeedValues(double ReadableSeconds, double LoadMainThreadSeconds, double IdleMainThreadSeconds,
    long HeapBytes, int Requests, long DataBytes, IReadOnlyList<PageSpeedAnswer> Largest);

/// <summary>One page after one deploy: its values, or the reason why it has none.</summary>
public sealed record PageSpeedPageResult(string Page, string? Route, PageSpeedValues? Values, string? Reason);

public sealed record PageSpeedDeploy(string Id, string? Version, string Commit, DateTimeOffset CompletedAtUtc)
{
    /// <summary>The name in a sentence, for example <c>Deploy 99 (v0.9.5)</c>. An id without the word gets it.</summary>
    internal string Name => (Id.StartsWith("deploy", StringComparison.OrdinalIgnoreCase) ? Id : $"deploy {Id}")
        + (Version is { Length: > 0 } version && version != Id ? $" ({version})" : "");
}

/// <summary>The stored measurement of one deploy.</summary>
public sealed record PageSpeedMeasurement(PageSpeedDeploy Deploy, DateTimeOffset MeasuredAtUtc,
    IReadOnlyList<PageSpeedPageResult> Pages);

/// <summary>A value with a limit. <see cref="Previous"/> and <see cref="Change"/> refer to the last deploy that measured the page.</summary>
public sealed record PageSpeedMetric(string Id, string Unit, double? Value, double Limit, double? Previous, double? Change, bool Over);

/// <summary><see cref="State"/> is <c>within</c>, <c>over</c> or <c>not-measured</c>; the last one has a <see cref="Reason"/>.</summary>
public sealed record PageSpeedRow(string Id, string Title, string? Route, string State, string? Reason,
    IReadOnlyList<PageSpeedMetric> Metrics, PageSpeedValues? Values, PageSpeedDeploy? PreviousDeploy);

/// <summary>Answer of <c>GET /api/diagnostics/page-speed</c>.</summary>
public sealed record PageSpeedResponse(bool SetUp, PageSpeedDeploy? Deploy, DateTimeOffset? MeasuredAtUtc,
    string? Notice, IReadOnlyList<PageSpeedRow> Pages);

/// <summary>A page that went over the limits of <see cref="Metrics"/> with <see cref="Deploy"/> and has stayed over them.</summary>
internal sealed record PageSpeedCrossing(PageSpeedPage Page, PageSpeedMeasurement Measurement, IReadOnlyList<PageSpeedMetric> Metrics)
{
    internal PageSpeedDeploy Deploy => Measurement.Deploy;
}
