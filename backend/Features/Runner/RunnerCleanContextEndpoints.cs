using AgentStudio.CliHosting;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Shared;
using AgentStudio.Security;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

internal static class RunnerCleanContextEndpoints
{
    internal static void MapRunnerCleanContextEndpoints(this WebApplication app)
    {
        app.MapPost("/api/v1/runners/{runnerId}/clean-context/terminal", (
            string runnerId, string[] hashes, HttpContext context, TaskScannerService scanner,
            AttemptAuthorityService attempts, ProjectRegistry projects, CancellationToken ct) =>
        {
            var runner = RunnerProjectBinding.Runner(context);
            if (runner is null)
                return Results.Json(new ApiError("runner-authentication-required", "A Runner service credential is required."),
                    statusCode: StatusCodes.Status401Unauthorized);
            if (!runner.Scopes.Contains(RunnerScopes.Claim))
                return Results.Json(new ApiError("runner-scope-denied", "Runner credential lacks 'runner.claim'."),
                    statusCode: StatusCodes.Status403Forbidden);
            if (runner.RunnerId != runnerId)
                return Results.Json(new ApiError("runner-identity-mismatch", "A runner can check only its own task contexts."),
                    statusCode: StatusCodes.Status403Forbidden);
            if (!CleanContextLifecycle.ValidHashes(hashes))
                return Results.BadRequest(new ApiError("clean-context-hashes-invalid", "Expected at most 512 task hashes."));
            if (hashes.Length == 0) return Results.Ok(Array.Empty<string>());

            var requested = hashes.ToHashSet(StringComparer.Ordinal);
            var terminal = new List<string>();
            foreach (var task in scanner.ScanAllJobsWithArchive())
            {
                ct.ThrowIfCancellationRequested();
                var terminalCard = task.State is TaskStates.Completed or TaskStates.Archive || task.ArchiveState == "cold";
                if (!terminalCard || !RunnerProjectBinding.Allows(runner, task.ProjectName, projects))
                    continue;

                var taskKey = task.Key ?? task.TaskKey;
                if (CleanContextLifecycle.MatchTask(taskKey, requested) is not { } hash
                    || !attempts.GetTaskProjection(taskKey, includeArchived: true).RunAttempts
                        .Any(run => run.Lease?.ExecutorId == runnerId))
                    continue;

                requested.Remove(hash);
                terminal.Add(hash);
                if (requested.Count == 0) break;
            }

            return Results.Ok(terminal);
        });
    }
}
