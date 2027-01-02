using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// Reads the brief and the delivered files that <see cref="ReviewContentClaimPolicy"/>
/// compares when a review block claims missing or different content.
/// </summary>
internal static class ReviewContentClaimCheck
{
    /// <summary>Settles the content claims of a Remote Review report against the reviewed commit.</summary>
    public static ReviewReportRequest Apply(ReviewReportRequest request, TaskInfo task, string resultSha,
        string? resultRef, GitService git, ILogger logger, CancellationToken ct)
    {
        if (!request.Verdicts.Any(ReviewContentClaimPolicy.ClaimsContent)) return request;
        return ReviewContentClaimPolicy.CheckReport(request, Brief(task.FolderPath), (aspect, path) =>
        {
            var repository = git.ResolveRepoRoot(task);
            var problem = repository is null ? "the project has no repository on this server"
                : EnsureDelivery(git, repository, resultRef, resultSha, ct);
            var file = problem is null ? ReadFile(repository!, resultSha, path) : new ReviewContentFile(null, problem);
            if (file.Problem is null) return file;
            logger.LogWarning("Review content claim could not read {Path} at {ResultSha}: {Error}", path, resultSha, file.Problem);
            var attached = ReviewContentClaimPolicy.AttachedFile(request, aspect);
            return attached.Problem is null ? attached : file;
        });
    }

    /// <summary>
    /// Settles one verdict of the local aspect review. A report under <c>results/</c> is not
    /// in a commit and answers its brief in its own words, so its verdict is not checked.
    /// </summary>
    public static ReviewVerdictDto Apply(ReviewVerdictDto verdict, AspectRunInputs inputs)
        => !inputs.IsReportReview && ReviewContentClaimPolicy.ClaimsContent(verdict)
            ? ReviewContentClaimPolicy.Check(verdict, Brief(inputs.JobFolderPath) ?? inputs.TaskBody, path =>
                inputs.RepositoryPath is { } repository && inputs.ReviewedResultSha is { } sha
                    ? ReadFile(repository, sha, path)
                    : new ReviewContentFile(null, "the reviewed commit is unknown"))
            : verdict;

    /// <summary>Makes the reviewed commit available in the project repository. Returns the reason when it is not.</summary>
    public static string? EnsureDelivery(
        GitService git, string repository, string? resultRef, string resultSha, CancellationToken ct)
    {
        if (git.HasCommitObject(repository, resultSha)) return null;
        if (resultRef is null) return "the reviewed commit is not in the project repository";
        var branch = resultRef.StartsWith("refs/heads/", StringComparison.Ordinal) ? resultRef[11..] : resultRef;
        return git.FetchFencedDeliveryForInspection(repository, branch, resultSha, ct);
    }

    internal static ReviewContentFile ReadFile(string repository, string sha, string path)
    {
        var read = GitService.ReadTextFilesAtRevision(repository, sha, [path]);
        return read.Failure is { } failure ? new(null, failure) : new(read.Files[path]);
    }

    internal static string? Brief(string folder)
    {
        try
        {
            return ReviewFindingRoundPrompt.WithoutAppendedFindings(File.ReadAllText(Path.Combine(folder, "prompt.md")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "ReviewContentClaimCheck: the brief is unreadable, so no item is ignored");
            return null;
        }
    }
}
