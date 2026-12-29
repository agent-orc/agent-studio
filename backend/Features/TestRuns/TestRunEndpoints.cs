using AgentStudio.Security;

namespace AgentStudio.TestRuns;

public static class TestRunEndpoints
{
    public static void MapTestRunEndpoints(this WebApplication app)
    {
        const string root = "/api/projects/{project}/test-runs";
        app.MapGet(root + "/findings", TestFindingEndpoints.List);
        app.MapGet(root + "/checks/{runId}/cards", TestFindingEndpoints.Cards);
        app.MapPost(root + "/findings/{testId}", TestFindingEndpoints.Update)
            .RequirePermission(IamPermissions.ProjectCardsWrite);
        app.MapGet(root + "/checks", (string project, int? page, int? pageSize, TestRunService runs, FullCheckStore store)
            => Read(project, page, pageSize, runs, (id, number, size) => store.List(id, number, size)));
        app.MapGet(root + "/checks/{runId}", (string project, string runId, int? page, int? pageSize,
            int? suitePage, int? stagePage, TestRunService runs, FullCheckStore store)
            => Read(project, page, pageSize, runs, (id, number, size) =>
                store.Detail(id, runId, number, size, suitePage ?? 1, stagePage ?? 1), suitePage, stagePage));
        app.MapGet(root + "/tests", (string project, int? page, int? pageSize, bool? failedOnly,
            string? suite, string? search, string? sort,
            TestRunService runs, FullCheckStore store)
            => Read(project, page, pageSize, runs, (id, number, size) =>
                store.Statistics(id, failedOnly ?? false, number, size, suite, search, sort)));
        app.MapGet(root + "/tests/{testId}/history", (string project, long testId, int? page, int? pageSize,
            TestRunService runs, FullCheckStore store)
            => testId <= 0 ? Results.BadRequest()
                : Read(project, page, pageSize, runs, (id, number, size) => store.History(id, testId, number, size)));

        app.MapGet("/api/projects/{project}/test-runs", (string project, TestRunService service) =>
        {
            var response = service.BuildProjectView(project);
            return response is null
                ? Results.NotFound(new { error = $"Unknown project '{project}'" })
                : Results.Ok(response);
        });

        app.MapPost("/api/projects/{project}/test-runs", (string project, CreateTestRunRequest request, TestRunService service) =>
        {
            try
            {
                var run = service.Create(project, request);
                return run is null
                    ? Results.NotFound(new { error = $"Unknown project '{project}'" })
                    : Results.Created($"/api/projects/{Uri.EscapeDataString(project)}/test-runs/{run.Id}", run);
            }
            catch (TestRunValidationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapPut("/api/projects/{project}/test-runs/{runId}", (string project, string runId, UpdateTestRunRequest request, TestRunService service) =>
        {
            try
            {
                if (service.ResolveProject(project) is null)
                    return Results.NotFound(new { error = $"Unknown project '{project}'" });
                var run = service.Update(project, runId, request);
                return run is null ? Results.NotFound(new { error = $"Unknown test run '{runId}'" }) : Results.Ok(run);
            }
            catch (TestRunValidationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
    }

    private static IResult Read(string project, int? page, int? pageSize, TestRunService runs,
        Func<string, int, int, object?> read, int? suitePage = null, int? stagePage = null)
    {
        if (page is < 1 or > 10000000 || suitePage is < 1 or > 10000000
            || stagePage is < 1 or > 10000000 || pageSize is < 1 or > 200)
            return Results.BadRequest(new { error = "Use positive page numbers and a page size from 1 to 200." });
        var record = runs.ResolveProject(project);
        if (record is null) return Results.NotFound();
        var result = read(record.Id, page ?? 1, pageSize ?? 50);
        return result is null ? Results.NotFound() : Results.Ok(result);
    }
}
