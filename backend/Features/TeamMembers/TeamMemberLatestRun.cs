using AgentStudio.Clients;

namespace AgentStudio.TeamMembers;

/// <summary>What became of a Run now request: the refusal reason, or the stored request.</summary>
internal sealed record TeamMemberRunRequest(string? Refusal, TeamMemberTrigger? Request);

/// <summary>Why Run now or a run did not go on. <c>ReasonText</c> is the sentence for the owner.</summary>
public sealed record TeamMemberRunRefusalResponse(string Reason, string ReasonText)
{
    internal static TeamMemberRunRefusalResponse For(string reason) => new(reason, TeamMemberRunReasons.Text(reason));
}

public sealed record TeamMemberRunAcceptedResponse(string State, DateTime RequestedAtUtc);

/// <summary>One run in the words of the Team view: planned, waiting, running, completed or failed.</summary>
public sealed record TeamMemberRunResponse(string State, DateTime PlannedAtUtc, string? Reason, string? ReasonText,
    string? Host, DateTime? StartedAtUtc, DateTime? FinishedAtUtc, string? ReportTitle);

/// <summary>The latest run of a member, and why Run now would be refused at the moment.</summary>
public sealed record TeamMemberLatestRunResponse(TeamMemberRunRefusalResponse? Refusal, TeamMemberRunResponse? Run);

internal static class TeamMemberLatestRun
{
    internal const string Planned = "planned";
    internal const string Running = "running";

    internal static TeamMemberLatestRunResponse Read(string workspaceId, string teamMemberId, DateTime now,
        TeamMemberActivationStore activations, TeamMemberSchedulingService scheduling, TeamMemberSweepCoordinator sweeps,
        TeamMemberReportStore reports, ClientIdentityStore clients)
    {
        var refusal = sweeps.RunRefusal(workspaceId, teamMemberId, now) is { } reason
            ? TeamMemberRunRefusalResponse.For(reason) : null;
        if (activations.FindInstance(workspaceId, teamMemberId) is not { } activation) return new(refusal, null);
        var (request, run, publishing) = scheduling.LatestRun(workspaceId, activation, now);
        if (request is not null) return new(refusal, new(Planned, request.At, null, null, null, null, null, null));
        if (run is null) return new(refusal, null);
        // The result counts as done once its report is stored.
        var state = run.State switch
        {
            TeamMemberOccurrenceStates.Admitted => Planned,
            TeamMemberOccurrenceStates.Claimed => Running,
            TeamMemberOccurrenceStates.Completed when publishing => Running,
            _ => run.State,
        };
        var explained = state is TeamMemberOccurrenceStates.Waiting or TeamMemberOccurrenceStates.Failed;
        return new(refusal, new(state, run.CreatedAtUtc, explained ? run.Reason : null,
            explained ? TeamMemberRunReasons.Text(run.Reason) : null,
            run.ClaimedAtUtc is null || run.HostId is null ? null
                : clients.FindPublished(run.HostId)?.DisplayName is { Length: > 0 } name ? name : run.ExecutionHostId,
            run.ClaimedAtUtc, run.FinishedAtUtc,
            state == TeamMemberOccurrenceStates.Completed ? Title(workspaceId, run, reports) : null));
    }

    private static string? Title(string workspaceId, TeamMemberOccurrenceReceipt run, TeamMemberReportStore reports)
        => GoalOccurrence.IsGoal(run.WakeCause) ? "Goal assessment"
            : RoundOccurrence.Target(run) is { Step: not null } ? "Morning round objection"
            : RoundOccurrence.IsRound(run.WakeCause) ? "Morning round text"
            : reports.List(workspaceId).FirstOrDefault(report => report.OccurrenceKey == run.Key && report.IsCompleted) is { } report
                ? TeamMemberReportTemplates.Title(report.Template) : null;
}
