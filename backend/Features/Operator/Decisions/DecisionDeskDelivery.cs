using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

internal static class DecisionDeskDelivery
{
    public static DeskEvidence<IReadOnlyList<DeskResult>> Results(TaskInfo card, Func<string, string> taskUrl,
        HttpContext context)
    {
        var root = TaskPaths.ResultsDir(card.FolderPath);
        var results = DecisionDeskBrief.ReadOptional<IReadOnlyList<DeskResult>>(() => TaskPaths.ResultArtifacts(card.FolderPath, skipLinks: true)
            .Where(path => FilesystemPathBoundary.IsRegularFileUnder(card.FolderPath, path))
            .Select(path => new FileInfo(path))
            .Select(file =>
            {
                var relative = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
                return new DeskResult(relative, file.Length,
                    new OperatorEvidenceLink(relative, taskUrl("results/" + EncodePath(relative))));
            })
            .Where(file => !ContributorAccessPolicy.IsProductSession(context)
                || ContributorAccessPolicy.AllowsResultFile(file.Path))
            .OrderBy(file => file.Path, StringComparer.Ordinal).ToArray());
        return results is null ? DeskEvidence<IReadOnlyList<DeskResult>>.Unavailable()
            : DeskEvidence<IReadOnlyList<DeskResult>>.Known(results);
    }

    /// <summary>
    /// The brief view lists few files. Reports and then pictures come first, so
    /// a long list of logs does not hide them.
    /// </summary>
    public static DeskEvidence<IReadOnlyList<DeskResult>> PicturesFirst(DeskEvidence<IReadOnlyList<DeskResult>> results)
        => results.Value is { } files ? results with { Value = files.OrderBy(file => Path.GetExtension(file.Path).ToLowerInvariant() switch
        {
            ".html" or ".pdf" => 0,
            _ => IsPicture(file.Path) ? 1 : 2,
        }).ToArray() } : results;

    public static bool IsPicture(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif";

    public static bool HasConcern(ReviewAttempt? attempt)
        => attempt is null || attempt.Aspects.Any(aspect =>
            AgentStudio.TestRuns.TaskScopedTestEvidenceReader.IsBlocking(aspect.Status));

    public static IReadOnlyList<TaskCommitInfo> CommitRecords(TaskInfo card)
        => card.Commits.Count > 0 ? card.Commits : card.Commit is { } commit ? [commit] : [];

    /// <summary>
    /// The listed commits. Their file names share one limit across the answer;
    /// each commit's file route serves its complete list.
    /// </summary>
    public static DeskEvidence<IReadOnlyList<DeskCommit>> Commits(IReadOnlyList<TaskCommitInfo> commits,
        bool integrationRequired, Func<string, string> taskUrl, int limit, int fileNames,
        Func<IReadOnlyList<string>, IReadOnlyDictionary<string, string>> authors)
    {
        if (commits.Count == 0 && !integrationRequired) return DeskEvidence<IReadOnlyList<DeskCommit>>.Inapplicable();
        var listed = DecisionDeskLimits.First(commits, limit);
        var names = authors(listed.Select(commit => commit.Sha).ToArray());
        var left = fileNames;
        var rows = new List<DeskCommit>(listed.Count);
        foreach (var commit in listed)
        {
            var shown = Math.Min(left, commit.Files.Count);
            left -= shown;
            rows.Add(new DeskCommit(shown == commit.Files.Count ? commit : commit with { Files = commit.Files.GetRange(0, shown) },
                new OperatorEvidenceLink("Commit files", taskUrl("commits/" + Uri.EscapeDataString(commit.Sha) + "/files")),
                Math.Max(commit.FilesChanged, commit.Files.Count), names.GetValueOrDefault(commit.Sha)));
        }
        return DeskEvidence<IReadOnlyList<DeskCommit>>.Known(rows);
    }

    public static DeskEvidence<ReviewAttempt> CurrentReview(TaskInfo card, ReviewProjectionView projection,
        CompletionContentFacts? content, string? resultSha, string? currentAttemptId)
    {
        if (content is { ReportRef: { } reportRef } && reportRef == $"aspect-{content.RequiredAspect}.json")
            return CurrentLocalReview(card, projection, content, resultSha, reportRef);

        // An explicit attempt owns the verdict even when an older attempt has a
        // readable report for the same commit.
        if (currentAttemptId is not null)
        {
            var projected = projection.Attempts.FirstOrDefault(attempt =>
                attempt.Plane == ReviewPlane.Remote && attempt.AttemptId == currentAttemptId);
            var journal = RemoteReviewSettlementJournal.Read(card.FolderPath, currentAttemptId);
            if (journal.Status == RemoteReviewSettlementReadStatus.Ready && journal.Entry is { } entry)
            {
                var report = entry.Report;
                var attempt = projected ?? new ReviewAttempt
                {
                    Plane = ReviewPlane.Remote, AttemptId = currentAttemptId,
                    ReportRef = RemoteReviewReportEvidence.EvidenceFileName(currentAttemptId),
                    BuildTestsResult = "not-proven",
                    SubjectSha = report.Workspace.ExpectedResultSha,
                    ReceivedAt = entry.ReceivedAtUtc,
                };
                return DeskEvidence<ReviewAttempt>.Known(attempt with
                {
                    Outcome = report.Outcome,
                    Aspects = [.. report.Verdicts.Select(verdict => new ReviewAspectVerdict
                    {
                        Aspect = verdict.Aspect, Status = verdict.Status,
                        Classification = verdict.Classification ?? "", Summary = verdict.Summary,
                    }),
                    .. (report.SkippedAspects ?? []).Select(aspect => new ReviewAspectVerdict
                    {
                        Aspect = aspect.Aspect, Status = "skipped", Summary = aspect.Reason,
                    })],
                });
            }
            return projected is null ? DeskEvidence<ReviewAttempt>.Unavailable(journal.Reason
                ?? $"Review {currentAttemptId} has no readable report.") : DeskEvidence<ReviewAttempt>.Known(projected);
        }

        var matching = resultSha is null ? null : projection.Attempts.FirstOrDefault(attempt =>
            string.Equals(attempt.SubjectSha, resultSha, StringComparison.OrdinalIgnoreCase));
        return matching is null ? DeskEvidence<ReviewAttempt>.Unavailable("No readable review is bound to this delivery.")
            : DeskEvidence<ReviewAttempt>.Known(matching);
    }

    private static DeskEvidence<ReviewAttempt> CurrentLocalReview(TaskInfo card, ReviewProjectionView projection,
        CompletionContentFacts content, string? resultSha, string reportRef)
    {
        // A delivery SHA identifies the reviewed tree. The content evidence
        // identifies the review plane, even if another plane reviewed that tree.
        var grade = projection.Attempts.FirstOrDefault(attempt => attempt.Plane == ReviewPlane.Local
            && (content.ReviewAttemptId is { } id ? attempt.AttemptId == id
                : resultSha is not null && string.Equals(attempt.SubjectSha, resultSha, StringComparison.OrdinalIgnoreCase)));
        if (content.ContentStatus is not { } status)
            return grade is null ? DeskEvidence<ReviewAttempt>.Unavailable(content.AdmissionProblem
                ?? "No readable local verdict is bound to this delivery.") : DeskEvidence<ReviewAttempt>.Known(grade);

        var required = new ReviewAspectVerdict
        {
            Aspect = content.RequiredAspect, Status = status, Summary = content.ContentSummary ?? "",
        };
        return DeskEvidence<ReviewAttempt>.Known((grade ?? new ReviewAttempt
        {
            Plane = ReviewPlane.Local, AttemptId = content.ReviewAttemptId ?? content.RunAttemptId ?? reportRef,
            ReceivedAt = content.ReviewedAtUtc, ReportRef = reportRef, BuildTestsResult = "not-proven",
        }) with { Aspects = LocalAspects(card, content, required) });
    }

    private static IReadOnlyList<ReviewAspectVerdict> LocalAspects(TaskInfo card, CompletionContentFacts content,
        ReviewAspectVerdict required)
    {
        var aspects = new List<ReviewAspectVerdict> { required };
        foreach (var name in content.RanAspects.Where(name => name != required.Aspect))
        {
            // The local context binds the content verdict. Additional local
            // artifacts carry their own timestamps and can outlive that review.
            var path = Path.Combine(card.FolderPath, $"aspect-{name}.json");
            var source = DecisionDeskBrief.ReadOptional(() => AspectVerdictParsing.TryParseJson(
                BoundedFileRead.ReadAllTextOrNull(path, BoundedFileRead.EvidenceTextBytes)));
            if (source?.Aspect != name || source.CreatedAt == default || content.ReviewedAtUtc is not { } at
                || source.CreatedAt < at || string.IsNullOrWhiteSpace(source.Status)) continue;
            aspects.Add(new() { Aspect = name, Status = source.Status,
                Classification = source.ReviewClassification ?? "", Summary = source.Summary ?? "" });
        }
        return aspects;
    }

    public static OperatorEvidenceLink? ReportLink(string? reportRef, Func<string, string> taskUrl)
    {
        if (string.IsNullOrWhiteSpace(reportRef)) return null;
        var path = reportRef.Replace('\\', '/');
        if (path.Split('/').Any(part => part is "" or "." or "..")) return null;
        var route = path.StartsWith("results/", StringComparison.OrdinalIgnoreCase) ? "" : "files/";
        return new(path, taskUrl(route + EncodePath(path)));
    }

    private static string EncodePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
}
