
using AgentStudio.OrchestrationDecisions;

namespace AgentStudio.Tasks;

/// <summary>
/// F35: applies a per-project lane sort strategy to a flat list of jobs that
/// may span multiple projects. The kanban grouped endpoint mixes projects
/// inside one lane, so we group by project, sort each project's jobs using
/// the strategy resolved from that project's <see cref="ProjectSettings"/>,
/// and concatenate the groups in alphabetical project order for a stable
/// global result. Pure function; called from <c>/api/tasks/grouped</c>.
/// </summary>
public static class LaneSortApplier
{
    public static IEnumerable<TaskInfo> Sort(
        IEnumerable<TaskInfo> jobs,
        string lane,
        Func<string, ProjectSettings> settingsResolver,
        Func<string, AgentStudio.OrchestrationDecisions.DispatchPlan?>? planResolver = null)
    {
        var byProject = jobs.GroupBy(j => j.ProjectName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

        var result = new List<TaskInfo>();
        foreach (var group in byProject)
        {
            var settings = settingsResolver(group.Key);
            var strategy = LaneSortStrategies.Resolve(settings, lane);
            var comparer = LaneSortStrategies.GetComparer(strategy);
            var sorted = group.ToList();
            sorted.Sort(comparer);
            var plan = lane == TaskStates.Ready && settings.DispatchMode == "live" ? planResolver?.Invoke(group.Key) : null;
            if (plan is not null)
            {
                var positions = plan.Order.ToDictionary(e => e.CardKey, e => e.Position, StringComparer.OrdinalIgnoreCase);
                sorted = sorted.OrderBy(c => positions.GetValueOrDefault(c.Key ?? c.TaskKey, int.MaxValue)).ToList();
            }
            result.AddRange(sorted);
        }
        return lane is TaskStates.HumanReview or TaskStates.Escalated
            ? result.OrderByDescending(job => job.TransitiveWaiters?.Count ?? 0)
            : result;
    }

    /// <summary>
    /// AGT-3587: cross-project pickup order for the remote claim. Each
    /// project's Ready cards keep the order the board shows and the local
    /// runner uses (<see cref="Sort"/>), so a project's top card is always its
    /// next card. Across projects the cards interleave by their position in
    /// their own queue, then by <c>order</c> and creation time, so every
    /// project's head is offered before any project's second card.
    /// </summary>
    public static IReadOnlyList<TaskInfo> PickupOrder(
        IEnumerable<TaskInfo> jobs,
        Func<string, ProjectSettings> settingsResolver,
        Func<string, AgentStudio.OrchestrationDecisions.DispatchPlan?>? planResolver = null)
    {
        return jobs.GroupBy(j => j.ProjectName, StringComparer.OrdinalIgnoreCase)
            .SelectMany(group => Sort(group, TaskStates.Ready, settingsResolver, planResolver)
                .Select((job, rank) => (Job: job, Rank: rank)))
            .OrderBy(item => item.Rank)
            .ThenBy(item => item.Job.Order)
            .ThenBy(item => item.Job.CreatedAt)
            .Select(item => item.Job)
            .ToList();
    }

    /// <summary>
    /// AGT-4775: the Ready queue as the remote claim offers it, for reading
    /// only. It is <see cref="PickupOrder"/> over the Ready cards. A live
    /// project's claim plans its order afresh on every claim; this view
    /// applies the plan's order rule
    /// (<c>DispatchPlanPolicy.CompareOrder</c>)
    /// to the current cards instead of the last stored plan, which can lack a
    /// card that entered Ready after it.
    /// </summary>
    public static IReadOnlyList<TaskInfo> ReadyQueue(
        IEnumerable<TaskInfo> jobs,
        Func<string, ProjectSettings> settingsResolver,
        IReadOnlyList<QuotaOrderHint>? quotaOrderHints = null,
        IReadOnlyList<QuotaHold>? quotaHolds = null,
        DateTimeOffset? now = null)
    {
        var ready = jobs.Where(job => job.State == TaskStates.Ready).ToList();
        return PickupOrder(ready, settingsResolver, project => settingsResolver(project).DispatchMode == "live"
            ? PlannedOrder(project, ready.Where(job => string.Equals(job.ProjectName, project, StringComparison.OrdinalIgnoreCase)),
                quotaOrderHints, quotaHolds, now ?? DateTimeOffset.UtcNow)
            : null);
    }

    private static DispatchPlan PlannedOrder(string project, IEnumerable<TaskInfo> ready,
        IReadOnlyList<QuotaOrderHint>? quotaOrderHints, IReadOnlyList<QuotaHold>? quotaHolds, DateTimeOffset now)
    {
        var cards = ready
            .Select(job => new DispatchReadyCard(job.Key ?? job.TaskKey, job.Order,
                job.EnteredLaneAt, [], true, DispatchForecast.Unknown, [],
                Urgent: job.Tags.Contains("urgent", StringComparer.OrdinalIgnoreCase)))
            .ToArray();
        var facts = new DispatchFacts(project, now, cards, [], 0, DispatchLedgerSummary.Empty, [],
            QuotaOrderHints: quotaOrderHints, QuotaHolds: quotaHolds);
        return AgentStudio.Runner.MonolithTransitionAdapter.DispatchPlan(facts,
            DispatchStrategies.Starter(DispatchStrategies.LaneEntry));
    }
}
