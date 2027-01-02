namespace AgentStudio.Tokens;

/// <summary>What the parts of a card's cost paid for.</summary>
public static class CardCostParts
{
    /// <summary>The first coding run of the card.</summary>
    public const string Build = "build";
    /// <summary>Every later coding run, and the calls of the gate and the merge.</summary>
    public const string Repairs = "repairs";
    /// <summary>Reviews, decisions, chat and enrichment.</summary>
    public const string Reviews = "reviews";

    public static readonly IReadOnlyList<string> All = [Build, Repairs, Reviews];

    public static string Of(string kind, bool firstRun) => kind switch
    {
        TokenUsageKinds.Coding or TokenUsageKinds.FixRound => firstRun ? Build : Repairs,
        TokenUsageKinds.Gate => Repairs,
        _ => Reviews,
    };
}

public sealed record CardCostPart(string Part, decimal CostUsd);

/// <summary>
/// One recorded usage of a card. The counters are the ones the CLI wrote, so a
/// record that continues a conversation still shows its running total.
/// </summary>
/// <param name="Run">Number of the coding run, in start order; null for another call.</param>
/// <param name="Step">Review step, for a record of a review.</param>
/// <param name="NewInput">Uncached input, with the input written to the cache.</param>
/// <param name="CostUsd">Cost of the shown counters; null when the model has no price.</param>
/// <param name="ContainedInLater">A later record holds these tokens once more, so this one does not count.</param>
/// <param name="ContainsEarlier">The record holds the tokens of an earlier one; the card counts only the difference.</param>
public sealed record CardCostRecord(
    DateTime At,
    string Part,
    int? Run,
    string? Step,
    string Model,
    long Written,
    long NewInput,
    long ReadAgain,
    decimal? CostUsd,
    bool ContainedInLater,
    bool ContainsEarlier);

/// <param name="CostPer100LinesUsd">Null when the changed lines of the card are not known.</param>
public sealed record CardCostNeighbour(
    string JobId, string Key, string Title, decimal CostUsd, decimal? CostPer100LinesUsd, bool ThisCard);

/// <summary>
/// The cost of one card (AGT-5866), from the same ledger rows as the board, so
/// both show one sum. <see cref="Parts"/> add up to <see cref="CostUsd"/>.
/// </summary>
/// <param name="CostComplete">False when a record has a model without a price.</param>
/// <param name="Subscription">A coding run used a CLI that reports the limits of a subscription.</param>
/// <param name="Compared">This card and the nearest finished ones by cost; empty when there is none.</param>
public sealed record CardCostResponse(
    string JobId,
    bool Started,
    decimal CostUsd,
    bool CostComplete,
    bool Subscription,
    decimal? CostPer100LinesUsd,
    int? ChangedLines,
    IReadOnlyList<CardCostPart> Parts,
    IReadOnlyList<CardCostRecord> Records,
    IReadOnlyList<CardCostRecord> Reviews,
    decimal ReviewsCostUsd,
    IReadOnlyList<CardCostNeighbour> Compared,
    int ComparedDays);

/// <summary>
/// What counting continued conversations once changed in the range: the cards
/// with a reduced record, what those records counted before, and its share of
/// the cost the same cards and projects had without the rule.
/// </summary>
public sealed record ContinuedConversationEffect(
    int Cards, int Records, decimal RemovedCostUsd, double? ShareOfCost);
