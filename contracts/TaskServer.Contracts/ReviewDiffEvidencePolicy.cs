using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>A semantic reviewer block needs a citation to material changed by this delivery.</summary>
public static class ReviewDiffEvidencePolicy
{
    public const string ConcernClassification = "review-concern-no-diff-evidence";
    private const string PathStart = @"(?<![\w./\\-])";
    private const string PathEnd = @"(?![\w./\\-])";
    private const string Location =
        @"(?::[1-9][0-9]*(?:-[1-9][0-9]*)?|#L[1-9][0-9]*(?:-L[1-9][0-9]*)?|\s+@@ -[0-9]+(?:,[0-9]+)? \+[0-9]+(?:,[0-9]+)? @@)(?![\w:-])";

    public static ReviewVerdictDto Normalize(
        ReviewVerdictDto verdict, IReadOnlyList<string> changedPaths)
    {
        if (!ReviewGradingPolicy.IsBlockingToken(verdict.Status))
            return verdict.Classification == ReviewVerdictCitationPolicy.BlockWithoutCitation
                ? verdict with
                {
                    Diagnosis = new DeliveryFailureDiagnosisResult(
                        DeliveryFailureDiagnosis.Concern, 1,
                        ["reviewer block lacked a complete review-material citation"]),
                }
                : verdict;
        if (verdict.CitedPriorFinding is { } prior && ReviewFindingIdentity.CitesPriorFile(verdict.EvidenceChecked, prior))
            return verdict with
            {
                Diagnosis = new DeliveryFailureDiagnosisResult(DeliveryFailureDiagnosis.Product, 1,
                    ["reviewer confirmed an open defect in the delivery", verdict.EvidenceChecked!]),
            };
        if (CitesChangedPath(verdict.EvidenceChecked, changedPaths))
            return verdict with
            {
                Diagnosis = new DeliveryFailureDiagnosisResult(
                    DeliveryFailureDiagnosis.Product, 1,
                    ["reviewer cited a path changed by the delivery", verdict.EvidenceChecked!]),
            };
        return verdict with
        {
            Status = "concerns",
            Classification = ConcernClassification,
            Summary = verdict.Summary + " No changed file was cited as evidence against the delivery diff.",
            Diagnosis = new DeliveryFailureDiagnosisResult(
                DeliveryFailureDiagnosis.Concern, 1,
                ["reviewer block has no evidence against a changed path"]),
        };
    }

    internal static bool CitesChangedPath(string? evidence, IReadOnlyList<string> changedPaths)
        => changedPaths.Any(path => CitesPath(evidence, path, PathEnd));

    internal static bool CitesChangedLocation(
        string evidence, IReadOnlyList<string> changedPaths, string? previousEvidence)
        => changedPaths.Any(path => CitesPath(evidence, path, Location)
            && (previousEvidence is null || CitesPath(previousEvidence, path, PathEnd)));

    private static bool CitesPath(string? evidence, string path, string suffix)
        => !string.IsNullOrWhiteSpace(path) && evidence is not null
            && Regex.IsMatch(evidence, PathStart + Regex.Escape(path) + suffix,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
