using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal static class CodeQualityRecheck
{
    internal static async Task<(ReviewVerdictDto Verdict, CommandExecution Execution)> CompleteAsync(
        IReviewAgentCommandRunner agent, ReviewCommandDto finder, CommandExecution execution, ReviewVerdictDto verdict,
        IReadOnlyList<ReviewFindingMaterial> material, CancellationToken ct)
    {
        if (material.Count == 0 || !CodeQualityReviewPolicy.IsCodeQuality(finder.Aspect)
            || !execution.Process.Success || verdict.Classification == ReviewCommandVerdictPolicy.UnparseableClassification)
            return (verdict, execution);

        var answers = new List<ReviewFindingRecheck>();
        var missing = new List<ReviewFindingMaterial>();
        foreach (var item in material)
        {
            var answer = Answer(verdict, item);
            if (answer is null) missing.Add(item);
            else answers.Add(answer);
        }

        if (missing.Count > 0)
        {
            var prompt = "Return only the requested recheck lines. No aspect verdict, new findings or edits.\n"
                + ReviewFindingMaterial.Prompt(missing);
            var retry = finder with
            {
                StepId = finder.StepId + "-recheck",
                Prompt = prompt,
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
            foreach (var item in missing)
                answers.Add(Answer(extra, item) ?? new ReviewFindingRecheck(item.Claim.Id!, "not-rechecked")
                {
                    Reason = item.Reason ?? "No model answer",
                });
        }

        verdict = verdict with { FindingRechecks = answers };
        var remaining = answers.FirstOrDefault(answer => answer.Disposition == "still-present");
        if (remaining is not null && !ReviewGradingPolicy.IsBlockingToken(verdict.Status)
            && finder.FindingVerifier is { Enabled: true })
        {
            var prior = material.First(item => item.Claim.Id == remaining.Id).Claim;
            verdict = verdict with
            {
                Status = "block", EvidenceChecked = remaining.Evidence, Missing = prior.Violation,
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
