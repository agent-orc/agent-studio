using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TeamMembers;

namespace AgentStudio.DecisionRecords;

/// <summary>The Owner's start of a comparison: the case limit and the estimate the page showed.</summary>
public sealed record StudioComparisonStartRequest(int? Cases, decimal? EstimatedUsd);

/// <summary>
/// AGT-4979: <c>GET</c> and <c>POST /api/decision-records/{id}/comparison</c>, the optional comparison run
/// of a prompt or skill change (owner decision E57). GET returns the plan with its cost estimate and
/// the kept result and never calls a model; POST starts the run and is the Owner's alone.
/// </summary>
internal static class StudioChangeComparisonEndpoints
{
    internal static void MapStudioChangeComparisonEndpoints(this IEndpointRouteBuilder app)
    {
        var records = app.MapGroup("/api/decision-records");

        records.MapGet("/{id}/comparison", (string id, int? cases, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, ChangeComparisonService comparisons) =>
        {
            if (Change(id, context, store, projects) is not { } record || comparisons.Plan(record, cases) is not { } plan)
                return Results.NotFound();
            return Results.Ok(new { plan, result = comparisons.Read(record) });
        }).RequirePermission(IamPermissions.ProjectRead);

        records.MapPost("/{id}/comparison", (string id, StudioComparisonStartRequest request, HttpContext context,
            StudioDecisionStore store, ProjectRegistry projects, AccessSecurityStore security,
            ChangeComparisonService comparisons) =>
        {
            if (StudioDecisionContext.Owner(context, security) is not { } owner) return Results.StatusCode(403);
            if (Change(id, context, store, projects) is not { } record) return Results.NotFound();
            if (request.Cases is < 1 or > ChangeComparisonService.MaxLimit)
                return Results.BadRequest(new { error = "comparison-cases-invalid",
                    message = $"A comparison runs on 1 to {ChangeComparisonService.MaxLimit} cases." });
            if (request.EstimatedUsd is not { } shown)
                return Results.BadRequest(new { error = "comparison-estimate-required",
                    message = "Start a comparison with the cost estimate that was shown." });
            var start = comparisons.Start(record, "human:" + owner.User.Id, request.Cases, shown);
            if (start.Started is { } started) return Results.Accepted($"/api/decision-records/{record.Id}/comparison", started);
            return start.Plan is null ? Results.NotFound()
                : Results.Conflict(new { error = start.Error, message = start.Message, plan = start.Plan });
        }).RequirePermission(IamPermissions.WorkspaceAdminister);
    }

    private static StudioDecisionRecord? Change(string id, HttpContext context, StudioDecisionStore store,
        ProjectRegistry projects) =>
        store.Read(id) is { } record && StudioDecisionEndpoints.CanReadProject(context, record.Project, projects)
            && ChangeComparisonService.Comparable(record) is not null ? record : null;
}
