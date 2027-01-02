using AgentStudio.TaskServer.Contracts.RunnerWire;

namespace AgentStudio.Tokens;

/// <summary>One ledger row of the card with its priced call, which the board summed.</summary>
public sealed record CardCostRow(OrchestratorLogEntry Entry, TaskTokenCall Call, int? Run);

/// <summary>A card the cost can be compared with.</summary>
public sealed record CardCostCandidate(string JobId, string Key, string Title, decimal CostUsd);

/// <param name="Cards">How many cards with a cost the median is taken from.</param>
public sealed record CardCostMedian(decimal CostUsd, int Cards);

/// <summary>Pure shape of <see cref="CardCostResponse"/>: parts, records, reviews and neighbours.</summary>
public static class CardCostFold
{
    public const int ComparedCards = 6;

    public static IReadOnlyList<CardCostPart> Parts(IReadOnlyList<CardCostRow> rows)
    {
        var first = FirstRun(rows);
        return CardCostParts.All
            .Select(part => new CardCostPart(part, rows.Where(row => PartOf(row, first) == part)
                .Sum(row => row.Call.EstimatedApiCostUsd)))
            .Where(part => part.CostUsd > 0 || part.Part != CardCostParts.Reviews)
            .ToList();
    }

    /// <summary>What each coding run cost, in start order.</summary>
    public static IReadOnlyList<decimal> Runs(IReadOnlyList<CardCostRow> rows)
        => rows.Where(row => row.Run is not null).GroupBy(row => row.Run!.Value).OrderBy(run => run.Key)
            .Select(run => run.Sum(row => row.Call.EstimatedApiCostUsd)).ToList();

    /// <summary>
    /// Records in time order. The calls of one coding run fold into one record per
    /// model, because a CLI that reports each turn would otherwise fill the table.
    /// </summary>
    public static IReadOnlyList<CardCostRecord> Records(ITokenPricing pricing, IReadOnlyList<CardCostRow> rows)
    {
        var first = FirstRun(rows);
        var runs = rows.Where(row => row.Run is not null)
            .GroupBy(row => (row.Run, row.Call.Model, Contained: row.Call.Continued?.ContainedInLater == true))
            .Select(group => Record(pricing, group.ToList(), PartOf(group.First(), first), group.Key.Run, null));
        var others = rows.Where(row => row.Run is null)
            .Select(row => Record(pricing, [row], PartOf(row, first), null, ReviewStatisticsFold.StepId(row.Entry.ParticipantId)));
        return runs.Concat(others).OrderBy(record => record.At).ToList();
    }

    /// <summary>The nearest finished cards by cost beside this one, highest cost first.</summary>
    public static IReadOnlyList<CardCostCandidate> Nearest(CardCostCandidate card, IEnumerable<CardCostCandidate> finished)
    {
        var nearest = finished.Where(other => other.JobId != card.JobId && other.CostUsd > 0)
            .OrderBy(other => Math.Abs(other.CostUsd - card.CostUsd)).ThenBy(other => other.Key, StringComparer.Ordinal)
            .Take(ComparedCards - 1).ToList();
        return nearest.Count == 0 ? []
            : nearest.Append(card).OrderByDescending(other => other.CostUsd).ThenBy(other => other.Key, StringComparer.Ordinal).ToList();
    }

    /// <summary>The median of the costs above zero, or null when there is none.</summary>
    public static CardCostMedian? Median(IEnumerable<decimal> costs)
    {
        var sorted = costs.Where(cost => cost > 0).Order().ToArray();
        return sorted.Length == 0 ? null
            : new((sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2, sorted.Length);
    }

    public static decimal? Per100Lines(decimal cost, int? lines) => lines > 0 ? cost * 100m / lines.Value : null;

    /// <summary>CLIs whose sign-in is a subscription: its quota names a plan or a subscription.</summary>
    public static IReadOnlySet<string> SubscriptionClis(IEnumerable<QuotaSnapshot> quota)
        => quota.Where(snapshot => !string.IsNullOrWhiteSpace(snapshot.SubscriptionKey) || !string.IsNullOrWhiteSpace(snapshot.Plan))
            .Select(snapshot => snapshot.CliType).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static int? FirstRun(IReadOnlyList<CardCostRow> rows) => rows.Min(row => row.Run);

    private static string PartOf(CardCostRow row, int? firstRun)
        => CardCostParts.Of(TokenUsageKindPolicy.ForLedger(row.Entry.ParticipantId, row.Entry.Topic, firstCodingRun: true),
            row.Run == firstRun);

    private static CardCostRecord Record(ITokenPricing pricing, IReadOnlyList<CardCostRow> rows, string part, int? run, string? step)
    {
        var calls = rows.Select(row => row.Call).ToList();
        var shown = calls.Select(call => (Call: call, Counters: call.Continued?.Recorded
            ?? new RecordedUsage(call.InputTokens, call.OutputTokens, call.CacheReadTokens, call.CacheCreationTokens))).ToList();
        var priced = calls.All(call => call.ModelPriced);
        return new CardCostRecord(
            calls.Max(call => call.Ts.ToUniversalTime()), part, run, step,
            calls[0].DisplayModel ?? calls[0].Model ?? TokenAnalysisFold.Unknown,
            shown.Sum(item => item.Counters.OutputTokens),
            shown.Sum(item => item.Counters.InputTokens + item.Counters.CacheCreationTokens),
            shown.Sum(item => item.Counters.CacheReadTokens),
            priced ? shown.Sum(item => item.Call.Continued?.Recorded is null ? item.Call.EstimatedApiCostUsd
                : pricing.EstimateRecorded(item.Call.Model, item.Counters.InputTokens, item.Counters.OutputTokens,
                    item.Counters.CacheReadTokens, item.Counters.CacheCreationTokens, item.Call.Ts,
                    item.Call.InputIncludesCached, item.Call.UsageNormalization).Total) : null,
            calls.Any(call => call.Continued?.ContainedInLater == true),
            calls.Any(call => call.Continued?.Recorded is not null));
    }
}
