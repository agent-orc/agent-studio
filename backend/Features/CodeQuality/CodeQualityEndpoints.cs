using AgentStudio.CodeQualityMetrics;
using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.CodeQuality;

/// <summary>
/// <c>GET /api/projects/{projectName}/code-quality/latest|files|dependencies|findings|coverage</c>: item 12
/// read endpoints, <c>ProjectRead</c>. <c>GET|POST /api/runner/code-quality/projects/{project}/...</c>:
/// item 2/11, the runner's due-check and ingestion, <c>RunnerService</c>, refused for a host not
/// enrolled for that project (<see cref="RunnerProjectBinding"/>).
/// </summary>
public static class CodeQualityEndpoints
{
    public static void MapCodeQualityEndpoints(this WebApplication app)
    {
        app.MapGet("/api/projects/{projectName}/code-quality/latest", (
            string projectName, ProjectRegistry registry, CodeQualityService service) =>
        {
            var project = Resolve(projectName, registry);
            if (project is null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            return Results.Ok(service.Latest(project.DisplayName));
        });

        app.MapGet("/api/projects/{projectName}/code-quality/files", (
            string projectName, int? page, int? pageSize, string? path, ProjectRegistry registry, CodeQualityService service) =>
        {
            var project = Resolve(projectName, registry);
            if (project is null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            var response = service.Files(project.DisplayName, page ?? 1, pageSize ?? 50, path);
            return response is null
                ? Results.Ok(new { measured = false, reason = "no measurement has been recorded for this project yet" })
                : Results.Ok(response);
        });

        app.MapGet("/api/projects/{projectName}/code-quality/dependencies", (
            string projectName, ProjectRegistry registry, CodeQualityService service) =>
        {
            var project = Resolve(projectName, registry);
            if (project is null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            return Results.Ok(service.Dependencies(project.DisplayName));
        });

        app.MapGet("/api/projects/{projectName}/code-quality/findings", (
            string projectName, string? state, int? page, int? pageSize,
            ProjectRegistry registry, CodeQualityService service) =>
        {
            var project = Resolve(projectName, registry);
            if (project is null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (!CodeQualityService.ValidFindingState(state))
                return Results.BadRequest(new { error = "state must be new, fixed or all" });
            var response = service.Findings(project.DisplayName, state ?? "all", page ?? 1, pageSize ?? 50);
            return response is null
                ? Results.Ok(new { measured = false, reason = "no measurement has been recorded for this project yet" })
                : Results.Ok(response);
        });

        app.MapGet("/api/projects/{projectName}/code-quality/coverage", (
            string projectName, ProjectRegistry registry, CodeQualityService service) =>
        {
            var record = Resolve(projectName, registry);
            if (record is null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            return Results.Ok(service.Coverage(record.DisplayName));
        });

        app.MapGet("/api/runner/code-quality/projects/{project}/coverage", (
            string project, string tipCommit, HttpContext context, ProjectRegistry registry, CodeQualityService service) =>
        {
            var record = Resolve(project, registry);
            if (record is null) return Results.NotFound(new { error = $"Unknown project '{project}'" });
            if (!BoundHost(context, record, registry)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (tipCommit is not { Length: 40 } || !tipCommit.All(Uri.IsHexDigit))
                return Results.BadRequest(new { error = "tipCommit must be a full Git commit SHA" });
            var (commit, label) = service.ResolveBase(record.DisplayName, tipCommit);
            return Results.Ok(new CoverageBaseResponse(commit, label));
        });

        app.MapPost("/api/runner/code-quality/projects/{project}/coverage", (
            string project, CoverageUpload upload, HttpContext context, ProjectRegistry registry, CodeQualityService service) =>
        {
            var record = Resolve(project, registry);
            if (record is null) return Results.NotFound(new { error = $"Unknown project '{project}'" });
            if (!BoundHost(context, record, registry)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var invalid = CodeQualityService.ValidateCoverage(upload);
            if (invalid is not null) return Results.BadRequest(new { error = invalid });
            service.IngestCoverage(record.DisplayName, upload);
            return Results.NoContent();
        });

        app.MapGet("/api/runner/code-quality/projects/{project}/next", (
            string project, string tipCommit, HttpContext context, ProjectRegistry registry,
            CodeQualityService service, TimeProvider clock) =>
        {
            var record = Resolve(project, registry);
            if (record is null) return Results.NotFound(new { error = $"Unknown project '{project}'" });
            if (!RunnerProjectBinding.Allows(context, record.DisplayName, registry)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (tipCommit is not { Length: 40 } || !tipCommit.All(Uri.IsHexDigit))
                return Results.BadRequest(new { error = "tipCommit must be a full Git commit SHA" });
            return Results.Ok(service.Due(record.DisplayName, tipCommit, clock.GetUtcNow()));
        });

        app.MapPost("/api/runner/code-quality/projects/{project}/measurements", (
            string project, MeasurementResult measurement, HttpContext context,
            ProjectRegistry registry, CodeQualityService service) =>
        {
            var record = Resolve(project, registry);
            if (record is null) return Results.NotFound(new { error = $"Unknown project '{project}'" });
            if (!RunnerProjectBinding.Allows(context, record.DisplayName, registry)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var invalid = CodeQualityService.Validate(measurement);
            if (invalid is not null) return Results.BadRequest(new { error = invalid });
            var stored = service.Ingest(record.DisplayName, measurement);
            return stored switch
            {
                CodeQualityStore.SaveResult.Stored => Results.NoContent(),
                CodeQualityStore.SaveResult.Replay => Results.Ok(new { replay = true }),
                _ => Results.Conflict(new { error = "Another commit holds the measurement window." }),
            };
        });
    }

    private static bool BoundHost(HttpContext context, ProjectRecord project, ProjectRegistry registry) =>
        RunnerProjectBinding.Runner(context) is { } runner && RunnerProjectBinding.Allows(runner, project.DisplayName, registry);

    private static ProjectRecord? Resolve(string projectName, ProjectRegistry registry) =>
        registry.FindByIdOrDisplayName(projectName) ?? registry.FindByShortCode(projectName);
}
