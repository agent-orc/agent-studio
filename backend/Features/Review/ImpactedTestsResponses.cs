using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>AGT-5785: one card in the "last 30 cards with a reviewed .NET change" list.</summary>
internal sealed record ImpactedTestsCardSummary(string CardKey, string Title, DateTimeOffset ReviewedAt);

internal sealed record ImpactedTestsCardListResponse(IReadOnlyList<ImpactedTestsCardSummary> Cards);

/// <summary>
/// AGT-5785: how a card's <see cref="ImpactedTestsCardAuditResponse.Audit"/> was recovered.
/// <see cref="Structured"/> is a review's own <see cref="ImpactedTestSelectionAudit"/>.
/// <see cref="Legacy"/> is a degraded reconstruction from a pre-AGT-5785 review's free-text
/// reasons (path, recorded decision and estimated seconds, with a limit when available).
/// <see cref="NoMatch"/> is a real .NET change whose review matched no test file.
/// </summary>
internal enum ImpactedTestsAuditMode { Structured, Legacy, NoMatch }

/// <summary>
/// AGT-5785: what the review's stored files would select at one of the four slider minutes,
/// recomputed by replaying <c>AgentStudio.Gates.DotNetReviewCut.Selected</c> against the same
/// stored rows — never by replanning or touching git.
/// </summary>
internal sealed record ImpactedTestsLimitOutcome
{
    public int LimitMinutes { get; init; }
    /// <summary>This is the limit the real review used.</summary>
    public bool IsReviewLimit { get; init; }
    /// <summary>Paths of listed files selected at this limit, shared by the table and the fault panel.</summary>
    public IReadOnlyList<string> SelectedPaths { get; init; } = [];
    public int FilesRun { get; init; }
    /// <summary>Full match count at the review limit, listed count for calculations.</summary>
    public int FilesMatched { get; init; }
    public int FilesWaiting { get; init; }
    public decimal RunSeconds { get; init; }
    public decimal TotalSeconds { get; init; }
    /// <summary>Of the project's 60-day missed-fault history, how many earlier red tests this limit would have run.</summary>
    public int EarlierRedCaught { get; init; }
}

/// <summary>AGT-5785: whether one of the four slider minutes would have run a later-red test.</summary>
internal sealed record ImpactedTestsRedTestLimit(int LimitMinutes, bool Found);

/// <summary>
/// AGT-5785: a test that later turned red, for the "the review finds/misses the fault" panel.
/// Null <see cref="MatchedFilePath"/> means the card's stored audit has no row naming this test's
/// class, so neither order nor limit outcome can be shown for it.
/// </summary>
internal sealed record ImpactedTestsRedTest
{
    public string IncidentId { get; init; } = "";
    public string TestName { get; init; } = "";
    public string? MatchedFilePath { get; init; }
    public int? MatchedFileOrder { get; init; }
    public decimal? MatchedFileEstimatedSeconds { get; init; }
    public IReadOnlyList<ImpactedTestsRedTestLimit> Limits { get; init; } = [];
}

/// <summary>AGT-5785: the single-card response of the Impacted tests tab.</summary>
internal sealed record ImpactedTestsCardAuditResponse
{
    public string CardKey { get; init; } = "";
    public string Title { get; init; } = "";
    public ImpactedTestsAuditMode Mode { get; init; } = ImpactedTestsAuditMode.NoMatch;
    public ImpactedTestSelectionAudit? Audit { get; init; }
    public IReadOnlyList<ImpactedTestsLimitOutcome> Limits { get; init; } = [];
    public int EarlierRedMatched { get; init; }
    /// <summary>Only tests attributed to this card and matched to its stored rows.</summary>
    public IReadOnlyList<ImpactedTestsRedTest> RedTests { get; init; } = [];
}
