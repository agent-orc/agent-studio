using AgentStudio.OrchestrationDecisions;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>The newest integration round a card's timeline records, with what happened since.</summary>
internal sealed record QueuedIntegrationRound(TimelineEvent Queued, DateTime SinceUtc, bool TakenBack, bool RunStarted)
{
    public string? DeliverySha => Queued.Details?.GetValueOrDefault("resultSha");
    public string? PromptSha256 => Queued.Details?.GetValueOrDefault(IntegrationRecoveryBudget.HandoffPromptKey);
}

/// <summary>AGT-5876: reads the facts of a queued round from records already in memory.</summary>
internal static class IntegrationRoundFacts
{
    /// <summary>
    /// The queued row follows the move into Ready, and a runner can claim the
    /// card between the two, so the search for a run starts at that move.
    /// </summary>
    internal static QueuedIntegrationRound? LatestRound(IReadOnlyList<TimelineEvent> timeline)
    {
        var rows = timeline.ToList();
        var queued = rows.FindLastIndex(row => row.Kind == TimelineEventKinds.IntegrationRecoveryQueued);
        if (queued < 0) return null;
        var entry = rows.FindLastIndex(queued, row => row.Kind == TimelineEventKinds.LaneChanged
            && row.Details?.GetValueOrDefault("to") == TaskStates.Ready
            && row.Details.GetValueOrDefault(LaneChangeCauses.DetailKey) == LaneChangeCauses.IntegrationRecovery);
        var start = entry < 0 ? queued : entry;
        var since = rows.Skip(start + 1).ToList();
        return new(rows[queued], rows[start].Ts,
            TakenBack: since.Any(row => row.Kind == TimelineEventKinds.IntegrationRoundTakenBack),
            RunStarted: since.Any(row => row.Kind == TimelineEventKinds.AgentRunStarted
                || row.Kind == TimelineEventKinds.LaneChanged && row.Details?.GetValueOrDefault("to") == TaskStates.Progress));
    }

    /// <summary>The commit on the integration branch that carries this delivery, or null.</summary>
    internal static string? IntegrationCommit(IReadOnlyList<TaskCommitInfo> commits, string deliverySha,
        TaskIntegrationStatus status, IReadOnlySet<string> contained)
    {
        if (commits.FirstOrDefault(commit => Same(commit.Sha, deliverySha)) is not { } delivery) return null;
        var current = commits.Max(commit => commit.DeliveryGeneration ?? 0);
        if ((delivery.DeliveryGeneration ?? 0) != current) return null;
        return delivery.SupersededBySha is { } published && contained.Contains(published) ? published
            : status.PublishedResultShas.FirstOrDefault()
                ?? (contained.Contains(deliverySha) ? deliverySha : null);
    }

    internal static bool Same(string? left, string? right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Takes back what queueing an integration round wrote, for a delivery that Git
/// proves is on the integration branch: the waiting follow-up with its start
/// base, the recorded conflict, the review subject the round set aside, and the
/// <c>next-attempt</c> marks. The timeline event is written last and marks the
/// round as taken back; an interrupted repair runs again on the next move.
/// </summary>
internal sealed class IntegrationRoundTakeBack(
    TaskIntegrationStatusService integration,
    TaskMutationService mutations,
    TimelineLog timeline,
    AttemptAuthorityService? authority,
    ILogger logger)
{
    internal sealed record Plan(TaskIntegrationStatus Status, QueuedIntegrationRound Round,
        string DeliverySha, string IntegrationSha, IReadOnlySet<string> Contained);

    /// <summary>Reads only. Null leaves the records and the ordinary lane rule in place.</summary>
    internal Plan? Prepare(TaskInfo card, string targetState, string? actor, bool revoke)
    {
        var facts = new QueuedRoundMoveFacts(card.State, targetState, TimelineActors.IsOperator(actor), revoke,
            RoundWaiting: true, RunSinceQueued: false);
        // Most moves ask for nothing here; they need no timeline read.
        if (MonolithTransitionAdapter.QueuedRoundMove(facts) == QueuedRoundMoveAction.KeepNotRequested) return null;

        var round = IntegrationRoundFacts.LatestRound(timeline.ReadAll(card.FolderPath));
        var run = authority?.GetTaskProjection(TaskIdentity.AuthorityKey(card)).CurrentRunAttempt;
        facts = facts with
        {
            RoundWaiting = round is { TakenBack: false } && ReviewSubjectStore.IsValidResultSha(round.DeliverySha),
            RunSinceQueued = round is not null && (round.RunStarted || run is not null
                && (run.State == AttemptLifecycleState.Leased || run.CreatedAt > round.SinceUtc)),
        };
        if (MonolithTransitionAdapter.QueuedRoundMove(facts) != QueuedRoundMoveAction.CheckDelivery) return null;

        // Judge the card with the chain the repair leaves behind.
        var commits = DeliveryGenerationPolicy.WithPublishedGeneration(card.Commits).ToList();
        var status = integration.BuildForCompletion(card with { Commits = commits });
        var contained = status.Repositories.SelectMany(repository => repository.Commits)
            .Where(commit => commit.OnIntegrationBranch).Select(commit => commit.Sha)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sha = status.Status == IntegrationStatuses.Integrated
            ? IntegrationRoundFacts.IntegrationCommit(commits, round!.DeliverySha!, status, contained) : null;
        return MonolithTransitionAdapter.QueuedRoundMove(facts with { DeliveryIntegrated = sha is not null })
            == QueuedRoundMoveAction.TakeBack ? new(status, round!, round!.DeliverySha!, sha!, contained) : null;
    }

    /// <summary>Applies the plan under the caller's lane lock. Returns the reason when a write failed.</summary>
    internal string? Apply(TaskInfo card, Plan plan, string actor)
    {
        try
        {
            if (!mutations.DiscardPendingIntentWhen(card.FolderPath, intent => IsRoundIntent(intent, plan))) return Failed("the waiting follow-up");
            if (ContinuationBaseStore.Read(card.FolderPath) is { } start
                && IntegrationRoundFacts.Same(start.CommitSha, plan.DeliverySha)
                && !ContinuationBaseStore.TryClearWhen(card.FolderPath, start)) return Failed("the start base of the round");
            if (IntegrationRoundFacts.Same(
                    SessionContinuationLedgerStore.PeekDelta(card.FolderPath)?.DeliverySha, plan.DeliverySha))
                SessionContinuationLedgerStore.ConsumeDelta(card.FolderPath);
            if (!IntegrationConflictRecovery.Forget(card.FolderPath, plan.DeliverySha)) return Failed("the recorded conflict");
            ReviewSubjectStore.RestoreInvalidated(card.FolderPath, plan.DeliverySha);
            if (!mutations.AdoptPublishedGenerationOnFolder(card.FolderPath)) return Failed("the delivery generation");
            if (!mutations.ResolvePendingSupersessionOnFolder(card.FolderPath,
                    commit => plan.Contained.Contains(commit.Sha)).Succeeded) return Failed("the next-attempt mark");

            var queuedAt = plan.Round.Queued.Ts.ToString("O");
            if (!timeline.Append(card.FolderPath, new TimelineEvent
                {
                    Ts = DateTime.UtcNow,
                    Kind = TimelineEventKinds.IntegrationRoundTakenBack,
                    Actor = actor,
                    Summary = $"Took back the queued integration round. The delivery is already on {plan.Status.IntegrationBranch} "
                        + $"with integration commit {plan.IntegrationSha}.",
                    Details = new()
                    {
                        ["integrationSha"] = plan.IntegrationSha,
                        ["resultSha"] = plan.DeliverySha,
                        ["integrationBranch"] = plan.Status.IntegrationBranch,
                        ["roundQueuedAt"] = queuedAt,
                    },
                }, row => row.Kind == TimelineEventKinds.IntegrationRoundTakenBack
                    && row.Details?.GetValueOrDefault("roundQueuedAt") == queuedAt)) return Failed("the timeline event");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            logger.LogError(ex, "integration-round-take-back-failed job={JobId}", card.Id);
            return Failed("a record of the round");
        }

        static string Failed(string record)
            => $"The queued integration round could not be taken back: {record} could not be updated. Retry the move.";
    }

    // A follow-up that an operator saved after the round replaced it is theirs.
    private static bool IsRoundIntent(PendingIntent intent, Plan plan)
        => plan.Round.PromptSha256 is { Length: > 0 } hash
            ? IntegrationRoundFacts.Same(FollowUpPromptDigest.Compute(intent.Prompt), hash)
            // A queued row recovered after a restart carries no prompt hash.
            : string.IsNullOrWhiteSpace(intent.Author)
                && intent.Prompt.Contains(plan.DeliverySha, StringComparison.OrdinalIgnoreCase);
}
