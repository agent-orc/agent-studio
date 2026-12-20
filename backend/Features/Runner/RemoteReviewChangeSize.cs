using AgentStudio.Git;
using AgentStudio.Pipeline;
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
    /// <summary>Merge-base commit used for the measured diff.</summary>
    public string? BaseRef { get; init; }
    public string? ResultSha { get; init; }
    public required string Source { get; init; }
    public string? Reason { get; init; }
    public DateTime MeasuredAtUtc { get; init; }
    /// <summary>Measurements taken so far, the first included. Absent on older entries, read as one.</summary>
    public int Attempts { get; init; } = 1;
    /// <summary>
    /// AGT-4771: true when every changed path of the delivery is documentation
    /// by <see cref="DocsOnlyDeliveryPolicy"/>, false when one is not. Null
    /// when no path list was available and on entries written before it existed.
    /// </summary>
    public bool? DocsOnly { get; init; }

    /// <summary>Reasons that can change on a later try: Git failed or the repository was not resolvable yet.</summary>
    public const string GitFailedReason = "git-failed";
    public const string GitDiffUnavailableReason = "git-diff-unavailable";
    public const string RepositoryUnknownReason = "repository-unknown";
    /// <summary>Measurements after which a transient failure is kept as final.</summary>
    public const int MaxAttempts = 6;

    /// <summary>
    /// True when this record came from a failure that a later try can resolve
    /// and the backoff since <see cref="MeasuredAtUtc"/> has passed. The
    /// backoff doubles from five minutes, so six tries span about 2.5 hours.
    /// A measured diff, a result already in its target and an unknown base are final.
    /// </summary>
    public bool ShouldRemeasure(DateTime nowUtc)
    {
        if (Attempts >= MaxAttempts) return false;
        var transient = (Reason is GitFailedReason or GitDiffUnavailableReason or RepositoryUnknownReason)
                        && (Source is UnavailableSource or ReportPathsSource);
        if (!transient) return false;
        return nowUtc >= MeasuredAtUtc + TimeSpan.FromMinutes(5 * (1 << Math.Max(0, Attempts - 1)));
    }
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
            return Unavailable(review.Subject.ExpectedResultSha, RemoteReviewChangeSize.GitFailedReason, DateTime.UtcNow);
        }
    }

    /// <summary>
    /// Uses the reviewed merge base or derives it from the exact integration
    /// tip captured by the reviewer. A result already contained in that tip
    /// falls back to the runner's delivery path count.
    /// </summary>
    internal static RemoteReviewChangeSize Measure(GitService git, string? repositoryPath,
        Contract.ReviewReportRequest report, ReviewSubjectDto subject, DateTime now)
    {
        var result = subject.ExpectedResultSha;
        var mergeBase = ReviewSubjectStore.IsValidResultSha(report.Workspace.MergeBaseSha)
            ? report.Workspace.MergeBaseSha : null;
        var reviewedTip = report.Workspace.IntegrationTipSha;
        var hasReviewedTip = ReviewSubjectStore.IsValidResultSha(reviewedTip);
        var repositoryKnown = !string.IsNullOrWhiteSpace(repositoryPath);
        if (mergeBase is null && hasReviewedTip && repositoryKnown)
            mergeBase = git.GetMergeBase(repositoryPath!, reviewedTip!, result);

        var contained = string.Equals(mergeBase, result, StringComparison.OrdinalIgnoreCase);
        if (mergeBase is not null && !contained && repositoryKnown)
        {
            var paths = git.ChangedPathsAgainstMergeBase(repositoryPath!, mergeBase, result);
            var lines = paths is null ? null : git.ChangedLinesAgainstMergeBase(repositoryPath!, mergeBase, result);
            if (paths is not null && lines is not null)
                return new RemoteReviewChangeSize
                {
                    ChangedPathCount = paths.Count,
                    ChangedLineCount = lines,
                    BaseRef = mergeBase,
                    ResultSha = result,
                    Source = RemoteReviewChangeSize.GitMergeBaseSource,
                    MeasuredAtUtc = now,
                    DocsOnly = DocsOnlyDeliveryPolicy.IsDocsOnly(paths),
                };
        }
        var reason = contained ? "result-contained-in-target"
            : mergeBase is null && !hasReviewedTip ? "base-unknown"
            : !repositoryKnown ? RemoteReviewChangeSize.RepositoryUnknownReason
            : RemoteReviewChangeSize.GitDiffUnavailableReason;
        if (report.Workspace.DeliveryChangedPaths is { } delivered
            && (report.Workspace.OriginalDeliveryChangedPathCount ?? delivered.Count) > 0)
            return new RemoteReviewChangeSize
            {
                ChangedPathCount = report.Workspace.OriginalDeliveryChangedPathCount ?? delivered.Count,
                ResultSha = result,
                Source = RemoteReviewChangeSize.ReportPathsSource,
                Reason = reason,
                MeasuredAtUtc = now,
                DocsOnly = report.Workspace.PathsShortened ? null : DocsOnlyDeliveryPolicy.IsDocsOnly(delivered),
            };
        return Unavailable(result, reason, now);
    }

    /// <summary>
    /// AGT-4771: the docs-only class of a stored measurement. A record written
    /// before <see cref="RemoteReviewChangeSize.DocsOnly"/> existed keeps its
    /// merge base and result, so the same diff is read again with Git; the
    /// run-time recorder calls this off the request path. Null when the
    /// record holds no diff or Git cannot read it.
    /// </summary>
    public bool? ClassifyDocsOnly(TaskInfo task, RemoteReviewChangeSize size)
    {
        if (size.DocsOnly is { } known) return known;
        if (size.Source != RemoteReviewChangeSize.GitMergeBaseSource
            || !ReviewSubjectStore.IsValidResultSha(size.BaseRef) || !ReviewSubjectStore.IsValidResultSha(size.ResultSha)
            || _repositoryPath(task) is not { Length: > 0 } repository)
            return null;
        try
        {
            var paths = _git.ChangedPathsAgainstMergeBase(repository, size.BaseRef!, size.ResultSha!);
            return paths is null ? null : DocsOnlyDeliveryPolicy.IsDocsOnly(paths);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException
                                       or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(ex, "remote-review-docs-only-classify-failed result={ResultSha}", size.ResultSha);
            return null;
        }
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
