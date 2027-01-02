using AgentStudio.Security;

namespace AgentStudio.Operator;

// These routes stay open in standalone mode, where the list holds the installation's host handoffs.
internal sealed class StandaloneDecisionDeskReadRoute
{
    internal static readonly StandaloneDecisionDeskReadRoute Instance = new();
    private StandaloneDecisionDeskReadRoute() { }
}

internal static class DecisionDeskReadEndpoints
{
    internal const string ReadPath = "/api/operator/attention/detail";

    internal static void MapDecisionDeskReadEndpoints(this RouteGroupBuilder group)
    {
        group.MapSubAppReviews();

        // Like acceptance-readiness, this query may run the live, read-only
        // completion checks. GET routes serve the published Git projections.
        group.MapPost("/attention/detail", async (DecisionDeskQuery query, HttpContext context,
            DecisionDeskReadModel desk, AgentStudio.TeamMembers.InstallationChiefOfStaff chief, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(query.OccurrenceId) || string.IsNullOrWhiteSpace(query.SubjectKey)
                || query.SubjectKind is not ("card" or "attention" or "dossier" or SubAppReviews.Subject)
                || query.SubjectKind is "card" or "dossier" && string.IsNullOrWhiteSpace(query.Project)
                || query.View is not (null or DecisionDeskQuery.BriefView))
                return Results.BadRequest(new { error = "invalid-decision-subject" });

            var detail = await desk.Read(context, query, ct);
            if (detail is null) return Results.NotFound();
            if (query.Revision is not null && query.Revision != detail.Revision)
                return Results.StatusCode(StatusCodes.Status412PreconditionFailed);
            context.Response.Headers.CacheControl = "no-store";
            if (query.SubjectKind != SubAppReviews.Subject
                && context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal { User.Role: StudioRoles.Owner })
                detail = detail with { WhyNow = chief.ShowReminder(detail.OccurrenceId,
                    detail.SubjectKind == "dossier" ? detail.Project : null, detail.WhyNow) };
            return Results.Ok(detail);
        }).RequirePermission(IamPermissions.ProjectRead)
            .WithMetadata(StandaloneDecisionDeskReadRoute.Instance);

        // AGT-5395: what waits for this person, small enough for a phone.
        group.MapGet("/attention/brief", async (HttpContext context, DecisionBriefList list, CancellationToken ct) =>
        {
            var answer = await list.Read(context, ct);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Bytes(answer, "application/json; charset=utf-8");
        }).RequirePermission(IamPermissions.ProjectRead)
            .WithMetadata(StandaloneDecisionDeskReadRoute.Instance);
    }
}
