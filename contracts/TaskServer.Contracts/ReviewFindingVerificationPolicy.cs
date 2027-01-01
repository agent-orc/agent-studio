namespace AgentStudio.TaskServer.Contracts;

public sealed record ReviewFindingVerifierRoute(string CliType, string Model, string? ThinkingLevel, bool Enabled);

public sealed record ReviewFindingVerificationResult(
    ReviewFindingClaim Finding, string VerifierVerdict, string? Evidence, string? Reason, string Disposition)
{
    public string Classification => Disposition == "block"
        ? CodeQualityReviewPolicy.Confirmed : CodeQualityReviewPolicy.Uncorroborated;
}

public sealed record ReviewCallUsage(DateTime FinishedAt, IReadOnlyList<ReviewModelUsageDto> Models);

public sealed record ReviewFindingVerification(
    string FinderStatus, string FinderClassification, string FinderSummary, string? FinderEvidence, string? FinderMissing,
    string? VerifierUnavailableReason, IReadOnlyList<ReviewFindingVerificationResult> Findings,
    ReviewCallUsage? VerifierUsage = null, ReviewCallUsage? InitialFinderUsage = null);

public sealed record ReviewCostDto(
    decimal? EstimatedUsd, decimal? CodeQualityEstimatedUsd, string PricingVersion, bool UsesPinnedModel);

public static class ReviewFindingVerificationPolicy
{
    public const string StepId = "aspect-code-quality-verify";
    public const string Confirmed = "confirmed";
    public const string Unconfirmed = "unconfirmed";
    public const string Unavailable = "unavailable";

    public static ReviewVerdictDto Settle(ReviewVerdictDto verdict, IReadOnlyList<string> changedPaths, bool enabled,
        IReadOnlyList<ReviewFindingClaim>? previous = null)
    {
        if (verdict.CarriedOverFrom is not null || !CodeQualityReviewPolicy.IsCodeQuality(verdict.Aspect))
            return verdict;
        var verification = verdict.FindingVerification;
        if (verification is null)
        {
            if (!ReviewGradingPolicy.IsBlockingToken(verdict.Status) || verdict.Classification == "CommandFailed")
                return verdict;
            const string missingReceipt = "The review worker supplied no verifier receipt.";
            verification = new(verdict.Status, verdict.Classification, verdict.Summary, verdict.EvidenceChecked,
                verdict.Missing, missingReceipt, (verdict.FindingClaims ?? []).Where(ReviewFindingIdentity.Valid)
                    .Select(claim => new ReviewFindingVerificationResult(claim, Unavailable, null, missingReceipt, "concern")).ToArray());
        }
        if (!ReviewGradingPolicy.IsBlockingToken(verification.FinderStatus) && !ReviewGradingPolicy.IsBlockingToken(verdict.Status))
            return verdict;

        if (!enabled)
            verification = verification with { VerifierUnavailableReason = "The verifier is disabled in the review plan." };
        var findings = verification.Findings.Select(item => item with
        {
            Disposition = ReviewGradingPolicy.IsBlockingToken(verification.FinderStatus)
                && verification.VerifierUnavailableReason is null
                && item.VerifierVerdict == Confirmed
                && ReviewFindingIdentity.Valid(item.Finding)
                && ReviewVerdictCitationPolicy.Meaningful(item.Reason)
                && (ReviewDiffEvidencePolicy.CitesChangedLocation(item.Finding.Evidence, changedPaths, null)
                    && ReviewDiffEvidencePolicy.CitesChangedLocation(item.Evidence ?? "", changedPaths, item.Finding.Evidence)
                    || previous?.Any(prior => ReviewFindingIdentity.Matches(item.Finding, prior)
                        && ReviewFindingIdentity.CitesPriorFile(item.Finding.Evidence, prior)
                        && ReviewFindingIdentity.CitesPriorFile(item.Evidence, prior)) == true)
                    ? "block" : "concern",
        }).ToArray();
        var confirmed = findings.Where(item => item.Disposition == "block").ToArray();
        var concerns = findings.Length - confirmed.Length;
        var summary = confirmed.Length > 0
            ? string.Join("\n", confirmed.Select(item => item.Reason))
            : verification.FinderSummary;
        if (verification.VerifierUnavailableReason is { } reason)
            summary += $" Code-quality verification was unavailable. {reason}";
        else if (findings.Length == 0)
            summary += " The finder supplied no structured blocker citation for verification.";
        else if (concerns > 0)
            summary += $" {concerns} code-quality finding(s) remain uncorroborated.";
        if (verification.VerifierUnavailableReason is null && findings.Count(item => item.VerifierVerdict == Unavailable) is > 0 and var missing)
            summary += $" The verifier supplied no usable verdict for {missing} finding(s).";

        return verdict with
        {
            Status = confirmed.Length > 0 ? "block" : "concerns",
            Classification = confirmed.Length > 0 ? CodeQualityReviewPolicy.Confirmed : CodeQualityReviewPolicy.Uncorroborated,
            Summary = summary,
            EvidenceChecked = confirmed.FirstOrDefault()?.Evidence ?? verification.FinderEvidence,
            Missing = confirmed.FirstOrDefault()?.Finding.Violation ?? verification.FinderMissing,
            FindingClaims = confirmed.Select(item => item.Finding with { Evidence = item.Evidence! }).ToArray(),
            FindingRechecks = verdict.FindingRechecks?.Where(item => item.Disposition != "still-present").ToArray(),
            FindingVerification = verification with { Findings = findings },
        };
    }
}
