using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>Evidence requirements for a code-quality verdict produced under the current prompt.</summary>
public static class CodeQualityReviewPolicy
{
    public const string ProtocolHeading = "## Code-quality verdict evidence";
    public const string Advisory = "quality-advisory";
    public const string Uncorroborated = "quality-uncorroborated";
    public const string Confirmed = "quality-confirmed";
    public const string Rechecked = "quality-rechecked";
    public const string Independent = "quality-independent";
    private const string PreviousContractHeading = "## Previous code-quality contract to recheck";
    private const string PreviousReviewLabel = "\n- Previous review: ";
    private const string PreviousEvidenceLabel = "\n- Previous evidence: ";
    private const string PreviousFindingLabel = "\n- Previous finding: ";
    private const string Unresolved = "The previous contract has no conclusive recheck recorded.";
    private static readonly Regex UnperformedRecheck = new(
        """
        \b(?:
            (?:not|never|unable\s+to|couldn['’]t|didn['’]t|can['’]t|cannot)[\s-]+
                (?:been\s+)?re-?check(?:ed)?
            |(?:no|without)\s+(?:a\s+)?(?:prior\s+)?recheck
            |recheck\s+(?:was\s+|is\s+)?(?:skipped|omitted|unperformed|not\s+(?:performed|run|done|attempted|completed))
            |(?:^|(?:I|we)\s+(?:(?:was|were|have|had|could|did)\s+)?|(?:prior|previous)\s+[^.!?\r\n]*?\s+)
                (?:not|never|unable\s+to|couldn['’]t|didn['’]t|can['’]t|cannot)\s+
                (?:been\s+)?(?:
                    check(?:ed)?|verify|verified|inspect(?:ed)?
                    |(?:perform(?:ed)?|run|do|done|attempt(?:ed)?|complete(?:d)?)\s+
                        (?:(?:the|a|an|this|that)\s+)?(?:(?:prior|previous)\s+)?re-?check
                )
            |^(?:skipped|omitted|unperformed|not\s+(?:performed|run|done|attempted|completed))
        )\b
        """,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace
        | RegexOptions.NonBacktracking);

    private static readonly Regex CitationPath = new(
        @"(?<![\w./\\-])(?:[\w.-]+[/\\])+[\w.-]+|(?:^|(?<=[,;]))\s*[\x60']?(?<bare>[\w-][\w.-]*\.\w+)",
        RegexOptions.CultureInvariant);
    private static readonly Regex CitationLocation = new(
        @"^\s*[\x60']?\s*(?:(?::|#L)\s*(?<line>[1-9][0-9]*)(?:\s*-\s*L?[1-9][0-9]*)?|\s*@@ -[0-9]+(?:,[0-9]+)? \+(?<line>[1-9][0-9]*)(?:,[0-9]+)? @@)(?![\w:-])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static ReviewVerdictDto Normalize(ReviewVerdictDto verdict, string? prompt)
    {
        if (!IsCodeQuality(verdict.Aspect) || verdict.CarriedOverFrom is not null
            || verdict.Classification is "CommandFailed" or ReviewCommandVerdictPolicy.UnparseableClassification)
            return verdict;

        var isBlock = ReviewGradingPolicy.IsBlockingToken(verdict.Status);
        // Frozen plans and existing verdicts keep their original marker contract.
        if (!UsesProtocol(prompt))
            return isBlock && IsHumanFeedback(verdict.Classification)
                ? verdict with { Status = "concerns" }
                : verdict;

        var previous = ReadPreviousFinding(prompt!);
        var followUp = previous is not null;
        var rechecked = verdict.Classification == Rechecked
            && MatchesPreviousEvidence(verdict.EvidenceChecked, previous)
            && HasRecheckObservation(verdict.Summary);
        if (IsHumanFeedback(verdict.Classification)
            || verdict.Classification is ReviewVerdictCitationPolicy.BlockWithoutCitation
                or ReviewDiffEvidencePolicy.ConcernClassification)
        {
            if (followUp) return PreservePreviousFinding(verdict with { Status = "concerns" }, previous!);
            return isBlock ? verdict with { Status = "concerns" } : verdict;
        }

        var independent = verdict.Classification == Independent
            && MatchesPreviousEvidence(verdict.PreviousEvidenceChecked, previous)
            && HasRecheckObservation(verdict.PreviousRecheck)
            && !CitesPreviousEvidence(verdict.EvidenceChecked, previous);
        var hasEvidence = ReviewVerdictCitationPolicy.HasCitation(verdict)
            && ReviewVerdictCitationPolicy.Meaningful(verdict.Summary);
        if (isBlock)
        {
            if (!followUp && !ReviewVerdictCitationPolicy.HasCitation(verdict))
                return ReviewVerdictCitationPolicy.Normalize(verdict, semanticAspect: true);
            if (hasEvidence && (followUp ? rechecked || independent : verdict.Classification == Confirmed))
                return verdict;
        }
        else if (string.Equals(verdict.Status, "pass", StringComparison.OrdinalIgnoreCase))
        {
            if (!followUp || rechecked)
                return verdict;
        }
        else if (!ReviewGradingPolicy.IsConcernToken(verdict.Status))
        {
            return verdict;
        }

        var concern = verdict with
        {
            Status = "concerns",
            Classification = Uncorroborated,
        };
        return previous is not null
            ? PreservePreviousFinding(concern, previous)
            : concern with
            {
                Summary = verdict.Summary + " The verdict did not supply a confirmed shipping consequence and delivery citation.",
            };
    }

    public static bool UsesProtocol(string? prompt)
        => prompt?.Contains(ProtocolHeading, StringComparison.Ordinal) == true;

    public static bool IsHumanFeedback(string? classification)
        => classification is Advisory or Uncorroborated;

    public static bool IsAdvisoryConcern(string aspect, string? classification)
        => IsCodeQuality(aspect)
           && (IsHumanFeedback(classification)
               || classification is ReviewVerdictCitationPolicy.BlockWithoutCitation
                   or ReviewDiffEvidencePolicy.ConcernClassification or "carried-over");

    private static bool MatchesPreviousEvidence(string? evidence, PreviousFinding? previous)
        => previous?.Evidence is { } previousEvidence
           && string.Equals(evidence?.Trim(), previousEvidence.Trim(), StringComparison.Ordinal);

    private static bool CitesPreviousEvidence(string? evidence, PreviousFinding? previous)
    {
        if (evidence is null || previous?.Evidence is not { } previousEvidence) return false;

        if (MatchesPreviousEvidence(evidence, previous)) return true;
        var current = ReadCitations(evidence).ToArray();
        return ReadCitations(previousEvidence).Any(prior => current.Any(candidate => SameLocation(prior, candidate)));
    }

    internal static bool HasRecheckObservation(string? observation)
        => ReviewVerdictCitationPolicy.Meaningful(observation)
           && !UnperformedRecheck.IsMatch(observation!.TrimStart());

    internal static (string Path, int Line)? FirstLocation(string evidence)
    {
        foreach (var citation in ReadCitations(evidence))
            if (int.TryParse(citation.Line, out var line))
                return (citation.Path, line);
        return null;
    }

    private static IEnumerable<Citation> ReadCitations(string evidence)
    {
        // Bind each line or symbol to the file that precedes it.
        var paths = CitationPath.Matches(evidence);
        for (var index = 0; index < paths.Count; index++)
        {
            var match = paths[index];
            var path = match.Groups["bare"].Success ? match.Groups["bare"].Value : match.Value;
            var end = index + 1 < paths.Count ? paths[index + 1].Index : evidence.Length;
            var detail = evidence[(match.Index + match.Length)..end];
            var location = CitationLocation.Match(detail);
            var terms = detail.AsSpan(location.Length);
            // A comma can be part of a qualifier. The next path bounds the citation list entry.
            var separator = terms.IndexOf(';');
            if (separator >= 0) terms = terms[..separator];
            yield return new Citation(path.Replace('\\', '/'), location.Groups["line"].Value,
                Regex.Matches(terms.ToString(), @"[\w.-]*\w", RegexOptions.NonBacktracking)
                    .Select(term => term.Value).ToArray());
        }
    }

    private static bool SameLocation(Citation prior, Citation candidate)
    {
        if (!string.Equals(prior.Path, candidate.Path, StringComparison.OrdinalIgnoreCase)) return false;
        if (prior.Line.Length > 0 && candidate.Line.Length > 0) return prior.Line == candidate.Line;
        if (prior is { Line.Length: > 0, Terms.Length: 0 }) return candidate.Terms.Length == 0;
        if (candidate is { Line.Length: > 0, Terms.Length: 0 }) return prior.Terms.Length == 0;
        return SameTerms(prior.Terms, candidate.Terms);
    }

    private static bool SameTerms(string[] left, string[] right)
    {
        var (shorter, longer) = left.Length <= right.Length ? (left, right) : (right, left);
        var index = 0;
        foreach (var term in longer)
        {
            if (index == shorter.Length) break;
            if (string.Equals(term, shorter[index], StringComparison.OrdinalIgnoreCase)) index++;
        }
        return index == shorter.Length;
    }

    private sealed record Citation(string Path, string Line, string[] Terms);

    public static bool IsCodeQuality(string aspect)
        => string.Equals(aspect, "code-quality", StringComparison.OrdinalIgnoreCase);

    public static string WithPreviousFinding(string? prompt, string attemptId, ReviewVerdictDto previous)
    {
        prompt ??= string.Empty;
        if (!IsCodeQuality(previous.Aspect))
            return prompt + $"\n\n## Previous finding to verify\n\nThis aspect raised the previous finding below in review {attemptId}. Verify that it is fixed and that the fix introduced no new issue."
                + DescribePrevious(attemptId, previous);

        if (ReadPreviousFinding(prompt) is not null) return prompt;
        return prompt + $"\n\n{PreviousContractHeading}\n\n"
            + "Recheck the specific contract and evidence below on the current delivery. State what you checked and observed. "
            + "Use quality-rechecked only when you verified that same contract. Copy Previous evidence exactly into evidence_checked and describe the current result in summary. "
            + "If it still fails, the copied citation must identify material changed by the delivery. Give the shipping consequence. "
            + "If you cannot corroborate it, use concerns with quality-uncorroborated and preserve the citation and reason. "
            + "For a different confirmed defect, use quality-independent only after rechecking the previous contract. "
            + "Copy Previous evidence exactly into previous_evidence_checked and describe the conclusive observation in previous_recheck. "
            + "Use evidence_checked and missing for the different defect."
            + DescribePrevious(attemptId, previous);
    }

    private static string DescribePrevious(string attemptId, ReviewVerdictDto previous)
        => $"\n{PreviousReviewLabel}{attemptId}\n- Previous status: {previous.Status}\n- Previous summary: {previous.Summary}"
            + $"{PreviousEvidenceLabel}{previous.EvidenceChecked ?? "none"}{PreviousFindingLabel}{previous.Missing ?? "none"}";

    private static PreviousFinding? ReadPreviousFinding(string prompt)
    {
        var heading = prompt.LastIndexOf("\n" + PreviousContractHeading + "\n", StringComparison.Ordinal);
        if (heading < 0) return null;

        var review = prompt.IndexOf(PreviousReviewLabel, heading, StringComparison.Ordinal);
        // A prior summary can itself include the context of an older claim.
        var evidence = prompt.LastIndexOf(PreviousEvidenceLabel, StringComparison.Ordinal);
        var finding = prompt.LastIndexOf(PreviousFindingLabel, StringComparison.Ordinal);
        if (review < 0 || evidence <= review || finding <= evidence) return null;

        return new PreviousFinding(
            ReadPreviousValue(prompt[(evidence + PreviousEvidenceLabel.Length)..finding]),
            ReadPreviousValue(prompt[(finding + PreviousFindingLabel.Length)..].TrimEnd()),
            prompt[review..].TrimEnd());
    }

    private static string? ReadPreviousValue(string value)
        => ReviewVerdictCitationPolicy.Meaningful(value)
            && !string.Equals(value.Trim(), "not recorded", StringComparison.OrdinalIgnoreCase)
                ? value
                : null;

    private static ReviewVerdictDto PreservePreviousFinding(ReviewVerdictDto verdict, PreviousFinding previous)
    {
        var context = "\n" + Unresolved + previous.Description;
        return verdict with
        {
            Summary = verdict.Summary.EndsWith(context, StringComparison.Ordinal)
                ? verdict.Summary
                : verdict.Summary + context,
            EvidenceChecked = ReviewVerdictCitationPolicy.Meaningful(verdict.EvidenceChecked)
                ? verdict.EvidenceChecked : previous.Evidence,
            Missing = ReviewVerdictCitationPolicy.Meaningful(verdict.Missing)
                ? verdict.Missing : previous.Finding,
        };
    }

    private sealed record PreviousFinding(string? Evidence, string? Finding, string Description);
}
