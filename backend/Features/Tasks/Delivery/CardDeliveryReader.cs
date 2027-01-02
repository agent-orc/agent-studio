using AgentStudio.Deploy;
using AgentStudio.Integration;
using AgentStudio.Review;
using AgentStudio.Runner;

namespace AgentStudio.Tasks;

/// <summary>
/// AGT-5864: reads the delivery of one card from its own files, the deploy records and the published
/// state of the installation. It starts no Git process and calls no model.
/// </summary>
public sealed class CardDeliveryReader(TaskScannerService scanner, TimelineLog timeline, PipelineExecutionLog pipelines,
    AttemptAuthorityService attempts, DeployRecordStore deploys, InstanceDeployService installation,
    DeployService projectDeploys, PostMergeRunStore postMerge, ProjectSettingsService settings, TimeProvider clock)
{
    internal sealed record LaneFacts(CardDeliveryLane Lane, IReadOnlyList<DateTimeOffset> Merges, IReadOnlyList<MergeStop> Stops);

    /// <summary>The events of a card and of its repair cards, and the merge that carries the delivery.</summary>
    internal sealed record Way(LaneFacts Own, IReadOnlyList<(TaskInfo Card, LaneFacts Facts)> Repairs, CardDeliveryMerge? Merge);

    /// <param name="integration">The published Git verdict of the card; null before the first Git read.</param>
    internal Way ReadWay(TaskInfo card, TaskIntegrationStatus? integration) => ReadWay(card, timeline.ReadAll(card.FolderPath), integration);

    private Way ReadWay(TaskInfo card, IReadOnlyList<TimelineEvent> ledger, TaskIntegrationStatus? integration)
    {
        var own = Lane(card, ledger, repair: false);
        var repairs = new IntegrationConflictOwnership(scanner).RepairsOf(card)
            .Select(link => (link.Card, link.Published, Facts: Lane(link.Card, timeline.ReadAll(link.Card.FolderPath), repair: true)))
            .ToArray();
        var merge = CardDeliveryPolicy.Merge(integration, own.Lane.Attempts.LastOrDefault()?.StartedAt,
            own.Lane.Stops.LastOrDefault()?.At, own.Merges,
            repairs.Select(repair => (repair.Facts.Lane.Key, repair.Published, repair.Facts.Merges)).ToArray());
        return new(own, repairs.Select(repair => (repair.Card, repair.Facts)).ToArray(), merge);
    }

    /// <param name="integration">The published Git verdict of the card; null before the first Git read.</param>
    internal CardDeliveryResponse Read(TaskInfo card, string projectId, TaskIntegrationStatus? integration)
    {
        var ledger = timeline.ReadAll(card.FolderPath);
        var (own, repairs, merge) = ReadWay(card, ledger, integration);
        var lanes = repairs.Select(repair => repair.Facts.Lane).Prepend(own.Lane).ToArray();
        var document = TaskModes.IsReadOnly(card.Mode);

        CardDeliveryCheck? check = null;
        CardDeliveryDeploys? shown = null;
        if (!document)
        {
            var runs = postMerge.Read(projectId);
            var isInstallation = installation.IsSource(card.ProjectName);
            var records = Records(card.ProjectName, projectId, isInstallation);
            var keys = new[] { card.Key ?? card.Id, merge?.ThroughKey }.OfType<string>().ToArray();
            check = CardDeliveryPolicy.Check(merge, integration?.FullCheck, runs,
                CardDeliveryPolicy.LiveDeploy(keys, merge, records),
                runs.Runs.Count > 0 || runs.ActiveRun is not null
                    || records.Any(record => FullCheckEvidence.DeployStep(record) is not null));
            if (isInstallation || records.Length > 0)
                shown = CardDeliveryPolicy.Deploys(keys, merge, First(lanes), records, runs,
                    isInstallation ? Installation(card.ProjectName) : null);
        }
        return new(document, TaskIntegrationBranch.Name(integration?.IntegrationBranch
                ?? settings.Get(card.ProjectName).IntegrationBranch),
            DeliveredAt(card, ledger), integration?.Status, merge, check, lanes, shown);
    }

    private LaneFacts Lane(TaskInfo card, IReadOnlyList<TimelineEvent> ledger, bool repair)
    {
        var key = card.Key ?? card.Id;
        var authority = attempts.GetTaskProjection(TaskIdentity.AuthorityKey(card), includeArchived: true);
        var runs = RunTimelineBuilder.Build(TaskSessionLog.ReadSessionEventsInFolder(card.FolderPath), [],
            clock.GetUtcNow().UtcDateTime, new RunTimelineFallbackContext(authority.RunAttempts, ledger,
                card.State == TaskStates.Progress)).Runs;
        var identity = ReviewSubjectStore.Read(card.FolderPath)?.TaskKey is { Length: > 0 } stored ? stored : card.TaskKey;
        var stops = MergeStopLog.Read(ledger, pipelines.Read(card.FolderPath), key, (branch, delivery, tip) =>
            IntegrationConflictLedger.Default.ReadCollision(card.ProjectName, identity, branch, delivery, tip)?
                .Files.SelectMany(file => file.CardKeys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        return new(new CardDeliveryLane(key, card.Title, repair,
                runs.Select((run, index) => new CardDeliveryAttempt(index + 1, Utc(run.StartedAt),
                    run.EndedAt is { } end ? Utc(end) : null, run.Status)).ToArray(),
                Reviews(card, ledger, authority.CurrentReviewAttempt?.AttemptId),
                stops.Select(stop => new CardDeliveryStop(stop.At, stop.DeliverySha, stop.DevelopSha, stop.Files,
                    stop.ChangedBy?.Take(CardDeliveryStop.MaxCards).ToArray(),
                    Math.Max(0, (stop.ChangedBy?.Count ?? 0) - CardDeliveryStop.MaxCards))).ToArray()),
            ledger.Where(row => row.Kind == TimelineEventKinds.IntegrationSucceeded).Select(row => Utc(row.Ts)).Order().ToArray(),
            stops);
    }

    private static IReadOnlyList<CardDeliveryReview> Reviews(TaskInfo card, IReadOnlyList<TimelineEvent> ledger, string? currentAttempt)
        => CardDeliveryPolicy.Reviews(card.State, currentAttempt,
            ledger.Where(row => row.Kind == TimelineEventKinds.ReviewAttemptClaimed && row.RunId is not null)
                .GroupBy(row => row.RunId!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => Utc(group.Min(row => row.Ts)), StringComparer.Ordinal),
            ReviewProjectionReader.Read(card, [], null).Attempts.Select(report => (report.AttemptId,
                report.ReceivedAt is { } end ? Utc(end) : (DateTimeOffset?)null, (string?)report.Outcome)).ToArray());

    private static DateTimeOffset? DeliveredAt(TaskInfo card, IReadOnlyList<TimelineEvent> ledger)
        => CardDeliveryPolicy.DeliveredAt(card.State, ReviewSubjectStore.Read(card.FolderPath)?.CompletedAtUtc,
            ledger.Where(row => row.Kind == TimelineEventKinds.LaneChanged
                    && row.Details?.GetValueOrDefault("from") == TaskStates.Progress
                    && row.Details.GetValueOrDefault("to") is TaskStates.AutoReview or TaskStates.HumanReview)
                .Select(row => (DateTimeOffset?)Utc(row.Ts)).LastOrDefault());

    private CardDeliveryInstallation? Installation(string project)
    {
        if (installation.Overlay(project) is not { } overlay) return null;
        var since = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        foreach (var release in overlay.LiveReleases) since[release.CommitSha] = Utc(overlay.LiveSince[release.Id]);
        return new(overlay.NotLiveYet?.Select(item => item.Key).ToArray(), overlay.LiveCardReleases.Keys.ToArray(),
            overlay.LiveRelease is { } live ? Utc(overlay.LiveSince[live.Id]) : null, since);
    }

    private DeployRecord[] Records(string project, string projectId, bool isInstallation)
    {
        var records = deploys.Records().Where(record => record.Project is null ? isInstallation
            : record.Project.Equals(project, StringComparison.OrdinalIgnoreCase)
                || record.Project.Equals(projectId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (records.All(record => record.EnvironmentId is null)) return records;
        var production = projectDeploys.ProductionEnvironments(project);
        return records.Where(record => record.EnvironmentId is null || production.Contains(record.EnvironmentId)).ToArray();
    }

    private static DateTimeOffset? First(IEnumerable<CardDeliveryLane> lanes)
        => lanes.SelectMany(lane => lane.Attempts.Select(attempt => (DateTimeOffset?)attempt.StartedAt)
            .Concat(lane.Reviews.Select(review => review.StartedAt ?? review.EndedAt))
            .Concat(lane.Stops.Select(stop => (DateTimeOffset?)stop.At))).Min();

    private static DateTimeOffset Utc(DateTime value)
        => new(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
