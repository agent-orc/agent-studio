using AgentStudio.OrchestrationDecisions;
using AgentStudio.Review;
using AgentStudio.Runner;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentStudio.Integration;

/// <summary>
/// AGT-5878: reads the facts of <see cref="MergeRoundDependencyPolicy"/> beside a
/// card and records a merge round that started although a dependency is open.
/// </summary>
internal static class MergeRoundDependencies
{
    private static readonly TimelineLog Timeline = new(NullLogger<TimelineLog>.Instance);

    /// <summary>
    /// True when open dependencies do not hold this card. The first check is the
    /// receipt, so a card without a conflict costs one file probe.
    /// </summary>
    internal static bool AreWaived(TaskInfo card)
    {
        if (card.State != TaskStates.Ready || card.References.DependsOn.Count == 0
            || !IntegrationConflictRecovery.HasReceipt(card.FolderPath)
            || IntegrationConflictRecovery.ReadReservation(card) is not { } receipt)
            return false;

        var review = ReviewVerificationStore.Read(card.FolderPath);
        return MonolithTransitionAdapter.MergeRoundStartsWithOpenDependencies(new(
            card.State,
            IntegrationConflictRecovery.HasActiveConflictRound(card, Timeline),
            receipt.DeliverySha,
            review?.ResultSha,
            review?.Outcome,
            IsPersonContinuation(card.PendingIntent),
            ReturnedForIntegration(card.FolderPath)));
    }

    /// <summary>
    /// Appends one timeline row that names the open dependencies of a claimed merge
    /// round. Other claims append nothing. <paramref name="ready"/> is the card as
    /// it was in Ready, before the claim moved it.
    /// </summary>
    internal static void RecordStart(TimelineLog timeline, string folder, TaskInfo ready,
        TaskReferenceIndex references, IReadOnlyDictionary<string, TaskIntegrationStatus>? integration,
        string? targetBranch, string? runId)
    {
        if (!ready.MergeRoundWaivesDependencies) return;
        var open = references.EvaluateWaitsOn(ready, integration, targetBranch).Items
            .Where(item => item.FulfillmentRule == WaitsOnEvaluator.MergeRoundRule)
            .ToArray();
        if (open.Length == 0) return;

        var named = string.Join(", ", open.Select(item => $"{item.Key} ({item.TargetState ?? "not found"})"));
        timeline.Append(folder, TimelineEventKinds.MergeRoundStartedWithOpenDependency, TimelineActors.System,
            $"The merge round started although a dependency is open: {named}.",
            runId: runId,
            details: new Dictionary<string, string>
            {
                ["dependencies"] = string.Join(",", open.Select(item => item.Key)),
                ["reason"] = "The reviewed delivery only has to be merged again.",
            });
    }

    private static bool IsPersonContinuation(PendingIntent? intent)
        => intent is not null && (!string.IsNullOrWhiteSpace(intent.Author)
            || intent.SavedReason is FollowUpQueueReasons.ProjectBusy or FollowUpQueueReasons.LaneNotRunnable
                or FollowUpQueueReasons.DeliveryUnderReview or FollowUpQueueReasons.RemoteExecution);

    private static bool ReturnedForIntegration(string folder)
        => Timeline.ReadAll(folder).LastOrDefault(row => row.Kind == TimelineEventKinds.LaneChanged)
            ?.Details?.GetValueOrDefault(LaneChangeCauses.DetailQualifierKey) == LaneChangeCauses.DetailWaitingForIntegration;
}
