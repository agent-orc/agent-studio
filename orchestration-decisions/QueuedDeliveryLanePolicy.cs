namespace AgentStudio.OrchestrationDecisions;

/// <summary>AGT-5487: what the integration lane does with a queued delivery, judged by the lane of its card.</summary>
public enum QueuedDeliveryLaneAction
{
    /// <summary>The card is where its delivery is owed; the delivery may start and may be published.</summary>
    Integrate,

    /// <summary>A person or an operator took the card out; the delivery leaves the queue without a failure.</summary>
    Withdraw,

    /// <summary>The engine moved the card, or another delivery replaced this one.</summary>
    Supersede,
}

/// <param name="CardLane">The lane of the card now, or null when the card no longer exists.</param>
/// <param name="CatalogRetrySourceLane">The lane a catalog retry was asked from, when the delivery is one.</param>
/// <param name="ReviewedDeliveryCurrent">The review that earned this integration still names the card's current delivery.</param>
/// <param name="LeftByPersonOrOperator">The last move out of the expected lane was made by a person or an operator.</param>
public sealed record QueuedDeliveryLaneFacts(
    string? CardLane, string? CatalogRetrySourceLane, bool ReviewedDeliveryCurrent, bool LeftByPersonOrOperator);

/// <summary>
/// The lane rule of the integration queue. A delivery is owed only while its
/// card is in Auto Review, or in the lane a catalog retry was asked from.
/// </summary>
public static class QueuedDeliveryLanePolicy
{
    public static string ExpectedLane(string? catalogRetrySourceLane)
        => catalogRetrySourceLane ?? TaskStates.AutoReview;

    public static QueuedDeliveryLaneAction Decide(QueuedDeliveryLaneFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (string.Equals(facts.CardLane, ExpectedLane(facts.CatalogRetrySourceLane), StringComparison.Ordinal))
            return facts.ReviewedDeliveryCurrent
                ? QueuedDeliveryLaneAction.Integrate : QueuedDeliveryLaneAction.Supersede;
        return facts.CardLane is not null && facts.LeftByPersonOrOperator
            ? QueuedDeliveryLaneAction.Withdraw : QueuedDeliveryLaneAction.Supersede;
    }
}
