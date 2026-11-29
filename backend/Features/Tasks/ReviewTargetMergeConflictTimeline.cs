using System.Text.RegularExpressions;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

internal static partial class ReviewTargetMergeConflictTimeline
{
    // Older workers put the target SHA in the BaselineUnavailable diagnosis's base field.
    [GeneratedRegex(@"\[review-diagnosis base=([a-fA-F0-9]{40}|[a-fA-F0-9]{64});")]
    private static partial Regex LegacyTarget();

    [GeneratedRegex(@"^CONFLICT \([^\r\n]+?\): Merge conflict in ([^\r\n]+)", RegexOptions.Multiline)]
    private static partial Regex LegacyFiles();

    internal static Dictionary<string, TimelineEvent> Read(string folder, IEnumerable<TimelineEvent> ledger)
    {
        var conflicts = new Dictionary<string, TimelineEvent>(StringComparer.Ordinal);
        foreach (var claim in ledger.Where(entry => entry.Kind == TimelineEventKinds.ReviewAttemptClaimed))
        {
            if (claim.RunId is not { } id || !id.StartsWith("review_", StringComparison.Ordinal)
                || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') || conflicts.ContainsKey(id)) continue;
            var entry = RemoteReviewSettlementJournal.Read(folder, id).Entry;
            if (entry is null || Conflict(entry.Report) is not { } conflict) continue;
            conflicts[id] = new TimelineEvent
            {
                Ts = entry.ReceivedAtUtc,
                Kind = TimelineEventKinds.ReviewTargetMergeConflict,
                Actor = TimelineActors.System,
                RunId = id,
                Summary = entry.Report.Outcome == ReviewOutcomeKinds.DeliveryMergeConflict
                    ? entry.Report.Summary ?? conflict.Summary() : conflict.Summary(),
                Details = new()
                {
                    ["integrationTipSha"] = conflict.IntegrationTipSha,
                    ["conflictedFiles"] = string.Join(", ", conflict.Files),
                },
            };
        }
        return conflicts;
    }

    private static ReviewTargetMergeConflictDto? Conflict(ReviewReportRequest report)
    {
        if (report.Outcome == ReviewOutcomeKinds.DeliveryMergeConflict) return report.TargetMergeConflict;
        if (report is not { Outcome: ReviewOutcomeKinds.ReviewInfra, FailureClassification: "BaselineUnavailable",
                Summary: { } summary }
            || !summary.StartsWith("Target merge could not be measured: ", StringComparison.Ordinal)) return null;
        var target = LegacyTarget().Match(summary);
        var files = LegacyFiles().Matches(summary).Select(match => match.Groups[1].Value).Distinct().ToArray();
        return target.Success && files.Length > 0 ? new(target.Groups[1].Value, files) : null;
    }
}
