using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

public sealed partial class RemoteReviewWorkspace
{
    private static ReviewVerdictDto ParseVerdict(ReviewCommandDto command, ProcessResult result)
        // AGT-3016: command steps are judged by exit status; verdict markers
        // come only from aspect replies. A test log can quote a literal
        // [[ASPECT_VERDICT: ...]] sentinel, so command output never reaches
        // the marker parser.
        => ReviewCommandKinds.IsAgent(command.ExecutionKind)
            ? ParseAspectReplyVerdict(command, result)
            : ReviewCommandVerdictPolicy.FromExitCode(command.Aspect, command.StepId, result.ExitCode);

    private static ReviewVerdictDto ParseAspectReplyVerdict(ReviewCommandDto command, ProcessResult result)
    {
        var marker = AspectVerdictMarkerParser.ParseLast(result.StdOut);
        if (marker is not null && AspectVerdictMarkerParser.NormalizeStatusToken(marker.Status) is { } status)
        {
            var summary = marker.Summary;
            if (string.IsNullOrWhiteSpace(summary)
                && !(CodeQualityReviewPolicy.IsCodeQuality(command.Aspect)
                    && CodeQualityReviewPolicy.UsesProtocol(command.Prompt)))
                summary = $"Remote aspect '{command.Aspect}' returned {status}.";
            if (!string.IsNullOrWhiteSpace(marker.Detail))
                summary += $" Detail: {marker.Detail}";
            return ReviewConditionPolicy.ReadReply(ReviewFindingIdentity.ReadReply(new ReviewVerdictDto(
                command.Aspect,
                status,
                AspectVerdictMarkerParser.ClassificationWithMalformed(
                    marker,
                    ReviewCommandVerdictPolicy.AspectMarkerClassification),
                summary,
                marker.EvidenceChecked,
                marker.Missing)
            {
                UsesDossierCheckout = string.Equals(command.Aspect, "concept-fit", StringComparison.OrdinalIgnoreCase),
                PreviousEvidenceChecked = marker.PreviousEvidenceChecked,
                PreviousRecheck = marker.PreviousRecheck,
                Expected = marker.Expected,
                ExpectedIn = marker.ExpectedIn,
            }, result.StdOut), result.StdOut, command.Prompt);
        }
        if (marker is null && !result.Success)
            return ReviewCommandVerdictPolicy.FromExitCode(command.Aspect, command.StepId, result.ExitCode);

        var parseFailure = marker is null
            ? "produced no parseable aspect verdict."
            : $"produced an unparseable aspect verdict with status '{marker.Status}'.";
        return new ReviewVerdictDto(
            command.Aspect,
            "concerns",
            ReviewCommandVerdictPolicy.UnparseableClassification,
            $"Review command '{command.StepId}' {parseFailure}",
            $"command:{command.StepId}",
            "none");
    }
}
