using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;

namespace AgentStudio.Dispatch;

public sealed record ProviderFitResponse(string CardKey, string Lane, string Fit,
    IReadOnlyList<string> RuleIds, string TableRevision, IReadOnlyList<ProviderFitEvidence> Evidence);

public static class ProviderFitEndpoints
{
    public static void MapProviderFitEndpoints(this WebApplication app)
    {
        // Resolve once during startup so a rejected table is visible before any request.
        _ = app.Services.GetRequiredService<ProviderFitRegistry>();
        app.MapGet("/api/projects/{project}/distribution/fit", (string project, HttpContext context,
            TaskScannerService scanner, TaskIndexCache tasks, ProjectRegistry projects, DispatchStore store, ProviderFitRegistry registry) =>
        {
            var entry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name.Equals(project, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return Results.NotFound();
            if (!ProjectAccessAuthorization.AllowsTasks(context, [entry.Name], IamPermissions.ProjectRead, projects))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            var waiting = tasks.GetSnapshot().Where(card =>
                card.ProjectName.Equals(entry.Name, StringComparison.OrdinalIgnoreCase)
                && card.State is TaskStates.Ready or TaskStates.Backlog);
            return Results.Ok(waiting.Select(card =>
            {
                var fit = registry.Classify(card, store);
                return new ProviderFitResponse(fit.CardKey, card.State, fit.Fit, fit.RuleIds, fit.TableRevision, fit.Evidence);
            }).ToArray());
        }).RequirePermission(IamPermissions.ProjectRead);
    }
}
