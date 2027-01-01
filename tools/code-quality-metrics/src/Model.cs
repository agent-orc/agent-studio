namespace AgentStudio.CodeQualityMetrics;

/// <summary>Bumped whenever a field is added, removed or reinterpreted (AGT-5781 item 1).</summary>
public static class SchemaVersions
{
    public const int Measurement = 2;
}

public enum RepositoryState { Measured, NoSupportedCode }

public enum FileStatus { New, Changed, Unchanged }

/// <summary>Acceptance item: "The result names the command, the processor, the cores, the time and the memory."</summary>
public sealed record RunInfo(
    string Command,
    string Processor,
    int Cores,
    long ElapsedMs,
    long? PeakMemoryBytes);

public sealed record FileMetrics(
    string Path,
    string Part,
    string Feature,
    bool IsTestFile,
    int Lines,
    int Branches,
    int LongestMethodLines,
    int MostBranchesInMethod,
    int DeepestNesting,
    int DuplicateLines,
    IReadOnlyList<string> Uses,
    IReadOnlyList<string> UsedBy,
    IReadOnlyList<string> TestFilesNamingIt,
    int Changes,
    int Repairs,
    FileStatus Status);

/// <summary>Item 7: size, complexity, tests, error handling and warnings, for one part at one commit.</summary>
public sealed record PartSnapshot(
    // Size
    int ProductFiles,
    int ProductLines,
    int TemplateAndStyleLines,
    int MedianLinesPerFile,
    int MaxLinesPerFile,
    int Methods,
    int MedianLinesPerMethod,
    int CommentLines,
    int DuplicateLines,
    int FilesOver500Lines,
    int MethodsOver60Lines,
    // Complexity
    int Branches,
    int FilesOver80Branches,
    int MethodsOver15Branches,
    int MethodsNestedDeeperThan4,
    int MethodsWithMoreThan7Parameters,
    // Tests
    int TestMethods,
    int TestFiles,
    int TestLines,
    int SkippedTests,
    int FixedWaits,
    int TestFilesStartingAServer,
    int TestFilesWithoutVisibleCheck,
    // Error handling
    int EmptyCatchBlocks,
    int CatchesOfAnyError,
    int BlockingWaits,
    int SharedStaticState,
    // Warnings
    int SuppressedWarnings,
    int BangOperator,
    int AnyType,
    int ImportantDeclarations,
    int TodoFixmeHack);

public sealed record PartMetrics(string Name, PartSnapshot Commit, PartSnapshot? Base);

/// <summary>Item 8: too-complex, file-too-long, no-direct-test, for one file.</summary>
public sealed record RuleFinding(string Rule, string Path, string Part, bool IsNew, bool IsFixed);

/// <summary>Item 5 "Ring": the largest set of features of one part that all reach each other,
/// plus the links whose removal takes the most features out of it.</summary>
public sealed record FeatureRing(string Part, IReadOnlyList<string> Features, IReadOnlyList<LinkToCut> LinksToCut);

public sealed record FeatureNode(string Part, string Feature);

public sealed record FeatureLink(string Part, string FromFeature, string ToPart, string ToFeature, int FileCount);

public sealed record LinkToCut(string FromFeature, string ToFeature, int FileCount, int FeaturesFreed);

public sealed record ChangedTogetherPair(string FileA, string FileB, string Part, int CoChangeCount);

/// <summary>Item 5 "Points to trouble": AUC of a metric between repaired and other product files, 50 = chance.</summary>
public sealed record PointsToTroubleScore(string Metric, double Score);

public sealed record CommitHistorySummary(int Commits, int Repairs, int RepairedFiles);

public sealed record TrendPoint(DateOnly BucketStart, long ProductLines, long TestLines, int ProductFiles,
    int Branches, int FilesTooComplex, int FilesTooLong, string? Commit = null);

/// <summary>
/// Item 2: whether a runner host should measure a new commit of develop now, and what base to
/// measure it against. Studio answers this (rate limiting lives server-side, so the runner needs
/// no state of its own) and the runner carries the answer straight into a
/// <c>code-quality-measure</c> invocation; both sides already depend on this project, so the
/// wire shape lives here instead of a duplicate declaration on each side.
/// <see cref="PreviousTrend"/> carries the prior measurement's trend forward (item 9).
/// </summary>
public sealed record CodeQualityDueResponse(bool Due, string? Reason, string? BaseCommit, string? BaseLabel,
    IReadOnlyList<TrendPoint>? PreviousTrend = null);

public sealed record MeasurementResult(
    int SchemaVersion,
    string Commit,
    string? BaseCommit,
    // Item 3: the caller names the base's deploy label (e.g. "Deploy 100"); the tool only carries
    // it through, since deploy history is a Studio concept, not something git itself knows.
    string? BaseLabel,
    RepositoryState State,
    RunInfo Run,
    IReadOnlyList<PartMetrics> Parts,
    IReadOnlyList<FileMetrics> Files,
    IReadOnlyList<RuleFinding> Findings,
    IReadOnlyList<FeatureRing> Rings,
    // Item 12: the dependencies read answers "features/links for commit and base ring"; empty
    // when there is no base (item 3 "without a deploy there is no base").
    IReadOnlyList<FeatureRing> BaseRings,
    IReadOnlyList<ChangedTogetherPair> ChangedTogetherPairs,
    IReadOnlyList<PointsToTroubleScore> PointsToTrouble,
    CommitHistorySummary History,
    IReadOnlyList<TrendPoint> Trend,
    // Optional on input for records written by version 1.
    IReadOnlyList<FeatureNode>? Features = null,
    IReadOnlyList<FeatureLink>? Links = null,
    IReadOnlyList<FeatureNode>? BaseFeatures = null,
    IReadOnlyList<FeatureLink>? BaseLinks = null);
