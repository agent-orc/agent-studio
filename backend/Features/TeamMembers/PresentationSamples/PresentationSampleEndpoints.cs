using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

internal static class PresentationSampleEndpoints
{
    /// <summary>The style text of the draft; empty for none. The project names the team whose stored values count.</summary>
    internal sealed record Request(string? Voice, string? ProjectId = null);

    internal static void Map(RouteGroupBuilder teamMembers) =>
        teamMembers.MapPost("/{memberId}/presentation/samples", async (string id, string memberId, Request request, HttpContext context,
            AccessSecurityStore security, WorkspaceRegistry workspaces, ProjectRegistry projects, TeamMemberActivationStore members,
            PresentationSamples samples) =>
        {
            Task<PresentationSampleResult>? run = null;
            var refused = AccessSecurityEndpoints.Execute(() =>
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequireTeamMemberOwner(owner);
                var workspace = workspaces.Find(id)?.Id ?? throw new SecurityOperationException(404, "workspace-not-found", "This workspace does not exist.");
                var member = members.FindInstance(workspace, memberId)
                    ?? throw new SecurityOperationException(404, "team-member-instance-not-found", "Team member instance not found.");
                if (member.State == TeamMemberStates.Retired)
                    throw new SecurityOperationException(409, "team-member-retired", "A retired team member is read-only.");
                var projectId = request.ProjectId ?? (member.Place is { Kind: TeamMemberPlaces.Project } place ? place.Id : null);
                var project = projectId is null ? null : projects.FindById(projectId);
                if (projectId is not null && project?.WorkspaceId != workspace)
                    throw new SecurityOperationException(404, "project-not-found", "This workspace has no such project.");
                var voice = string.IsNullOrWhiteSpace(request.Voice) ? null : request.Voice;
                if (voice is not null && !TeamPresentationPolicy.IsLine(voice, TeamPresentationPolicy.MaxVoice))
                    throw new SecurityOperationException(400, "invalid-voice", $"The style text needs one line of at most {TeamPresentationPolicy.MaxVoice} characters.");
                run = samples.Start(workspace, project, member, voice, owner.User.Id, context.RequestAborted);
                return Results.Empty;
            });
            return run is null ? refused : Results.Ok(await run);
        }).RequirePermission(IamPermissions.WorkspaceAdminister).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
}
