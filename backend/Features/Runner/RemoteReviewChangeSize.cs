using AgentStudio.Git;
using AgentStudio.Registry;
using AgentStudio.Shared;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>
/// Size of the delivery a settled review judged (AGT-4660). The runner's
/// <c>report.workspace.changedPaths</c> is diagnosis scope: it is filled when a
/// semantic aspect blocks and is usually empty when the review passes. This
/// record is measured by the server for every settled review, whatever its
/// outcome, so cost per finished card can be compared by change size.
/// </summary>
public sealed record RemoteReviewChangeSize
{
    /// <summary>Counted with <c>git diff base...result</c> in the project repository.</summary>
    public const string GitMergeBaseSource = "git-merge-base";
    /// <summary>Only the path count is known, taken from the runner's delivery paths.</summary>
    public const string ReportPathsSource = "report-paths";
    /// <summary>No measurement was possible; <see cref="Reason"/> says why.</summary>
    public const string UnavailableSource = "unavailable";

    /// <summary>Changed files of the delivery. Null when <see cref="Source"/> is <see cref="UnavailableSource"/>.</summary>
    public int? ChangedPathCount { get; init; }
    /// <summary>Added plus deleted text lines. Null unless measured with Git.</summary>
    public int? ChangedLineCount { get; init; }
    /// <summary>Base revision of the measured diff: the reviewed merge base or the integration ref.</summary>
    public string? BaseRef { get; init; }
    public string? ResultSha { get; init; }
    public required string Source { get; init; }
    public string? Reason { get; init; }
    public DateTime MeasuredAtUtc { get; init; }
}

/// <summary>Measures <see cref="RemoteReviewChangeSize"/> against the project repository on the server.</summary>
public sealed class RemoteReviewChangeSizeMeter
{
    private readonly GitService _git;
    private readonly Func<TaskInfo, string?> _repositoryPath;
    private readonly ILogger<RemoteReviewChangeSizeMeter> _logger;

    public RemoteReviewChangeSizeMeter(GitService git, ProjectRegistry projects, ILogger<RemoteReviewChangeSizeMeter> logger)
        : this(git, task => (projects.FindByStorageLocation(task.WatchPath)
                             ?? projects.FindByIdOrDisplayName(task.ProjectName))?.RepositoryPath, logger)
    {
    }

    internal RemoteReviewChangeSizeMeter(GitService git, Func<TaskInfo, string?> repositoryPath,
        ILogger<RemoteReviewChangeSizeMeter> logger)
    {
        _git = git;
        _repositoryPath = repositoryPath;
        _logger = logger;
    }

    public RemoteReviewChangeSize Measure(TaskInfo task, Contract.ReviewReportRequest report, ReviewAttemptDto review)
    {
        try
        {
            return Measure(_git, _repositoryPath(task), report, review.Subject, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException
                                       or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(ex, "remote-review-change-size-failed attempt={AttemptId}", review.AttemptId);
            return Unavailable(review.Subject.ExpectedResultSha, "git-failed", DateTime.UtcNow);
        }
    }

    /// <summary>
    /// The reviewed merge base is the base when the report names one that
    /// differs from the result. Otherwise the integration ref of the frozen
    /// plan is used with merge-base semantics. A result already contained in
    /// its target has an empty merge-base diff, so only the runner's delivery
    /// path count is kept for it.
    /// </summary>
    internal static RemoteReviewChangeSize Measure(GitService git, string? repositoryPath,
        Contract.ReviewReportRequest report, ReviewSubjectDto subject, DateTime now)
    {
        var result = subject.ExpectedResultSha;
        var mergeBase = report.Workspace.MergeBaseSha;
        var contained = mergeBase is not null && string.Equals(mergeBase, result, StringComparison.OrdinalIgnoreCase);
        var baseRef = contained ? null
            : !string.IsNullOrWhiteSpace(mergeBase) ? mergeBase
            : subject.Plan?.IntegrationRef;
        if (baseRef is not null && !string.IsNullOrWhiteSpace(repositoryPath))
        {
            var paths = git.ChangedPathsAgainstMergeBase(repositoryPath, baseRef, result);
            var lines = paths is null ? null : git.ChangedLinesAgainstMergeBase(repositoryPath, baseRef, result);
            if (paths is not null && lines is not null)
                return new RemoteReviewChangeSize
                {
                    ChangedPathCount = paths.Count,
                    ChangedLineCount = lines,
                    BaseRef = baseRef,
                    ResultSha = result,
                    Source = RemoteReviewChangeSize.GitMergeBaseSource,
                    MeasuredAtUtc = now,
                };
        }
        if (report.Workspace.DeliveryChangedPaths is { Count: > 0 } delivered)
            return new RemoteReviewChangeSize
            {
                ChangedPathCount = delivered.Count,
                ResultSha = result,
                Source = RemoteReviewChangeSize.ReportPathsSource,
                Reason = contained ? "result-contained-in-target" : "git-diff-unavailable",
                MeasuredAtUtc = now,
            };
        return Unavailable(result,
            string.IsNullOrWhiteSpace(repositoryPath) ? "repository-unknown"
            : baseRef is null ? (contained ? "result-contained-in-target" : "base-unknown")
            : "git-diff-unavailable",
            now);
    }

    private static RemoteReviewChangeSize Unavailable(string resultSha, string reason, DateTime now)
        => new()
        {
            ResultSha = resultSha,
            Source = RemoteReviewChangeSize.UnavailableSource,
            Reason = reason,
            MeasuredAtUtc = now,
        };
}
