using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5397: the team for a small screen, in plain text without machine ids. The list answers whether the
/// team works, how far the goals are and who did what; the two details name one goal or one member.
/// <c>?view=work</c> (AGT-5418) adds what the Work tab of the desktop shows on top.
/// </summary>
public static class TeamBriefEndpoints
{
    private const string WorkView = "work";

    public static void Map(RouteGroupBuilder teamMembers)
    {
        teamMembers.MapGet("/brief", (string id, string? view, HttpContext context, TeamBriefReadModel team) => Answer(context, () =>
            Results.Bytes(view == WorkView ? TeamBriefWire.WriteWork(team.ReadWork(context, id))
                : TeamBriefWire.Write(team.Read(context, id)), "application/json; charset=utf-8")))
            .RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapGet("/brief/archive", (string id, HttpContext context, TeamBriefReadModel team) => Answer(context, () =>
            Results.Json(team.ReadArchive(context, id), TeamBriefWire.Json)))
            .RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapGet("/brief/goals/{projectId}/{key}", (string id, string projectId, string key, HttpContext context,
            TeamBriefReadModel team) => Answer(context, () => team.ReadGoal(context, id, projectId, key) is { } goal
                ? Results.Json(goal, TeamBriefWire.Json)
                : Results.NotFound(new TeamBriefErrorResponse("goal-not-found", "This goal does not exist."))))
            .RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapGet("/brief/members/{instanceId}", (string id, string instanceId, HttpContext context,
            TeamBriefReadModel team) => Answer(context, () => team.ReadMember(context, id, instanceId) is { } member
                ? Results.Json(member, TeamBriefWire.Json)
                : Results.NotFound(new TeamBriefErrorResponse("team-member-not-found", "This member is not in the team."))))
            .RequirePermission(IamPermissions.WorkspaceRead);
    }

    private static IResult Answer(HttpContext context, Func<IResult> read)
    {
        context.Response.Headers.CacheControl = "no-store";
        return AccessSecurityEndpoints.Execute(read);
    }
}
