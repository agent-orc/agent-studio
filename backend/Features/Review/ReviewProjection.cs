using System.Globalization;

namespace AgentStudio.Review;

/// <summary>Plain facts parsed from one <c>code-review-grade-*.md</c> local attempt.</summary>
internal sealed record LocalReviewAttemptFacts(
    string AttemptId,
    string ReportRef,
    string? Commit,
    DateTime ObservedAt,
    string Verdict,
    string? Grade);

/// <summary>
/// Pure read-time merge of the local and remote review planes into one
/// <see cref="ReviewProjectionView"/> (AGT-2717). Reuses
/// <see cref="TaskScopedTestEvidenceReader.ReadRemoteReviewAttempts"/> for the
/// remote plane's build-tests reading rule instead of re-parsing the report.
/// </summary>
public static class ReviewProjectionReader
{
    public static ReviewProjectionView Read(
        TaskInfo task,
        IReadOnlyList<TimelineEvent> timeline,
        ParkedBlockerRecord? parkedBlocker)
    {
        var attempts = new List<ReviewAttempt>();
        attempts.AddRange(TaskScopedTestEvidenceReader.ReadRemoteReviewAttempts(task).Select(ToAttempt));
        attempts.AddRange(ReadLocalReviewAttempts(task).Select(ToAttempt));
        attempts = attempts
            .OrderByDescending(attempt => attempt.ReceivedAt ?? DateTime.MinValue)
            .ToList();

        var latest = attempts.FirstOrDefault();
        var blocking = latest?.Aspects
            .Where(aspect => !aspect.Aspect.Equals("build-tests", StringComparison.OrdinalIgnoreCase)
                              && TaskScopedTestEvidenceReader.IsBlocking(aspect.Status))
            .Select(aspect => new ReviewProjectionBlockingAspect
            {
                Aspect = aspect.Aspect,
                Reason = TrimSentence(aspect.Summary),
            })
            .ToList() ?? [];

        return new ReviewProjectionView
        {
            Attempts = attempts,
            Rounds = attempts.Count,
            LatestPlane = latest?.Plane == ReviewPlane.Remote ? "remote" : latest?.Plane == ReviewPlane.Local ? "local" : null,
            LatestOutcome = latest?.Outcome,
            LatestReceivedAt = latest?.ReceivedAt,
            BlockingAspects = blocking,
            Delivery = ResolveDelivery(timeline),
            DecisionRequired = ResolveDecisionRequired(timeline, parkedBlocker),
        };
    }

    private static ReviewAttempt ToAttempt(RemoteReviewAttemptFacts fact) => new()
    {
        Plane = ReviewPlane.Remote,
        AttemptId = fact.AttemptId,
        ReceivedAt = fact.ObservedAt,
        Outcome = fact.Outcome,
        FailureClassification = fact.FailureClassification,
        Summary = fact.Summary,
        Grade = null,
        BuildTestsResult = fact.BuildResult,
        BuildTestsReason = fact.BuildReason,
        FindingRechecks = fact.FindingRechecks,
        Aspects = fact.VerdictRows
            .Select(row => new ReviewAspectVerdict
            {
                Aspect = row.Aspect,
                Status = row.Status,
                Classification = row.Classification,
                Summary = row.Summary,
                Reviewer = string.IsNullOrEmpty(row.Reviewer) ? null : row.Reviewer,
            })
            .ToList(),
        SubjectSha = fact.Commit,
        ReportRef = fact.ReportRef,
        BaselineReused = !string.IsNullOrWhiteSpace(fact.BaselineReuse),
        BaselineReuse = fact.BaselineReuse,
        VerifyReused = !string.IsNullOrWhiteSpace(fact.VerifyReuse),
        VerifyReuse = fact.VerifyReuse,
        WorkerReleaseId = fact.WorkerReleaseId,
        DaemonReleaseId = fact.DaemonReleaseId,
        WorkerReleaseSuperseded = AgentStudio.TaskServer.Contracts.ReviewWorkerProvenancePolicy
            .SupersededNotice(fact.WorkerReleaseId, fact.DaemonReleaseId),
        WorkerReleaseStable = fact.WorkerReleaseStable,
    };

    private static ReviewAttempt ToAttempt(LocalReviewAttemptFacts fact) => new()
    {
        Plane = ReviewPlane.Local,
        AttemptId = fact.AttemptId,
        ReceivedAt = fact.ObservedAt,
        Outcome = fact.Verdict,
        Grade = fact.Grade,
        BuildTestsResult = "not-proven",
        BuildTestsReason = null,
        Aspects = [],
        SubjectSha = string.IsNullOrWhiteSpace(fact.Commit) ? null : fact.Commit,
        ReportRef = fact.ReportRef,
    };

    /// <summary>
    /// Every <c>code-review-grade-*.md</c> local attempt in the task folder.
    /// Uses the same generic <see cref="AgentStudio.Cli.FrontmatterParser"/>
    /// the <c>code-review/list</c> endpoint reads with, so this is a second
    /// read of the same primitive, not a second frontmatter grammar.
    /// </summary>
    private static IReadOnlyList<LocalReviewAttemptFacts> ReadLocalReviewAttempts(TaskInfo task)
    {
        if (string.IsNullOrWhiteSpace(task.FolderPath) || !Directory.Exists(task.FolderPath))
            return [];

        var facts = new List<LocalReviewAttemptFacts>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(
                         task.FolderPath,
                         "code-review-grade-*.md",
                         SearchOption.TopDirectoryOnly))
            {
                if (ParseLocalAttempt(path) is { } fact) facts.Add(fact);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "ReviewProjectionReader: folder enumeration failure reading code-review-grade attempts");
        }

        return facts.OrderByDescending(fact => fact.ObservedAt).ToList();
    }

    private static LocalReviewAttemptFacts? ParseLocalAttempt(string path)
    {
        // An oversized results/ file is treated like an unreadable one (AGT-2991).
        string? content;
        try { content = BoundedFileRead.ReadAllTextOrNull(path, BoundedFileRead.EvidenceTextBytes); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        if (content is null) return null;

        var frontmatter = AgentStudio.Cli.FrontmatterParser.Parse(content);
        if (!frontmatter.Ok) return null;
        var fields = frontmatter.Fields;

        var observedAt = DateTime.TryParse(
            fields.GetValueOrDefault("runAt"),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : File.GetLastWriteTimeUtc(path);

        return new LocalReviewAttemptFacts(
            AttemptId: Path.GetFileNameWithoutExtension(path),
            ReportRef: Path.GetFileName(path),
            Commit: fields.GetValueOrDefault("commit"),
            ObservedAt: observedAt,
            Verdict: fields.GetValueOrDefault("verdict") ?? "unknown",
            Grade: fields.GetValueOrDefault("grade"));
    }

    /// <summary>
    /// Honest delivery state from the integration timeline: the most recent of
    /// <c>integration_succeeded</c> / <c>integration_failed</c> /
    /// <c>integration_overridden</c> decides, so a later successful retry after
    /// a failed gate reads as integrated. Never attempted when none exist.
    /// </summary>
    private static ReviewDeliveryState ResolveDelivery(IReadOnlyList<TimelineEvent> timeline)
    {
        var latest = timeline
            .Where(evt => evt.Kind is TimelineEventKinds.IntegrationSucceeded
                or TimelineEventKinds.IntegrationFailed
                or TimelineEventKinds.IntegrationOverridden)
            .OrderByDescending(evt => evt.Ts)
            .FirstOrDefault();
        if (latest is null) return new ReviewDeliveryState { Status = ReviewDeliveryStates.NotAttempted };

        if (latest.Kind == TimelineEventKinds.IntegrationFailed)
        {
            var reason = latest.Details?.GetValueOrDefault("reason");
            reason = string.IsNullOrWhiteSpace(reason) ? latest.Summary : reason;
            return new ReviewDeliveryState
            {
                Status = ReviewDeliveryStates.GateFailed,
                Reason = string.IsNullOrWhiteSpace(reason) ? null : reason,
            };
        }

        return new ReviewDeliveryState { Status = ReviewDeliveryStates.Integrated };
    }

    /// <summary>
    /// Whether a human decision is outstanding: an operator-decision park wins
    /// (it is the most deliberate signal), then the newest unresolved
    /// escalation, then a lane move into Human Review.
    /// </summary>
    private static ReviewDecisionRequired ResolveDecisionRequired(
        IReadOnlyList<TimelineEvent> timeline,
        ParkedBlockerRecord? parkedBlocker)
    {
        if (parkedBlocker is not null)
        {
            // AGT-2816: the question outranks the reason. A park reason is often
            // the slug the run parked under, and "decision required:
            // choose-connector-vs-lan" is not something an operator can act on.
            var question = parkedBlocker.Decision?.Question;
            var reason = string.IsNullOrWhiteSpace(question) ? parkedBlocker.Reason : question;
            return new ReviewDecisionRequired
            {
                Required = true,
                Source = "parked-blocker",
                Reason = string.IsNullOrWhiteSpace(reason) ? null : reason,
            };
        }

        TimelineEvent? escalation = null;
        TimelineEvent? laneChange = null;
        var reviewEvents = timeline.Where(evt => evt.Kind is TimelineEventKinds.HumanReviewDecided
            or TimelineEventKinds.OperatorRequeued or TimelineEventKinds.OrchestratorEscalated
            or TimelineEventKinds.LaneChanged);
        foreach (var evt in reviewEvents.OrderBy(evt => evt.Ts))
        {
            if (evt.Kind is TimelineEventKinds.HumanReviewDecided or TimelineEventKinds.OperatorRequeued)
            {
                escalation = null;
                laneChange = null;
            }
            else if (evt.Kind == TimelineEventKinds.OrchestratorEscalated)
            {
                escalation = evt;
            }
            else if (evt.Kind == TimelineEventKinds.LaneChanged
                     && string.Equals(evt.Details?.GetValueOrDefault("to"), TaskStates.HumanReview, StringComparison.OrdinalIgnoreCase))
            {
                laneChange = evt;
            }
        }

        if (escalation is not null)
        {
            return new ReviewDecisionRequired
            {
                Required = true,
                Source = "escalation-event",
                Reason = string.IsNullOrWhiteSpace(escalation.Summary) ? null : escalation.Summary,
            };
        }

        if (laneChange is not null)
        {
            var reason = laneChange.Details?.GetValueOrDefault("reason");
            reason = string.IsNullOrWhiteSpace(reason) ? laneChange.Summary : reason;
            return new ReviewDecisionRequired
            {
                Required = true,
                Source = "lane-change",
                Reason = string.IsNullOrWhiteSpace(reason) ? null : reason,
            };
        }

        return new ReviewDecisionRequired { Required = false };
    }

    private static string TrimSentence(string value) => value.Trim().TrimEnd('.', ';', ':');
}
