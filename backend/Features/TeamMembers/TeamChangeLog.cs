using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;
using AgentStudio.Tokens;

namespace AgentStudio.TeamMembers;

internal sealed class TeamChangeLog(StudioDecisionStore decisions, TimeProvider clock,
    TeamMemberSchedulingService scheduling, ITokenPricing pricing)
{
    internal object Gate { get; } = new();

    internal static JsonElement? Snapshot(TeamDefinition? definition) => definition is null ? null :
        JsonSerializer.SerializeToElement(definition, TeamDefinition.Json);

    internal decimal MemberCost(string workspace, TeamMemberActivationV1 member)
    {
        if (member.State is TeamMemberStates.Retired or TeamMemberStates.Inactive) return 0;
        if ((member.Hiring?.EstimatedWeeklyUsd ?? member.Hiring?.WeeklyBudgetUsd) is { } hire) return hire;
        var after = clock.GetUtcNow().UtcDateTime.AddDays(-28);
        var spend = scheduling.Receipts(workspace).Where(row => row.InstanceId == member.InstanceId
                && row.FinishedAtUtc >= after)
            .Sum(row => row.CostUsd ?? TeamMemberStatsProjection.Price(row, pricing) ?? 0);
        return (decimal)spend / 4;
    }

    internal decimal WeeklyCost(TeamScope scope, TeamDefinition? team, IReadOnlyDictionary<string, TeamMemberActivationV1> members) =>
        team?.Members.Sum(id => members.TryGetValue(id, out var member) ? MemberCost(scope.WorkspaceId, member) : 0) ?? 0;

    internal TeamChangeIntent? Intent(string source) => decisions.TeamIntent(source);

    internal (string Source, TeamChangeIntent Intent)? PendingRetirement(string workspace, string memberId) =>
        decisions.PendingTeamRetirement(workspace, memberId);

    internal TeamChangeIntent Prepare(string source, TeamActor actor, StudioTeamChange change, string title, string reason) =>
        decisions.PrepareTeamChange(source, new(change, actor.Identity, actor.Kind, title, reason));

    internal string Finish(string source, TeamChangeIntent intent, StudioTeamChange change)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var watched = Change(change, intent);
        var step = StudioDecisionWriter.Step("team-change", now, "apply", intent.Reason, intent.Actor, intent.ActorKind)
            with
            {
                TeamChange = change, Change = watched,
                // AGT-4977: the consequences this publication, hire or retirement showed before it was saved.
                ConsequencesShown = decisions.ShownPreview(watched.ObjectKind, watched.ObjectId, now),
            };
        return decisions.Create(source, change.ProjectId, intent.Question, [new("apply", "Applied"), new("undo", "Undo")],
            new() { TeamMemberIds = change.MemberId is { } member ? [member] : [] }, step)!;
    }

    /// <summary>
    /// The change fields every watched change carries (AGT-4976). A hire or team edit changes
    /// the team at its file versions; a retirement changes the member and keeps the team file.
    /// </summary>
    internal static StudioChange Change(StudioTeamChange change, TeamChangeIntent intent)
    {
        var retire = change.Action == "retire" && change.MemberId is not null;
        return new(retire ? StudioVersionKinds.TeamMember : StudioVersionKinds.Team,
            retire ? change.MemberId! : StudioVersionIdentity.TeamId(new(change.WorkspaceId, change.ProjectId)),
            change.BeforeVersion, change.AfterVersion, intent.ActorKind, intent.Actor,
            StudioChanges.Diff(change.Before, change.After));
    }

    internal static string Reason(string? reason, string fallback)
    {
        if (string.IsNullOrWhiteSpace(reason)) return fallback;
        reason = reason.Trim();
        if (reason.Length > 1600 || reason.Contains('\0'))
            throw new SecurityOperationException(400, "invalid-team-change-reason", "Write a reason of up to 1,600 characters.");
        return reason;
    }
}
