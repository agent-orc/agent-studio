using AgentStudio.CodeQualityMetrics;

namespace AgentStudio.CodeQuality;

/// <summary>What the store keeps for one commit (AGT-5781 item 11: one file per measurement).</summary>
public sealed record CodeQualityRecord(string Project, DateTimeOffset RecordedAtUtc, MeasurementResult Measurement,
    int? FileCount = null);

/// <summary>Points the store at the most recently accepted measurement for a project.</summary>
public sealed record CodeQualityLatestPointer(string Commit);

/// <summary>Item 12 `latest`: everything but the heavy per-file list. A project with no stored
/// measurement still answers 200 with <see cref="Measured"/> false and a <see cref="Reason"/>.</summary>
public sealed record CodeQualityLatestResponse(
    bool Measured,
    string? Reason,
    int? SchemaVersion,
    string? Commit,
    string? BaseCommit,
    string? BaseLabel,
    string? State,
    RunInfo? Run,
    DateTimeOffset? RecordedAtUtc,
    IReadOnlyList<PartMetrics>? Parts,
    IReadOnlyList<ChangedTogetherPair>? ChangedTogetherPairs,
    IReadOnlyList<PointsToTroubleScore>? PointsToTrouble,
    CommitHistorySummary? History,
    IReadOnlyList<TrendPoint>? Trend,
    int? FileCount,
    int? FindingCount,
    IReadOnlyList<FindingCounts>? FindingCounts = null,
    IReadOnlyList<FeatureRing>? Rings = null,
    IReadOnlyList<FeatureRing>? BaseRings = null);

public sealed record FindingCounts(string Rule, int Current, int New, int Fixed);

/// <summary>Item 12 `files`: column-based so a reader only pays for the columns it asks for,
/// and the whole table compresses well (repeated part/feature/status strings column-adjacent).</summary>
public sealed record CodeQualityFilesResponse(
    string Commit,
    int Total,
    int Page,
    int PageSize,
    IReadOnlyList<string> Path,
    IReadOnlyList<string> Part,
    IReadOnlyList<string> Feature,
    IReadOnlyList<bool> IsTestFile,
    IReadOnlyList<int> Lines,
    IReadOnlyList<int> Branches,
    IReadOnlyList<int> LongestMethodLines,
    IReadOnlyList<int> MostBranchesInMethod,
    IReadOnlyList<int> DeepestNesting,
    IReadOnlyList<int> DuplicateLines,
    IReadOnlyList<int> Changes,
    IReadOnlyList<int> Repairs,
    IReadOnlyList<string> Status,
    IReadOnlyList<IReadOnlyList<string>> Uses,
    IReadOnlyList<int> UsedByCount,
    IReadOnlyList<int> DirectTestCount);

/// <summary>Item 12 `dependencies`: features and links for the commit and, when there is a base,
/// the base ring too.</summary>
public sealed record CodeQualityDependenciesResponse(
    bool Measured,
    string? Reason,
    string? Commit,
    string? BaseCommit,
    string? BaseLabel,
    IReadOnlyList<FeatureRing>? Rings,
    IReadOnlyList<FeatureRing>? BaseRings,
    IReadOnlyList<FeatureNode>? Features = null,
    IReadOnlyList<FeatureLink>? Links = null,
    IReadOnlyList<FeatureNode>? BaseFeatures = null,
    IReadOnlyList<FeatureLink>? BaseLinks = null);

public sealed record CodeQualityFindingsResponse(
    IReadOnlyList<RuleFinding> Items, int Total, int Page, int PageSize, string? Commit = null);
