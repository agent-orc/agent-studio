namespace AgentStudio.OrchestrationDecisions;

/// <summary>The verdict of one brief check on a card that entered Ready (AGT-4727).</summary>
/// <param name="Verdict">The recorded verdict: <c>pass</c>, <c>findings</c> or <c>unavailable</c>.</param>
/// <param name="FindingCount">Number of findings the check recorded.</param>
/// <param name="BriefHash">Hash of the summary and brief the verdict belongs to.</param>
public sealed record BriefCheckOperatorFacts(string Verdict, int FindingCount, string BriefHash);

/// <summary>
/// Routing of a brief check verdict. A card with findings goes back to
/// Preparation so its author can revise the brief; a pass, and a check that
/// could not run, leave the card in Ready for pickup (fail-open).
/// </summary>
public static class BriefCheckRoutingPolicy
{
    public const string Findings = "findings";
    public const string FindingsReason = "brief-check-findings";
    public const string NoRouting = "brief-check-no-routing";

    public static bool ReturnsToPreparation(BriefCheckOperatorFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return string.Equals(facts.Verdict, Findings, StringComparison.Ordinal) && facts.FindingCount > 0;
    }
}
