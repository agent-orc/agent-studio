using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Integration;

/// <param name="Folder">The card's folder after the move.</param>
/// <param name="From">The lane the delivery was owed in.</param>
/// <param name="To">The lane the card was moved to.</param>
/// <param name="Actor">The person or operator who moved the card.</param>
/// <param name="Reason">Plain text for the timeline, the lane row and the integration result.</param>
public sealed record DeliveryWithdrawal(string Folder, string From, string To, string Actor, string Reason);

/// <summary>
/// AGT-5487: ties a queued delivery to the lane of its card. The coordinator
/// asks before a delivery starts, the merge runner asks again at the moment of
/// publication, and the move of the card asks whether the publication has
/// started. The last two are ordered by the project's lane mutex: a move that
/// wrote its lane first stops the publication, a publication that recorded its
/// start first is told to the person who moves the card.
/// </summary>
public sealed class DeliveryLaneRule(TaskScannerService scanner, TimelineLog timeline, TaskStateMachine? states = null)
{
    /// <summary>Lane row written under the lane mutex directly before a delivery is published.</summary>
    public const string PublicationStartedEvent = "publication-started";

    /// <summary>Outcome of the <c>ejected</c> lane row of a delivery whose card was moved out.</summary>
    public const string WithdrawnOutcome = "Withdrawn";

    /// <summary>The answer to a move that comes after the publication of the card's delivery started.</summary>
    public const string AlreadyMergingNotice =
        "This delivery is already being merged into develop. Moving the card does not stop it.";

    /// <summary>
    /// The move that took the card out of its delivery lane, or null while the
    /// delivery is still owed there or when the engine moved the card.
    /// </summary>
    public DeliveryWithdrawal? Withdrawal(RemoteDeliveryIntegrationRequest request)
    {
        using var lane = LockLane(request);
        return ReadCard(request) is { } card ? Withdrawal(request, card) : null;
    }

    private DeliveryWithdrawal? Withdrawal(RemoteDeliveryIntegrationRequest request, TaskInfo card)
    {
        var expected = MonolithTransitionAdapter.QueuedDeliveryExpectedLane(request.CatalogRetrySourceLane);
        if (string.Equals(card.State, expected, StringComparison.Ordinal)) return null;
        var exit = timeline.ReadAll(card.FolderPath).LastOrDefault(row => row.Kind == TimelineEventKinds.LaneChanged
            && string.Equals(row.Details?.GetValueOrDefault("from"), expected, StringComparison.Ordinal));
        var action = MonolithTransitionAdapter.QueuedDeliveryLane(new QueuedDeliveryLaneFacts(
            card.State, request.CatalogRetrySourceLane, ReviewedDeliveryCurrent: true,
            LeftByPersonOrOperator: IsPersonOrOperator(exit?.Actor)));
        if (action != QueuedDeliveryLaneAction.Withdraw) return null;
        var to = exit!.Details!.GetValueOrDefault("to") ?? card.State;
        return new DeliveryWithdrawal(card.FolderPath, expected, to, exit.Actor,
            $"The card moved from {expected} to {to} before its delivery was merged. "
            + $"The delivery was not merged into {TaskIntegrationBranch.Name(request.IntegrationBranch)}.");
    }

    /// <summary>The one timeline entry of a withdrawn delivery.</summary>
    public void Record(RemoteDeliveryIntegrationRequest request, DeliveryWithdrawal withdrawal)
        => timeline.Append(withdrawal.Folder, TimelineEventKinds.IntegrationWithdrawn, TimelineActors.System,
            withdrawal.Reason,
            details: new Dictionary<string, string>
            {
                ["from"] = withdrawal.From,
                ["to"] = withdrawal.To,
                ["movedBy"] = withdrawal.Actor,
                ["integrationBranch"] = request.IntegrationBranch,
                ["stage"] = RemoteDeliveryIntegrationCoordinator.PreHumanReviewStage,
            });

    /// <summary>
    /// The last check before the push, under the project's lane mutex. True
    /// records the start, so every later move of the card reads it; false means
    /// the card left its lane first and nothing may be published.
    /// </summary>
    public bool TryStartPublication(RemoteDeliveryIntegrationRequest request, string? approvedSha)
    {
        using var lane = LockLane(request);
        if (ReadCard(request) is not { } card || !HoldsLane(request, card)) return false;
        IntegrationLaneEvents.Append(card.FolderPath, request.Project, request.JobId, PublicationStartedEvent,
            receipt: approvedSha);
        return true;
    }

    /// <summary>True while the card is in the lane its delivery is owed in, read past every cache.</summary>
    public bool HoldsLane(RemoteDeliveryIntegrationRequest request)
        => ReadCard(request) is { } card && HoldsLane(request, card);

    internal static bool HoldsLane(RemoteDeliveryIntegrationRequest request, TaskInfo card)
        => string.Equals(card.State, MonolithTransitionAdapter.QueuedDeliveryExpectedLane(request.CatalogRetrySourceLane),
            StringComparison.Ordinal);

    /// <summary>
    /// The notice a person or an operator gets for moving a card whose delivery
    /// is being published or already is. Read after the lane write; null for
    /// every other move, for the engine's own moves and for the acceptance of
    /// a delivery in Human Review, which does not try to stop anything. Any
    /// other move out of Human Review is told about the merge that brought the
    /// card there.
    /// </summary>
    public static string? MoveNotice(
        TaskInfo before, string targetLane, string? actor, string folder, TimelineLog? timeline)
        => string.Equals(before.State, targetLane, StringComparison.Ordinal)
            || before.State == TaskStates.HumanReview && targetLane == TaskStates.Completed
            || !IsPersonOrOperator(actor)
            || !PublicationStarted(IntegrationLaneEvents.Read(folder), DeliveryVisitStart(before, folder, timeline))
                ? null : AlreadyMergingNotice;

    // The engine moves a merged card on to Human Review, so its delivery belongs
    // to the visit to Auto Review before that. A card without a recorded entry
    // has had one visit.
    private static DateTime DeliveryVisitStart(TaskInfo before, string folder, TimelineLog? timeline)
        => before.State != TaskStates.HumanReview || timeline is null ? before.EnteredLaneAt
            : timeline.ReadAll(folder).LastOrDefault(row => row.Kind == TimelineEventKinds.LaneChanged
                && row.Ts <= before.EnteredLaneAt
                && row.Details?.GetValueOrDefault("to") == TaskStates.AutoReview)?.Ts ?? DateTime.MinValue;

    /// <summary>
    /// Whether the last integration of this lane visit reached its publication.
    /// A refused push, a new attempt or a new queue entry takes the start back.
    /// </summary>
    internal static bool PublicationStarted(IReadOnlyList<IntegrationLaneEvent> events, DateTime enteredLaneAtUtc)
    {
        for (var index = events.Count - 1; index >= 0; index--)
        {
            var row = events[index];
            if (row.AtUtc.UtcDateTime < enteredLaneAtUtc) return false;
            switch (row.Kind)
            {
                case PublicationStartedEvent or "publication-queued" or "published" or "ready-to-publish":
                    return true;
                case "enqueued" or "agent-round-re-entry" or "dequeued" or "integration-cycle" or "held" or "ejected":
                    return false;
            }
        }
        return false;
    }

    /// <summary>
    /// True when the delivery's last pass through the lane ended because its
    /// card was moved out. The next queue entry ends that state.
    /// </summary>
    public static bool LastWithdrawn(string folder)
        => IntegrationLaneEvents.Read(folder).LastOrDefault(row =>
                row.Kind is "enqueued" or "agent-round-re-entry" or "ready-to-publish" or "published"
                || row.Kind == "ejected" && row.Outcome != "Superseded")
            is { Kind: "ejected", Outcome: WithdrawnOutcome };

    private static bool IsPersonOrOperator(string? actor)
        => TimelineActors.IsHuman(actor) || TimelineActors.IsOperatorAgent(actor)
            || TimelineActors.IsTeamMember(actor) || TimelineActors.IsServiceAccount(actor);

    // A lock that cannot be taken in time only loses the ordering, as it does for the lane writers.
    private IDisposable? LockLane(RemoteDeliveryIntegrationRequest request)
        => string.IsNullOrWhiteSpace(request.WatchPath) ? null : states?.TryAcquireLaneMutation(request.WatchPath);

    private TaskInfo? ReadCard(RemoteDeliveryIntegrationRequest request)
    {
        var card = states is null
            ? scanner.FindJob(request.JobId, request.WatchPath)
            : states.FindJobForLaneMutation(request.JobId, request.WatchPath);
        return card is null ? null : scanner.ScanJobFolder(card.FolderPath,
            new WatchPathEntry { Name = card.ProjectName, Path = card.WatchPath }, card.State, bypassMemo: true);
    }
}
