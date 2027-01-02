namespace AgentStudio.Tasks;

/// <summary>
/// AGT-5864: where the change of one card is, how it got there and with which deploy it goes
/// live. Every value is recorded; null means that no record holds it.
/// </summary>
public sealed record CardDeliveryResponse(
    bool Document,
    string IntegrationBranch,
    /// <summary>When the current delivery was handed in; null while the card has none.</summary>
    DateTimeOffset? DeliveredAt,
    /// <summary>The <c>integration.status</c> of the card, or null before the first Git read.</summary>
    string? IntegrationStatus,
    CardDeliveryMerge? Merge,
    /// <summary>Null when the project has no full check.</summary>
    CardDeliveryCheck? FullCheck,
    /// <summary>The card itself first, then its repair cards.</summary>
    IReadOnlyList<CardDeliveryLane> Lanes,
    /// <summary>Null when the project records no deploys.</summary>
    CardDeliveryDeploys? Deploys);

/// <summary>The integration that carries the card.</summary>
/// <param name="ThroughKey">The repair card that brought the change, or null when the card brought it itself.</param>
public sealed record CardDeliveryMerge(DateTimeOffset? At, string? Sha, string? ThroughKey);

/// <param name="State"><c>green</c>, <c>red</c>, <c>running</c> or <c>waiting</c>.</param>
public sealed record CardDeliveryCheck(string State, DateTimeOffset? At);

/// <summary>The events of one card: this card or a card that repairs its delivery.</summary>
public sealed record CardDeliveryLane(string Key, string Title, bool Repair,
    IReadOnlyList<CardDeliveryAttempt> Attempts, IReadOnlyList<CardDeliveryReview> Reviews,
    IReadOnlyList<CardDeliveryStop> Stops);

/// <param name="EndedAt">Null while the attempt runs, or when no record closed it.</param>
public sealed record CardDeliveryAttempt(int Number, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, string Status);

/// <param name="StartedAt">When a host took the review; null for a review without a claim record.</param>
/// <param name="EndedAt">When the report arrived; null while the review runs.</param>
public sealed record CardDeliveryReview(int Number, DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, string? Outcome);

/// <param name="Files">Null when the record does not hold them.</param>
/// <param name="ChangedBy">At most <see cref="MaxCards"/> keys of cards that changed these files; null when unknown.</param>
/// <param name="MoreCards">How many further cards changed them.</param>
public sealed record CardDeliveryStop(DateTimeOffset At, string? DeliverySha, string? DevelopSha,
    IReadOnlyList<string>? Files, IReadOnlyList<string>? ChangedBy, int MoreCards)
{
    public const int MaxCards = 6;
}

/// <param name="LiveId">The deploy that took the card live; null when no record names it.</param>
/// <param name="Live">Whether production runs the card.</param>
/// <param name="Next">What the next deploy brings; null once the card is live.</param>
/// <param name="Items">Newest first: the deploys since the first event of the card, and the last four.</param>
public sealed record CardDeliveryDeploys(bool Live, string? LiveId, CardDeliveryNextDeploy? Next,
    IReadOnlyList<CardDeliveryDeploy> Items);

/// <param name="Waiting">Changes on the integration branch that no deploy brought yet; null when unknown.</param>
public sealed record CardDeliveryNextDeploy(bool ContainsCard, int? Waiting);

/// <param name="Name">The deploy number when the reporter uses one, else the version or the short commit.</param>
/// <param name="LiveSince">Null for a deploy that was rolled back.</param>
/// <param name="Cards">How many cards the deploy brought; null when its range could not be read.</param>
/// <param name="FullCheck"><c>green</c>, <c>red</c>, <c>running</c> or null when no check is recorded.</param>
/// <param name="SwitchSeconds">Measured time without an answer during the switch.</param>
public sealed record CardDeliveryDeploy(string Id, string Name, DateTimeOffset StartedAt, DateTimeOffset? LiveSince,
    string Outcome, int? Cards, string? FullCheck, int? SwitchSeconds, bool ContainsCard);
