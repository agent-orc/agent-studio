using System.Collections.Concurrent;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.TeamMembers;

namespace AgentStudio.Tasks;

public sealed partial class CardStewardCheck
{
    public const string HoldTemplateName = "card-steward-hold.md";
    internal const string PilotProject = "AGT";
    private readonly ConcurrentDictionary<string, Task> _holdRuns = new(StringComparer.Ordinal);

    internal ProjectRecord? HoldPilotProject(string? watchPath) =>
        projects.FindByStorageLocation(watchPath) is { Archived: false, ShortCode: PilotProject } project
            ? project : null;

    internal BriefHoldReview? PrepareHold(ProjectRecord project, BriefCheckInput input, BriefCheckRecord record)
    {
        if (record.DecisionId is not { } id) return null;
        try
        {
            var activation = activations.Instances(project.WorkspaceId).FirstOrDefault(candidate =>
                candidate.Place == new TeamMemberPlace(TeamMemberPlaces.Project, project.Id) && CardStewardRole.Is(candidate)
                && candidate.State != TeamMemberStates.Retired);
            return activation?.InstanceId is { } instance
                ? new(id, project.Id, instance, input.TaskId, input with { JobFolderPath = null }, record.Findings)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Card steward placement could not be read for {DecisionId}", id);
            return null;
        }
    }

    // Only the brief-check worker pumps this queue. Completed writes remove the
    // pending input in the same transaction as the advisory entry.
    internal IReadOnlyList<Task> StartPendingHolds(CancellationToken ct)
    {
        var capacity = BriefCheckService.MaxConcurrentChecks - _holdRuns.Count;
        if (capacity <= 0 || ct.IsCancellationRequested || security.OperatorKillRequested) return [];
        IReadOnlyList<BriefHoldReview> pending;
        try { pending = decisionRecords.PendingBriefHolds(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Card steward pending hold reviews could not be read");
            return [];
        }

        var started = new List<Task>();
        foreach (var hold in pending.Where(hold => !_holdRuns.ContainsKey(hold.Id)).Take(capacity))
        {
            var run = Task.Run(() => ReviewHoldAsync(hold, ct), CancellationToken.None);
            _holdRuns.TryAdd(hold.Id, run);
            _ = run.ContinueWith(_ => _holdRuns.TryRemove(hold.Id, out var completed),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            started.Add(run);
        }
        return started;
    }

    private async Task ReviewHoldAsync(BriefHoldReview hold, CancellationToken ct)
    {
        try
        {
            var project = HoldPilotProject(hold.Input.WatchPath);
            var activation = project?.Id == hold.ProjectId
                ? activations.FindInstance(project.WorkspaceId, hold.InstanceId) : null;
            if (project is null || activation is null || !StillCurrent(project.WorkspaceId, activation)
                || activation.Place != new TeamMemberPlace(TeamMemberPlaces.Project, project.Id)
                || !TeamMemberGroundsPolicy.AllowsProject(activation, project.Id, hold.Input.Project))
            {
                if (!security.OperatorKillRequested)
                    RecordHoldUnavailable(hold, "The Card steward is unavailable for this project.");
                return;
            }

            await _slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!StillCurrent(project.WorkspaceId, activation)) return;
                await CheckTeamMemberAsync(hold.Input with { DecisionId = hold.Id, TaskId = hold.TaskId }, project, activation, ct, hold)
                    .ConfigureAwait(false);
            }
            finally { _slots.Release(); }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            SilentCatch.Note(ex, "Card steward hold review will resume after host shutdown.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Card steward could not complete its hold review for {DecisionId}", hold.Id);
        }
    }

    private void RecordHoldOutcome(BriefHoldReview hold, TeamMemberActivationV1 activation, BriefCheckOutcome outcome)
    {
        if (outcome.HoldVerdict is not { } verdict)
        {
            RecordHoldUnavailable(hold, outcome.Detail ?? "The Card steward did not return a hold verdict.");
            return;
        }
        var now = clock.GetUtcNow().UtcDateTime;
        var decider = new StudioDecisionDecider("team-member", activation.InstanceId!, verdict.Verdict, now, Shadow: true)
            .WithSources(outcome.ReadSources, outcome.Citations).WithRun(outcome.VersionRun);
        decisionRecords.CompleteBriefHold(hold.Id, new("brief-check-shadow", now, StudioDecisionStatuses.Open,
            verdict.Verdict, verdict.Reason, [decider], verdict.Sensitivity)
        {
            SensitivityReason = verdict.SensitivityReason,
            RequiredChange = verdict.RequiredChange,
        });
    }

    private void RecordHoldUnavailable(BriefHoldReview hold, string reason) =>
        decisionRecords.CompleteBriefHold(hold.Id, new("brief-check-shadow-unavailable", clock.GetUtcNow().UtcDateTime,
            StudioDecisionStatuses.Open, null, reason, []));

    private static string FindingRef(int index) => $"finding:{index + 1}";
}
