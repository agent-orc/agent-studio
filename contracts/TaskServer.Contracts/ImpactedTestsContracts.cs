namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// AGT-5785: one type a changed <see cref="ImpactedTestFileAudit"/> file
/// matches, with how many test files across the affected .NET test projects
/// name that type (the rarity term of the closest-first ranking: fewer
/// naming files score the file higher).
/// </summary>
public sealed record ImpactedTestTypeMatch(string Type, int TestFileCount);

/// <summary>
/// AGT-5785: one .NET test file the review's closest-first selection
/// considered. <see cref="Order"/> is the 1-based closest-first rank shared
/// by every file a partial class splits across (0 for a file that is part of
/// the change itself and always runs, outside the time budget). The recorded
/// decision wins at the review limit. Other limits use DotNetReviewCut.Selected.
/// </summary>
public sealed record ImpactedTestFileAudit
{
    public string Path { get; init; } = "";
    public string Project { get; init; } = "";
    public int Order { get; init; }
    /// <summary>The file itself is part of the change (or a naming/process convention); it always runs.</summary>
    public bool PartOfChange { get; init; }
    /// <summary>Whether the source itself changed. Older mandatory rows include conventions.</summary>
    public bool? ChangedSource { get; init; }
    public decimal EstimatedSeconds { get; init; }
    /// <summary>Actual recorded decision, absent on earlier structured audits.</summary>
    public bool? Selected { get; init; }
    public int Cases { get; init; }
    public IReadOnlyList<ImpactedTestTypeMatch> MatchedTypes { get; init; } = [];
    /// <summary>Test classes this file declares, so a later red test can be matched back to its row.</summary>
    public IReadOnlyList<string> Classes { get; init; } = [];
}

/// <summary>
/// AGT-5785: the structured closest-first file list behind a review's "fast
/// .NET review" selection. <see cref="Files"/> is capped at
/// <see cref="FileCap"/> entries. Selected files have priority for storage. Rows appear with every
/// <see cref="ImpactedTestFileAudit.PartOfChange"/> file first (by path),
/// then every other matching file by <see cref="ImpactedTestFileAudit.Order"/>;
/// <see cref="TotalMatchedFiles"/> states the true total even when the list
/// is capped.
/// </summary>
public sealed record ImpactedTestSelectionAudit
{
    public const int FileCap = 500;
    public const int DefaultTimeLimitMinutes = 10;

    public IReadOnlyList<ImpactedTestFileAudit> Files { get; init; } = [];
    public int TotalMatchedFiles { get; init; }
    /// <summary>
    /// The true total estimated seconds across every matched file, even one the
    /// <see cref="FileCap"/>-file cap on <see cref="Files"/> leaves out. Zero on an audit
    /// written before this field existed; a reader falls back to summing <see cref="Files"/>.
    /// </summary>
    public decimal TotalSeconds { get; init; }
    /// <summary>Recorded totals before the file cap, including mandatory files.</summary>
    public int? SelectedFiles { get; init; }
    public decimal? SelectedSeconds { get; init; }
    public int TimeLimitMinutes { get; init; } = DefaultTimeLimitMinutes;
}
