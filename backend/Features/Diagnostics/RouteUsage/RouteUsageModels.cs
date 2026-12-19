namespace AgentStudio.Diagnostics;

/// <summary>
/// Who called a route (AGT-4739). The class is derived from the credential the
/// access middleware established and from the <c>X-Client-Id</c> attribution
/// header; the counter stores only the class, never the identity behind it.
/// </summary>
public static class RouteUsageCallerClasses
{
    /// <summary>A signed-in human session (the Studio in a browser).</summary>
    public const string Browser = "browser";
    /// <summary>An enrolled runner or host credential.</summary>
    public const string Runner = "runner";
    /// <summary>An operator session, or a caller that names itself <c>operator-session</c> or <c>studio-op</c>.</summary>
    public const string OperatorTool = "operator-tool";
    /// <summary>Any other API token or service account, or a bearer a handler verified itself.</summary>
    public const string Token = "token";
    /// <summary>No credential the Studio accepted.</summary>
    public const string Unauthenticated = "unauthenticated";

    public static readonly IReadOnlyList<string> All = [Browser, Runner, OperatorTool, Token, Unauthenticated];
}

/// <summary>Totals of one route and caller class: status classes, alias hits and first and last call.</summary>
public sealed class RouteUsageCounts
{
    public long Total { get; set; }
    /// <summary>Calls per status class (<c>2xx</c>, <c>3xx</c>, <c>4xx</c>, <c>5xx</c>, <c>1xx</c>).</summary>
    public Dictionary<string, long> Statuses { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Calls that reached the route through <c>StudioV1LegacyRouteAlias</c>.</summary>
    public long ViaAlias { get; set; }
    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }
}

/// <summary>One stored key: route template, method and caller class with its totals and daily buckets.</summary>
public sealed class RouteUsageRecord
{
    public string Method { get; set; } = "";
    public string Template { get; set; } = "";
    public string CallerClass { get; set; } = "";
    public RouteUsageCounts Counts { get; set; } = new();
    /// <summary>Calls per UTC day (<c>yyyy-MM-dd</c>) and status class, within the daily retention.</summary>
    public SortedDictionary<string, Dictionary<string, long>> Days { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>What the one-time import from the control-plane audit log added.</summary>
public sealed record RouteUsageSeedInfo(
    DateTime ImportedAt, DateTime Before, long Entries, long Matched, long Unmatched, DateTime? EarliestAt);

/// <summary>The persisted counter file, <c>.runtime/route-usage/route-usage.json</c>.</summary>
public sealed class RouteUsageDocument
{
    public int SchemaVersion { get; set; } = RouteUsageStore.SchemaVersion;
    /// <summary>When this installation started counting live requests.</summary>
    public DateTime CountingSince { get; set; }
    public RouteUsageSeedInfo? Seed { get; set; }
    /// <summary>Requests not stored because the key limit was reached.</summary>
    public long DroppedRequests { get; set; }
    public List<RouteUsageRecord> Routes { get; set; } = [];
}

/// <summary>One registered route of this host: a method (or <c>*</c> for any) and its template.</summary>
public sealed record RouteDefinition(string Method, string Template);

public sealed record RouteUsageClassView(long Count, IReadOnlyDictionary<string, long> Statuses, DateTime? LastSeenAt);

/// <summary>One report row: a route, its counts per caller class and the marks a removal card must respect.</summary>
public sealed record RouteUsageRow(
    string Method,
    string Template,
    bool Registered,
    long Total,
    IReadOnlyDictionary<string, RouteUsageClassView> Classes,
    DateTime? LastSeenAt,
    long ViaAlias,
    bool StudioOp,
    bool V1Alias,
    bool Unused);

public sealed record RouteUsageSummary(int Routes, int Unused, int UnusedStudioOp, int UnusedV1Alias, int UnusedUnmarked);

public sealed record RouteUsageReport(
    DateTime GeneratedAt,
    DateTime CountingSince,
    DateTime EarliestDataAt,
    int DailyRetentionDays,
    RouteUsageSeedInfo? Seed,
    long DroppedRequests,
    IReadOnlyList<string> CallerClasses,
    RouteUsageSummary Summary,
    IReadOnlyList<RouteUsageRow> Routes);
