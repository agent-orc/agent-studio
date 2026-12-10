using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

public sealed record CompletionContentDecision(bool Accepted, bool Overridden, string Message);

/// <summary>The same pure admission rule is used by manual and automatic moves.</summary>
public static class CompletionContentPolicy
{
    /// <summary>Legacy accepted cards without a bound current-brief pass need a human re-check.</summary>
    public static bool NeedsHistoricalReview(TaskCompletionClaim? claim, string? mode = null)
        => claim is null
           || !string.Equals(claim.ContentStatus, "pass", StringComparison.OrdinalIgnoreCase)
           || !Contract.ContentVerdictPolicy.IsContentAspect(claim.ContentAspect)
           || mode is not null && !string.Equals(claim.ContentAspect,
               Contract.ContentVerdictPolicy.RequiredAspect(TaskModes.IsConcept(mode)),
               StringComparison.OrdinalIgnoreCase)
           || string.IsNullOrWhiteSpace(claim.CurrentBriefVersion)
           || !string.Equals(claim.CurrentBriefVersion, claim.DeliveryBriefVersion,
               StringComparison.OrdinalIgnoreCase)
           || !string.Equals(claim.CurrentBriefVersion, claim.ReviewBriefVersion,
               StringComparison.OrdinalIgnoreCase);

    public static CompletionContentDecision Decide(CompletionContentFacts facts)
    {
        var gaps = new List<string>();
        var expectedAspect = Contract.ContentVerdictPolicy.RequiredAspect(TaskModes.IsConcept(facts.Mode));
        if (facts.AdmissionProblem is { } admissionProblem) gaps.Add(admissionProblem);
        if (!string.Equals(facts.RequiredAspect, expectedAspect, StringComparison.OrdinalIgnoreCase))
            gaps.Add($"content aspect must be {expectedAspect}, not {facts.RequiredAspect}");
        if (string.IsNullOrWhiteSpace(facts.DeliveryBriefVersion))
            gaps.Add("delivery brief version is missing");
        else if (!Same(facts.DeliveryBriefVersion, facts.CurrentBriefVersion))
            gaps.Add($"delivered against brief {Label(facts.DeliveryBriefVersion)}, current {Label(facts.CurrentBriefVersion)}");

        if (string.IsNullOrWhiteSpace(facts.ContentStatus))
            gaps.Add(facts.Settlement is { } settlement
                ? $"no content verdict ({facts.RequiredAspect}); {settlement.Describe()}"
                : $"no content verdict ({facts.RequiredAspect}); only {Aspects(facts.RanAspects)} ran");
        else if (!string.Equals(facts.ContentStatus, "pass", StringComparison.OrdinalIgnoreCase))
            gaps.Add($"{facts.RequiredAspect} verdict was {facts.ContentStatus}");

        if (string.IsNullOrWhiteSpace(facts.ReviewBriefVersion))
            gaps.Add("content verdict has no brief version");
        else if (!Same(facts.ReviewBriefVersion, facts.CurrentBriefVersion))
            gaps.Add($"content verdict was for brief {Label(facts.ReviewBriefVersion)}, current {Label(facts.CurrentBriefVersion)}");

        // AGT-3565: a research card delivers its report. A verdict, also a
        // pass, never stands in for it, and neither does an operator override.
        if (facts.MissingReport is { } report)
            gaps.Insert(0, $"the required report is missing ({report})");

        if (gaps.Count == 0) return new(true, false, "Content review passed for the current brief.");
        var message = "Completion refused: " + string.Join("; ", gaps) + ".";
        if (!string.IsNullOrWhiteSpace(facts.ContentStatus)
            && !string.Equals(facts.ContentStatus, "pass", StringComparison.OrdinalIgnoreCase))
        {
            var source = facts.ReviewAttemptId is { } attempt ? $"Review {attempt}" : "Local content review";
            source += facts.ReviewedAtUtc is { } at ? $" at {at:O}" : " (date not recorded)";
            var concern = string.IsNullOrWhiteSpace(facts.ContentSummary)
                ? "No concern text was recorded." : facts.ContentSummary.Trim();
            message += $" {source}. Concern: {concern}";
            if (!string.IsNullOrWhiteSpace(facts.Missing)) message += $" Missing: {facts.Missing.Trim()}";
            if (!string.IsNullOrWhiteSpace(facts.ReportRef)) message += $" Report: {facts.ReportRef}.";
        }
        if (facts.MissingReport is not null)
            return new(false, false, facts.OperatorOverride
                ? message + " An override cannot replace the missing report."
                : message);
        if (!facts.OperatorOverride) return new(false, false, message);
        if (!CompletionContractPolicy.IsUsableReason(facts.OverrideReason?.Trim()))
            return new(false, false, message + " An override needs a written reason of at least 8 characters.");
        return new(true, true, message + " Accepted with written operator override.");
    }

    private static bool Same(string left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string Label(string? version)
        => version ?? "unknown";

    private static string Aspects(IReadOnlyList<string> aspects)
        => aspects.Count == 0 ? "no aspects" : string.Join(", ", aspects);
}
