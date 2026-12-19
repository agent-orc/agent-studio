namespace AgentStudio.Tokens;

/// <summary>
/// Canonical token-aggregation surface for every observability consumer
/// (project token-usage panel, workspace timeline, status-bar usage modal,
/// ad-hoc usage chart, job-card footers). Reads combine historical bus
/// events, durable task receipts, and chat fallback receipts. See
/// <c>docs/system/domains/tokens.md</c>.
/// </summary>
public interface ITokenAggregator
{
    /// <summary>
    /// Bus-native diagnostic rollup for one project. Pre-computed buckets when no
    /// since/until is supplied; bounded scan otherwise. The canonical
    /// dimensions are byModel / byParticipant / byDay; the response also
    /// carries lifetime totals.
    /// </summary>
    TokenAggregateResponse ForProject(string project, DateTime? since = null, DateTime? until = null, CancellationToken ct = default);

    /// <summary>Lifetime + last-24h totals with Job/Supporting/Orchestrator split.</summary>
    ProjectTokenUsageSummary ProjectSummary(string projectName, string watchPath, DateTime? nowUtc = null);

    /// <summary>The same summary from a fresh ledger read for budget enforcement.</summary>
    ProjectTokenUsageSummary FreshProjectSummary(string projectName, string watchPath, DateTime? nowUtc = null);

    /// <summary>Per-job × per-day heatmap over the requested window.</summary>
    ProjectTokenHeatmap ProjectHeatmap(string projectName, string watchPath, int days, DateTime? nowUtc = null);

    /// <summary>Top-N jobs by total token spend.</summary>
    IReadOnlyList<ProjectExpensiveJob> ProjectExpensiveJobs(string projectName, string watchPath, int limit);

    /// <summary>Per-call drill-down for one job with delta-vs-prior.</summary>
    ProjectJobTokenDetail? ProjectJobDetail(string projectName, string watchPath, string jobId);

    /// <summary>Per-project lifetime totals + per-model split + estimated USD.</summary>
    TokenSummary LifetimeSummary(string projectName, string watchPath);

    /// <summary>Live aggregate over the supplied projects, without publishing a cache entry.</summary>
    TokenSummaryAggregate WorkspaceAggregate(IEnumerable<(string Name, string WatchPath)> projects);

    /// <summary>Live aggregate over every watched project, published to the workspace cache.</summary>
    TokenSummaryAggregate RefreshWorkspaceAggregate();

    /// <summary>Last persisted workspace aggregate, used for instant status-bar rendering.</summary>
    TokenSummaryAggregate? CachedWorkspaceAggregate();

    /// <summary>Per-job rollup for one project's job-card token footers.</summary>
    Dictionary<string, TaskTokenSummary> WorkspacePerJob(string projectName, string watchPath);

    /// <summary>(project, time-bucket) cells for the workspace tokens timeline.</summary>
    TokenTimeline WorkspaceTimeline(IEnumerable<(string Name, string WatchPath)> projects, int windowHours, int bucketMinutes, DateTime? nowUtc = null);

    /// <summary>
    /// Workspace timeline for an exact UTC calendar interval over the same merged
    /// ledger as <see cref="WorkspaceTimeline"/>. <paramref name="workspaceUsage"/>
    /// (keyed by project name) adds the workspace-scoped one-shot rows the usage
    /// cockpit cost also counts; its unattributed rows become an Unattributed row.
    /// </summary>
    TokenTimeline WorkspaceTimelineRange(IEnumerable<(string Name, string WatchPath)> projects, DateTime fromUtc, DateTime toUtc, int bucketMinutes,
        WorkspaceBusUsage? workspaceUsage = null);

    /// <summary>Workspace-wide ad-hoc one-shot call rollup (TitleGen, SummaryGen, ...).</summary>
    AdHocUsageAggregate AdHocAggregate(DateTime? since = null);

    /// <summary>Stored CLI receipts in an exact provider quota interval.</summary>
    CliWindowAttribution CliWindowAttribution(IEnumerable<(string Name, string WatchPath)> projects,
        string cliType, DateTime fromUtc, DateTime toUtc, WorkspaceBusUsage? workspaceUsage = null);
}
