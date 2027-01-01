using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal static class CodeQualityRecheck
{
    internal static async Task<(ReviewVerdictDto Verdict, CommandExecution Execution)> CompleteAsync(
        IReviewAgentCommandRunner agent, ReviewCommandDto finder, CommandExecution execution, ReviewVerdictDto verdict,
        IReadOnlyList<ReviewFindingMaterial> material, Func<string, CancellationToken, Task<string?>> read, CancellationToken ct)
    {
        if (material.Count == 0 || !CodeQualityReviewPolicy.IsCodeQuality(finder.Aspect)
            || !execution.Process.Success || verdict.Classification == ReviewCommandVerdictPolicy.UnparseableClassification)
            return (verdict, execution);

        var answers = new List<ReviewFindingRecheck>();
        var missing = new List<ReviewFindingClaim>();
        foreach (var item in material)
        {
            var answer = Answer(verdict, item);
            if (answer is null) missing.Add(item.Claim);
            else answers.Add(answer);
        }

        if (missing.Count > 0)
        {
            const string instructions = "Return only the requested recheck lines. No aspect verdict, new findings or edits.\n";
            var retryMaterial = await ReviewFindingMaterial.BuildAsync(missing, read, ct,
                ReviewAspectInputBudget.MaximumRecheckCharacters - instructions.Length);
            var retry = finder with
            {
                StepId = finder.StepId + "-recheck",
                Prompt = instructions + ReviewFindingMaterial.Prompt(retryMaterial),
                ImplementationSkillBlockLength = 0,
            };
            var reply = await agent.RunAsync(retry, ct);
            ct.ThrowIfCancellationRequested();
            execution = execution with
            {
                AgentUsage = RemoteAgentUsage.Sum(execution.AgentUsage, reply.AgentUsage),
                FinishedAt = reply.FinishedAt,
            };
            var output = reply.Process.Success && reply.Signal is null && reply.CheckoutReadFailure is null
                ? reply.Process.StdOut : "";
            var extra = ReviewFindingIdentity.ReadReply(new(finder.Aspect, "pass", "", ""), output);
            foreach (var item in retryMaterial)
                answers.Add(Answer(extra, item) ?? new ReviewFindingRecheck(item.Claim.Id!, "not-rechecked")
                {
                    Reason = item.Reason ?? "No model answer",
                });
        }

        verdict = verdict with { FindingRechecks = answers };
        var remaining = answers.FirstOrDefault(answer => answer.Disposition == "still-present");
        if (remaining is not null && !ReviewGradingPolicy.IsBlockingToken(verdict.Status)
            && finder.FindingVerifier is not { Enabled: false })
        {
            var prior = material.First(item => item.Claim.Id == remaining.Id).Claim;
            // A follow-up verdict must repeat the previous citation exactly. Keep it
            // when the structured observation confirms that same delivery location.
            var sameContract = finder.FindingVerifier is null
                && verdict.Classification == CodeQualityReviewPolicy.Rechecked
                && verdict.EvidenceChecked == prior.Evidence
                && ReviewFindingIdentity.Location(prior.Evidence) == ReviewFindingIdentity.Location(remaining.Evidence!);
            verdict = verdict with
            {
                Status = "block", Missing = prior.Violation,
                EvidenceChecked = sameContract ? prior.Evidence : remaining.Evidence,
                Classification = finder.FindingVerifier is null && !sameContract
                    ? CodeQualityReviewPolicy.Confirmed : verdict.Classification,
                Summary = $"An earlier defect is still present. {remaining.Evidence}",
            };
        }
        return (verdict, execution);
    }

    private static ReviewFindingRecheck? Answer(ReviewVerdictDto verdict, ReviewFindingMaterial item)
    {
        var prior = item.Claim;
        var answers = (verdict.FindingRechecks ?? []).Where(item => item.Id == prior.Id).ToArray();
        if (answers.Length == 0 && ReviewGradingPolicy.IsBlockingToken(verdict.Status)
            && verdict.FindingClaims?.FirstOrDefault(item => ReviewFindingIdentity.Matches(item, prior)) is { } repeated)
            answers = [new(prior.Id!, "still-present", repeated.Evidence)];
        if (answers.Length != 1 || !ReviewFindingIdentity.IsAnswer(prior, answers[0])) return null;
        var citation = ReviewFindingIdentity.Location(answers[0].Evidence!)!.Value;
        if (citation.Path == ReviewFindingIdentity.Location(prior.Evidence)?.Path
            && citation.Line > item.LastLine)
            return null;
        return answers[0];
    }
}
