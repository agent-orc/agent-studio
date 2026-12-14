using System.Collections.Concurrent;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Security;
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
                await DecideHoldAsync(hold, project, activation, ct).ConfigureAwait(false);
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

    // AGT-4982: the hold runs through the team decision flow in Shadow. The Card steward
    // decides by the right its team file grants for card.object; every step is advisory.
    private async Task DecideHoldAsync(BriefHoldReview hold, ProjectRecord project, TeamMemberActivationV1 steward,
        CancellationToken ct)
    {
        var revision = BriefCheckGate.Hash(hold.Input.Summary, hold.Input.Brief);
        var request = new TeamDecisionRequest(hold.Id, new(project.WorkspaceId, project.Id), steward.InstanceId!,
            CardStewardRole.Object, hold.TaskId ?? hold.Input.CardKey ?? hold.Id, revision,
            [BriefHoldVerdict.Release, BriefHoldVerdict.Edit, BriefHoldVerdict.Keep], hold, Shadow: true);
        try
        {
            // Shadow applies no effect, and the hold record is bound to the revision it held.
            await coordinator.DecideAsync(request, () => HoldPlan(request), new HoldRunner(this, project, hold),
                () => revision, effect: null, ct).ConfigureAwait(false);
        }
        catch (SecurityOperationException ex)
        {
            RecordHoldUnavailable(hold, "The team definition could not be read: " + ex.Message);
            return;
        }
        decisionRecords.CompleteBriefHold(hold.Id, null);
    }

    private (StudioTeamDecisionPlan, string?) HoldPlan(TeamDecisionRequest request)
    {
        try
        {
            return coordinator.ReadPlan(request);
        }
        catch (SecurityOperationException ex) when (ex.Status == 404)
        {
            // Before a team file names the steward, the Shadow pilot keeps its single verdict.
            return (new(request.MemberId, TeamDecisionRight.Alone, null, null, null, [TeamDecisionRight.Owner],
                request.Outcomes, Note: "No published team names this member. In Shadow it decides alone."), null);
        }
    }

    /// <summary>
    /// Runs a hold verdict for any team member the flow asks: the steward, its second-opinion
    /// giver, its dispute decider or an upward decider. The rating arrives with the verdict.
    /// </summary>
    private sealed class HoldRunner(CardStewardCheck check, ProjectRecord project, BriefHoldReview hold) : ITeamVerdictRunner
    {
        public TeamVerdictRun Start(TeamVerdictInput input, CancellationToken ct)
        {
            var verdict = Task.Run(() => check.HoldVerdictAsync(project, hold, input, ct), CancellationToken.None);
            return new(RatingAsync(verdict), verdict);
        }

        private static async Task<string> RatingAsync(Task<TeamMemberVerdict> verdict) =>
            (await verdict.ConfigureAwait(false)).Sensitivity;
    }

    private async Task<TeamMemberVerdict> HoldVerdictAsync(ProjectRecord project, BriefHoldReview hold,
        TeamVerdictInput input, CancellationToken ct)
    {
        var activation = activations.FindInstance(project.WorkspaceId, input.MemberId);
        if (activation is null || activation.State is not (TeamMemberStates.Active or TeamMemberStates.Shadow)
            || !TeamMemberGroundsPolicy.AllowsProject(activation, project.Id, hold.Input.Project))
            throw new InvalidOperationException("The team member is not active or shadowing in this project.");

        var outcome = await CheckTeamMemberAsync(hold.Input with { DecisionId = hold.Id, TaskId = hold.TaskId },
            project, activation, ct, hold, input).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var current = CardStewardRole.Is(activation) ? StillCurrent(project.WorkspaceId, activation)
            : !security.OperatorKillRequested && activations.FindInstance(project.WorkspaceId, activation.InstanceId!) is { } now
                && now.State == activation.State && now.ActivationRevision == activation.ActivationRevision;
        if (!current)
            throw new InvalidOperationException("The team member's activation changed during the review.");
        if (outcome?.HoldVerdict is not { } review)
            throw new InvalidOperationException(outcome?.Detail ?? "The team member did not return a hold verdict.");

        var decider = new StudioDecisionDecider("team-member", activation.InstanceId!, review.Verdict,
            clock.GetUtcNow().UtcDateTime, Shadow: true)
        {
            Model = outcome.Model,
            ThinkingLevel = outcome.ThinkingLevel,
        }.WithSources(outcome.ReadSources, outcome.Citations).WithRun(outcome.VersionRun);
        return new(activation.InstanceId!, review.Verdict, review.Reason, review.Sensitivity,
            review.SensitivityReason, review.RequiredChange) { Decider = decider };
    }

    private void RecordHoldUnavailable(BriefHoldReview hold, string reason) =>
        decisionRecords.CompleteBriefHold(hold.Id, new("brief-check-shadow-unavailable", clock.GetUtcNow().UtcDateTime,
            StudioDecisionStatuses.Open, null, reason, []));

    private static string FindingRef(int index) => $"finding:{index + 1}";
}
