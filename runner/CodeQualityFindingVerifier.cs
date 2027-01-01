using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal static class CodeQualityFindingVerifier
{
    private const string Prefix = "REVIEW_FINDING_VERDICT ";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<ReviewVerdictDto> VerifyAsync(
        IReviewAgentCommandRunner agent, ReviewCommandDto finder, ReviewVerdictDto verdict,
        IReadOnlyList<ReviewFindingClaim>? previous, IReadOnlyList<string> changedPaths, string baseSha, string headSha,
        ReviewCallUsage? initialFinderUsage, CancellationToken ct)
    {
        var route = finder.FindingVerifier!;
        var blocking = ReviewGradingPolicy.IsBlockingToken(verdict.Status);
        var claims = blocking ? Claims(verdict, previous) : [];
        var replies = Array.Empty<FindingReply>();
        ReviewCallUsage? usage = null;
        string? unavailable = null;
        if (claims.Length > 0 && !route.Enabled)
            unavailable = "The verifier is disabled in the review plan.";
        else if (claims.Length > 0)
        {
            var prompt = Prompt(claims, baseSha, headSha, previous);
            var budget = ReviewAspectBudgetPolicy.Derive(route.CliType, route.Model, route.ThinkingLevel, prompt.Length);
            var command = new ReviewCommandDto(ReviewFindingVerificationPolicy.StepId, finder.Aspect,
                route.CliType, [], TimeoutSeconds: budget.Seconds, ExecutionKind: ReviewCommandKinds.AgentAspect,
                Prompt: prompt, CliType: route.CliType, Model: route.Model, ThinkingLevel: route.ThinkingLevel);
            var execution = await agent.RunAsync(command, ct);
            usage = CallUsage(execution);
            if (!execution.Process.Success || execution.Signal is not null || execution.CheckoutReadFailure is not null)
                unavailable = $"The verifier could not complete its checkout review (exit {execution.Process.ExitCode}, signal {execution.Signal ?? "none"}).";
            else
            {
                replies = ReadReplies(execution.Process.StdOut, claims.Length);
                if (replies.Length == 0)
                    unavailable = "The verifier returned no usable finding verdicts.";
            }
        }

        var results = claims.Select((claim, index) =>
        {
            var answers = replies.Where(reply => reply.Id == index + 1).Take(2).ToArray();
            var answer = answers.Length == 1 ? answers[0] : null;
            return new ReviewFindingVerificationResult(claim,
                answer?.Verdict ?? ReviewFindingVerificationPolicy.Unavailable,
                answer?.Evidence, answer?.Reason ?? unavailable ?? "The verifier supplied no unique verdict for this finding.",
                "concern");
        }).ToArray();
        var recorded = verdict with
        {
            FindingVerification = new(verdict.Status, verdict.Classification, verdict.Summary, verdict.EvidenceChecked,
                verdict.Missing, unavailable, results, usage, initialFinderUsage),
        };
        return blocking
            ? ReviewFindingVerificationPolicy.Settle(recorded, changedPaths, route.Enabled, previous)
            : CodeQualityReviewPolicy.Normalize(recorded, finder.Prompt);
    }

    internal static ReviewCallUsage CallUsage(CommandExecution execution)
        => new(execution.FinishedAt, execution.AgentUsage?.ModelUsage ?? []);

    private static ReviewFindingClaim[] Claims(ReviewVerdictDto verdict, IReadOnlyList<ReviewFindingClaim>? previous)
        => (verdict.FindingClaims ?? []).Concat((previous ?? []).SelectMany(finding =>
            (verdict.FindingRechecks ?? []).Where(recheck => recheck.Id == finding.Id && recheck.Disposition == "still-present")
                .Select(recheck => finding with { Evidence = recheck.Evidence! })))
            .DistinctBy(finding => (finding.Subject, finding.Contract, finding.Violation, finding.Evidence)).ToArray();

    private static string Prompt(IReadOnlyList<ReviewFindingClaim> claims, string baseSha, string headSha,
        IReadOnlyList<ReviewFindingClaim>? previous) => $$"""
        Independently verify the proposed code-quality blockers in the exact delivery checkout. Read each cited
        file at the supplied lines or hunk. Trace the relevant caller, contract, and reachable failure path.
        The reviewed change runs from {{baseSha}} (base) to {{headSha}} (delivery).
        Confirm a finding only when you can establish a concrete shipping defect introduced by the delivery.
        For an earlier blocker (priorId supplied), independently confirm the identical reachable defect at
        the delivery SHA even if that file was already in the base. The last diff may touch unrelated files.
        Check the base when needed to distinguish a regression from pre-existing behavior. Reject speculation,
        style preferences, and cases where an existing guard or caller makes the claimed consequence unreachable.
        Evaluate each claim separately. Do not look for additional findings or edit the checkout.

        Return one line per claim beginning with REVIEW_FINDING_VERDICT followed by a JSON object with fields
        id (the integer supplied), verdict ("confirmed" or "unconfirmed"), evidence (the actual repository-relative
        path and source lines you inspected, such as path/to/file.cs:42-47), and reason (what you observed and why it
        proves or disproves the claimed consequence). Use unconfirmed if the checkout evidence is inconclusive.

        """ + ReviewFindingRoundPrompt.RenderData(claims.Select((finding, index) =>
            JsonSerializer.Serialize(new
            {
                id = index + 1,
                priorId = previous?.FirstOrDefault(prior => ReviewFindingIdentity.Matches(finding, prior))?.Id,
                finding.Subject, finding.Contract, finding.Violation, finding.Evidence,
            }, Json)).ToArray());

    private static FindingReply[] ReadReplies(string output, int count)
    {
        var replies = new List<FindingReply>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length > 4096 || !line.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            try
            {
                var reply = JsonSerializer.Deserialize<FindingReply>(line.AsSpan(Prefix.Length), Json);
                if (reply is not null && reply.Id > 0 && reply.Id <= count
                    && reply.Verdict is ReviewFindingVerificationPolicy.Confirmed or ReviewFindingVerificationPolicy.Unconfirmed
                    && !string.IsNullOrWhiteSpace(reply.Reason))
                    replies.Add(reply);
            }
            catch (JsonException)
            {
                // A missing or malformed answer leaves its claim uncorroborated.
            }
        }
        return replies.ToArray();
    }

    private sealed record FindingReply(int Id, string Verdict, string? Evidence, string? Reason);
}
