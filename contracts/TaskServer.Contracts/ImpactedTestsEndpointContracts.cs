namespace AgentStudio.TaskServer.Contracts;

/// <summary>AGT-5785: one card in the "last 30 cards with a reviewed .NET change" list.</summary>
public sealed record ImpactedTestsCardSummaryDto(string CardKey, string Title, DateTimeOffset ReviewedAt);

public sealed record ImpactedTestsCardListDto(IReadOnlyList<ImpactedTestsCardSummaryDto> Cards);

/// <summary>
/// AGT-5785: how a card's <see cref="ImpactedTestsCardAuditDto.Audit"/> was recovered.
/// <see cref="Structured"/> is a review's own <see cref="ImpactedTestSelectionAudit"/>.
/// <see cref="Legacy"/> is a degraded reconstruction from a pre-AGT-5785 review's free-text
/// reasons (path and estimated seconds only; the frontend shows the "pre-AGT-5785 review" note).
/// <see cref="NoMatch"/> is a real .NET change whose review matched no test file.
/// </summary>
public enum ImpactedTestsAuditMode { Structured, Legacy, NoMatch }

/// <summary>
/// AGT-5785: what the review's stored files would select at one of the four slider minutes,
/// recomputed by replaying <c>AgentStudio.Gates.DotNetReviewCut.Selected</c> against the same
/// stored rows — never by replanning or touching git.
/// </summary>
public sealed record ImpactedTestsLimitOutcomeDto
{
    public int LimitMinutes { get; init; }
    /// <summary>This is the limit the real review used.</summary>
    public bool IsReviewLimit { get; init; }
    public int FilesRun { get; init; }
    /// <summary>The true total of files that matched the change, constant across every limit.</summary>
    public int FilesMatched { get; init; }
    public int FilesWaiting { get; init; }
    public decimal RunSeconds { get; init; }
    public decimal TotalSeconds { get; init; }
    /// <summary>Of this card's 60-day missed-fault history, how many earlier red tests this limit would have run.</summary>
    public int EarlierRedCaught { get; init; }
}

/// <summary>AGT-5785: whether one of the four slider minutes would have run a later-red test.</summary>
public sealed record ImpactedTestsRedTestLimitDto(int LimitMinutes, bool Found);

/// <summary>
/// AGT-5785: a test that later turned red, for the "the review finds/misses the fault" panel.
/// Null <see cref="MatchedFilePath"/> means the card's stored audit has no row naming this test's
/// class, so neither order nor limit outcome can be shown for it.
/// </summary>
public sealed record ImpactedTestsRedTestDto
{
    public string TestName { get; init; } = "";
    public string? MatchedFilePath { get; init; }
    public int? MatchedFileOrder { get; init; }
    public decimal? MatchedFileEstimatedSeconds { get; init; }
    public IReadOnlyList<ImpactedTestsRedTestLimitDto> Limits { get; init; } = [];
}

/// <summary>AGT-5785: the single-card response of the Impacted tests tab.</summary>
public sealed record ImpactedTestsCardAuditDto
{
    public string CardKey { get; init; } = "";
    public string Title { get; init; } = "";
    public ImpactedTestsAuditMode Mode { get; init; } = ImpactedTestsAuditMode.NoMatch;
    public ImpactedTestSelectionAudit? Audit { get; init; }
    public IReadOnlyList<ImpactedTestsLimitOutcomeDto> Limits { get; init; } = [];
    public IReadOnlyList<ImpactedTestsRedTestDto> RedTests { get; init; } = [];
}
