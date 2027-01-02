using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TestRuns;

public sealed record CheckStage(string Name, long? DurationMs);
public sealed record CheckSuite(string Suite, string Status, int Total, int Passed, int Failed, int Skipped, double? MeasuredMs = null);
public sealed record FullCheck(string RunId, string? Commit, string Trigger, DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc, bool Finished, IReadOnlyList<CheckStage> Stages);
internal sealed record CheckSummary(FullCheck Check, IReadOnlyList<CheckSuite> Suites, int RedCount);

public sealed record FullCheckListResponse(FullCheck Check, int SuiteCount, int Total, int RedCount, int MissingSuites = 0);
public sealed record CheckFailureResponse(long TestId, string Suite, string ClassName, string Name, double? DurationMs, string? Message);
public sealed record TestObservationResponse(string RunId, DateTimeOffset FinishedAtUtc, string Outcome, double? DurationMs, string? Message);
public sealed record TestStatisticsResponse(long TestId, string Suite, string ClassName, string Name, double TotalMs,
    double? TypicalMs, int RedCount);
public sealed record TestStatisticsPageResponse(IReadOnlyList<TestStatisticsResponse> Items, int Total, int Page,
    int PageSize, DateTimeOffset TimingFromUtc, DateTimeOffset TimingToUtc);
public sealed record TestPageResponse<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);
public sealed record CheckDetailResponse(FullCheck Check, TestPageResponse<CheckSuite> Suites,
    TestPageResponse<CheckFailureResponse> RedTests, int StageCount, int StagePage);

public sealed record PublishReleaseSuiteRequest(string Project, string CommitSha, string CommandDigest,
    string Status, DateTimeOffset FinishedAtUtc, PromotionCheckRequest? Check = null)
{
    internal ReleaseSuiteVerdict Verdict() => new(Project, CommitSha, CommandDigest, Status, FinishedAtUtc);
}

public sealed record PromotionCheckRequest(string RunId, DateTimeOffset StartedAtUtc, bool Finished, IReadOnlyList<PromotionStageRequest> Stages);
public sealed record PromotionStageRequest(string Name, long DurationMs, string? Suite, byte[]? Report);

public sealed record UpdateFindingRequest(string Action, string? Cause = null);

public sealed record UpdateFindingResponse(string? TakenBy, string? Cause, string? Card);
public sealed record FindingResponse(long TestId, string Suite, string ClassName, string Name, string? Message,
    int RedCount, string RunId, DateTimeOffset LastRed, IReadOnlyList<string> Recent, string? TakenBy,
    string? Cause, string Test, string? Card, string? CardTitle, DateTimeOffset? MutedUntil, string Judgment, bool Open);
public sealed record FindingsResponse(IReadOnlyList<FindingResponse> Items, IReadOnlyList<string> Suites,
    bool CanWrite, bool CanMute);
public sealed record CheckCardResponse(string Key, string Title);
