namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// AGT-4691: the one definition of a content verdict. The completion content
/// gate refuses acceptance without a verdict for the content aspect; remote
/// review settlement uses the same definition so a review whose plan ran the
/// content aspect without a verdict never settles Pass and reaches integration
/// or Human Review in a state the gate refuses.
/// </summary>
public static class ContentVerdictPolicy
{
    public const string RequirementFit = "requirement-fit";
    public const string ConceptFit = "concept-fit";

    /// <summary>Settlement classification of a review that planned a content aspect and returned no verdict for it.</summary>
    public const string MissingClassification = "ContentVerdictMissing";

    /// <summary>True for the aspects whose verdict the completion gate accepts as a content verdict.</summary>
    public static bool IsContentAspect(string? aspect)
        => string.Equals(aspect, RequirementFit, StringComparison.OrdinalIgnoreCase)
           || string.Equals(aspect, ConceptFit, StringComparison.OrdinalIgnoreCase);

    /// <summary>The content aspect the completion gate requires for a card of this kind.</summary>
    public static string RequiredAspect(bool concept) => concept ? ConceptFit : RequirementFit;

    /// <summary>
    /// The first content aspect the frozen plan runs as a command, that has no
    /// recorded skip reason, and for which the report carries no verdict. A
    /// content verdict carried over from an earlier attempt removes the command
    /// from the plan, so it is not required again here.
    /// </summary>
    public static string? MissingPlannedVerdict(ReviewPlanDto? plan, IReadOnlyList<ReviewVerdictDto> verdicts)
        => plan?.Commands
            .Select(command => command.Aspect)
            .Where(IsContentAspect)
            .FirstOrDefault(aspect =>
                plan.SkippedAspects?.Any(item => string.Equals(item.Aspect, aspect, StringComparison.OrdinalIgnoreCase)) != true
                && !verdicts.Any(verdict => string.Equals(verdict.Aspect, aspect, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// A passing report without a planned content verdict settles as retryable
    /// review infrastructure. The aspect is re-run by the review retry, never by
    /// another coding round. Every other outcome is returned unchanged.
    /// </summary>
    public static ReviewReportRequest RequirePlannedVerdict(ReviewReportRequest report, ReviewPlanDto? plan)
    {
        if (report.Outcome is not (ReviewOutcomeKinds.Pass or ReviewOutcomeKinds.IntegrationBranchDefect)) return report;
        if (MissingPlannedVerdict(plan, report.Verdicts) is not { } aspect) return report;
        return report with
        {
            Outcome = ReviewOutcomeKinds.ReviewInfra,
            FailureClassification = MissingClassification,
            Summary = MissingSummary(aspect, report.Verdicts),
        };
    }

    public static string MissingSummary(string aspect, IReadOnlyList<ReviewVerdictDto> verdicts)
    {
        var ran = verdicts.Select(verdict => verdict.Aspect).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return $"The planned {aspect} aspect returned no verdict (verdicts only for "
               + (ran.Length == 0 ? "no aspects" : string.Join(", ", ran))
               + "); completion has no content verdict. Retry the review to re-run "
               + aspect + "; no coding round is needed.";
    }
}
