using AgentStudio.Security;

namespace AgentStudio.Operator;

// These two read routes render an installation host handoff in standalone mode.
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
        // Like acceptance-readiness, this query may run the live, read-only
        // completion checks. GET routes serve the published Git projections.
        group.MapPost("/attention/detail", async (DecisionDeskQuery query, HttpContext context,
            DecisionDeskReadModel desk, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(query.OccurrenceId) || string.IsNullOrWhiteSpace(query.SubjectKey)
                || query.SubjectKind is not ("card" or "attention" or "dossier")
                || query.SubjectKind != "attention" && string.IsNullOrWhiteSpace(query.Project))
                return Results.BadRequest(new { error = "invalid-decision-subject" });

            var detail = await desk.Read(context, query, ct);
            if (detail is null) return Results.NotFound();
            if (query.Revision is not null && query.Revision != detail.Revision)
                return Results.StatusCode(StatusCodes.Status412PreconditionFailed);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(detail);
        }).RequirePermission(IamPermissions.ProjectRead)
            .WithMetadata(StandaloneDecisionDeskReadRoute.Instance);
    }
}
