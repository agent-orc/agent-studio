using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tokens;

public static class ReviewSettlementPricing
{
    public static ReviewReportRequest WithMeasuredCost(this ReviewReportRequest report, ITokenPricing pricing)
    {
        var commands = report.Commands.Where(command => ReviewCommandKinds.IsAgent(command.ExecutionKind)).ToArray();
        if (commands.Length == 0) return report with { Cost = null };

        decimal? total = 0;
        decimal? quality = null;
        var usesPinnedModel = false;
        foreach (var command in commands)
        {
            var cost = Price(new(command.FinishedAt, command.ModelUsage ?? [new(
                command.Model, command.InputTokens, command.OutputTokens, command.CacheReadTokens,
                command.CacheCreationTokens, command.InputIncludesCached, command.PinnedModel)]));
            if (CodeQualityReviewPolicy.IsCodeQuality(command.Aspect))
            {
                var verification = report.Verdicts.FirstOrDefault(verdict => verdict.CarriedOverFrom is null
                    && CodeQualityReviewPolicy.IsCodeQuality(verdict.Aspect))?.FindingVerification;
                if (verification?.VerifierUsage is { } verifierUsage)
                    cost += Price(verifierUsage);
                if (command.RetryPerformed)
                    cost += verification?.InitialFinderUsage is { } initialUsage ? Price(initialUsage) : null;
                quality = cost;
            }
            else if (command.RetryPerformed)
            {
                // Legacy aspect retries retain only the last call's usage.
                cost = null;
            }
            total += cost;
        }
        return report with { Cost = new(total, quality, TokenEconomyPriceProvider.Version, usesPinnedModel) };

        decimal? Price(ReviewCallUsage call)
        {
            if (call.Models.Count == 0) return null;
            var sum = 0m;
            foreach (var row in call.Models)
            {
                var model = row.Model ?? row.PinnedModel;
                if (string.IsNullOrWhiteSpace(model)
                    || row.InputTokens < 0 || row.OutputTokens < 0 || row.CacheReadTokens < 0 || row.CacheCreationTokens < 0
                    || (row.InputTokens == 0 && row.OutputTokens == 0 && row.CacheReadTokens == 0 && row.CacheCreationTokens == 0)
                    || (ProviderUsageNormalization.IsOpenAiModel(model) && row.InputTokens > 0
                        && row.InputIncludesCached is null && row.CacheReadTokens == 0))
                    return null;
                var input = row.InputIncludesCached == true
                    ? Math.Max(0, row.InputTokens - row.CacheReadTokens) : row.InputTokens;
                var quote = pricing.Estimate(model, input, row.OutputTokens, row.CacheReadTokens,
                    row.CacheCreationTokens, call.FinishedAt);
                if (!quote.ModelKnown) return null;
                usesPinnedModel |= row.Model is null;
                sum += quote.Total;
            }
            return sum;
        }
    }
}
