using System.Globalization;
using AgentStudio.Deploy;
using AgentStudio.Goals;
using AgentStudio.Milestones;
using AgentStudio.Pipeline;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.TeamMembers;

/// <summary>
/// One event that can become a milestone. <see cref="Commit"/> is the release commit, or
/// <see cref="MilestoneService.Head"/> for a concept or a goal: the project repository's
/// head, resolved to a commit ID when the Chronicler reads the comparison.
/// </summary>
internal sealed record ChroniclerTrigger(string Type, string SourceKind, string SourceRef, string Commit, DateTime At,
    string Title);

/// <summary>A project with its active Chronicler: the workspace and project ids and the watch path name and folder.</summary>
internal sealed record ChroniclerPlacement(string WorkspaceId, string ProjectId, string Project, string WatchPath,
    TeamMemberActivationV1 Activation)
{
    internal string MemberId => Activation.InstanceId ?? Activation.TeamMemberId;
}

/// <summary>Reads the events of one trigger type from stored data; every read is model-free.</summary>
internal interface IChroniclerTriggerSource
{
    IEnumerable<ChroniclerTrigger> Read(ChroniclerPlacement placement);
}

/// <summary><c>release.published</c>: every release the deploy store holds for the project, with its commit.</summary>
internal sealed class ChroniclerReleaseTriggers(DeployStore releases) : IChroniclerTriggerSource
{
    public IEnumerable<ChroniclerTrigger> Read(ChroniclerPlacement placement) =>
        releases.ReadReleases(placement.Project).Select(release => new ChroniclerTrigger(ChroniclerRole.ReleasePublished,
            MilestoneSourceKinds.Release, release.Version, release.CommitSha, release.CreatedAtUtc, "Release " + release.Version));
}

/// <summary>
/// <c>concept.approved</c>: a concept card whose sight review step passed with the approval
/// verdict the lane move from human review to completed records, including archived cards.
/// </summary>
internal sealed class ChroniclerConceptTriggers(TaskScannerService scanner, PipelineExecutionLog pipeline) : IChroniclerTriggerSource
{
    /// <summary>The verdict <c>TaskTransitionService</c> records when the owner approves a concept in sight review.</summary>
    internal const string ApprovedVerdict = "sight-review-approved";

    public IEnumerable<ChroniclerTrigger> Read(ChroniclerPlacement placement)
    {
        foreach (var task in scanner.ScanAutomationJobsWithArchive(placement.WatchPath).Where(task => TaskModes.IsConcept(task.Mode)))
        {
            var approval = pipeline.Read(task.FolderPath)?.Steps.LastOrDefault(step =>
                string.Equals(step.StepId, PipelineCatalogue.ConceptSightReviewGateStepId, StringComparison.OrdinalIgnoreCase)
                && step.Verdict == ApprovedVerdict && step.CompletedAt is not null);
            if (approval is null) continue;
            var key = string.IsNullOrWhiteSpace(task.Key) ? task.Id : task.Key;
            yield return new(ChroniclerRole.ConceptApproved, MilestoneSourceKinds.Concept, key, MilestoneService.Head,
                DateTime.SpecifyKind(approval.CompletedAt!.Value, DateTimeKind.Utc), $"Concept {key}: {task.Title}");
        }
    }
}

/// <summary><c>goal.reached</c>: an Outcome whose history moved it to <c>achieved</c>, at the time of that move.</summary>
internal sealed class ChroniclerGoalTriggers(GoalService goals) : IChroniclerTriggerSource
{
    internal const string Achieved = "achieved";

    public IEnumerable<ChroniclerTrigger> Read(ChroniclerPlacement placement) =>
        (goals.ListForOrdering(placement.Project)?.Items ?? []).Select(Reached).OfType<ChroniclerTrigger>();

    internal static ChroniclerTrigger? Reached(GoalView goal)
    {
        var move = goal.History.LastOrDefault(entry => entry.Field is null && entry.To == Achieved);
        if (move is null || !DateTime.TryParse(move.At, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at))
            return null;
        return new(ChroniclerRole.GoalReached, MilestoneSourceKinds.Goal, goal.Key, MilestoneService.Head, at, $"Goal {goal.Key}: {goal.Title}");
    }
}
