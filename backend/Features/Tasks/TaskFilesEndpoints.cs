

using System.Text;
using Microsoft.AspNetCore.Mvc;

using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Tasks;

/// <summary>
/// Read/write of files inside a job folder: <c>prompt.md</c> /
/// <c>status.md</c> via <c>/files/{name}</c>, plus the
/// <c>attachments/</c> upload/download surface used by the prompt
/// editor and the read-only <c>results/</c> artifact route that backs
/// linked reports plus <c>status.md</c> image references. See
/// <c>docs/system/contracts/protocol-style.md</c> for the storage contract.
/// </summary>
public static class TaskFilesEndpoints
{
    /// <summary>The largest section one prompt append accepts (AGT-4746).</summary>
    private const int MaxPromptSectionChars = 64 * 1024;

    public static void MapTaskFilesEndpoints(this RouteGroupBuilder group)
    {
        // Never starts git (AGT-3086): legacy versions come from the card's
        // persisted backfill, and the header says whether that backfill is
        // complete, still pending, or failed, so an unfinished walk is never
        // shown as an empty history. The body stays a plain array.
        group.MapGet("/{jobId}/result-history", (
            string jobId,
            [FromQuery] string? project,
            [FromQuery] string? watchPath,
            HttpResponse response,
            ResultHistoryQueryService history,
            AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var result = history.List(jobId, watchPath);
            if (!result.Success) return ErrorResult(result);
            response.Headers[LegacyResultHistoryStates.HeaderName] = result.Value!.LegacyState;
            return Results.Ok(result.Value.Entries);
        });

        group.MapGet("/{jobId}/result-history/{versionId}", (
            string jobId,
            string versionId,
            [FromQuery] string? project,
            [FromQuery] string? watchPath,
            ResultHistoryQueryService history,
            AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var result = history.Read(jobId, watchPath, versionId);
            return result.Success ? Results.Ok(result.Value) : ErrorResult(result);
        });

        group.MapGet("/{jobId}/files/{**path}", (
            string jobId,
            string path,
            [FromQuery] string? project,
            [FromQuery] string? watchPath,
            [FromQuery] string? at,
            [FromQuery] string? scope,
            TaskFileHistoryService files,
            AgentStudio.Registry.ProjectRegistry projects,
            HttpContext ctx) =>
        {
            if (ContributorAccessPolicy.IsProductSession(ctx))
            {
                if (scope is not null && !scope.Equals(TaskFileSources.Workspace, StringComparison.OrdinalIgnoreCase))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                scope = TaskFileSources.Workspace;
            }
            watchPath = ResolveWatchPath(projects, project, watchPath);
            if (TryStripOperationSuffix(path, "history", out var historyPath))
            {
                var (history, state) = files.GetIndexedHistory(jobId, watchPath, historyPath, scope);
                ctx.Response.Headers[SourceFactsStateHeader] = state;
                return HistoryResult(history, ctx);
            }

            if (!string.IsNullOrWhiteSpace(at))
            {
                var (historical, state) = files.ReadIndexedFile(jobId, watchPath, path, at, scope);
                ctx.Response.Headers[SourceFactsStateHeader] = state;
                return FileContentResult(historical, ctx);
            }
            var content = files.ReadLiveFile(jobId, watchPath, path, scope);
            return FileContentResult(content, ctx);
        });

        // Dev-seat twin of `/{jobId}/files/{**path}` for the `scope=code`
        // read: an arbitrary source file relative to the repo root on this
        // dev seat's checkout, used by the clickable protocol source
        // references to open a file in the source viewer. Split onto its own
        // path (studio-route-ownership dossier, "Split three mixed contracts
        // before cutover") so the Task Server-backed `/files/{**path}` route
        // never has to resolve or serve live repository content - only this
        // dev-seat route does, and the query-string `scope` is fixed here
        // rather than caller-selectable.
        group.MapGet("/{jobId}/checkout/{**path}", async (
            string jobId,
            string path,
            [FromQuery] string? project,
            [FromQuery] string? watchPath,
            [FromQuery] string? at,
            TaskFileHistoryService files,
            AgentStudio.Registry.ProjectRegistry projects,
            HttpContext context,
            CancellationToken ct) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            if (TryStripOperationSuffix(path, "history", out var historyPath))
            {
                if (files.ReadsDerivedCodeHistory)
                {
                    var (derived, derivedState) = await files.GetDerivedCodeHistoryAsync(
                        jobId, watchPath, historyPath, ct);
                    context.Response.Headers[SourceFactsStateHeader] = derivedState;
                    return HistoryResult(derived, context);
                }
                var (history, state) = files.GetIndexedHistory(jobId, watchPath, historyPath, TaskFileSources.Code);
                context.Response.Headers[SourceFactsStateHeader] = state;
                return HistoryResult(history, context);
            }

            if (!string.IsNullOrWhiteSpace(at))
            {
                var (historical, state) = files.ReadIndexedFile(jobId, watchPath, path, at, TaskFileSources.Code);
                context.Response.Headers[SourceFactsStateHeader] = state;
                return FileContentResult(historical, context);
            }
            var content = files.ReadLiveFile(jobId, watchPath, path, TaskFileSources.Code);
            return FileContentResult(content, context);
        }).AddEndpointFilter<AgentStudio.Git.GitSpawnCountFilter>();

        // Lists supported documents directly in the job root (status.md
        // excluded). Drives the detail view's Files tab (F48): prompt, aspect
        // verdicts, operator notes, and interactive isolated HTML surface as a
        // sortable, kind-classified manifest, with content fetched lazily
        // through `/files/{fileName}`.
        group.MapGet("/{jobId}/artifacts", (string jobId, string? project, string? watchPath, TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var response = scanner.ListArtifacts(jobId, watchPath);
            return response is null ? Results.NotFound() : Results.Ok(response);
        });

        group.MapGet("/{jobId}/brief-difference", (string jobId, string? project, string? watchPath,
            TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var card = scanner.FindJob(jobId, watchPath);
            if (card is null) return Results.NotFound();
            return BriefVersionStore.ReadDifference(card.FolderPath) is { } difference
                ? Results.Ok(difference) : Results.NotFound();
        });

        group.MapPut("/{jobId}/files/{fileName}", (string jobId, string fileName, string? project, string? watchPath, UpdateJobFileRequest req, HttpContext context, TaskMutationService mutations, TaskRunnerService runner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            if (runner.IsJobLive(jobId, watchPath))
                return Results.Conflict("Cannot edit while the CLI is running for this task — stop it first.");

            try
            {
                var success = mutations.UpdateJobFile(jobId, fileName, req.Content, watchPath,
                    TaskCrudEndpoints.OperatorActor(context));
                return success ? Results.Ok() : Results.NotFound("Job not found or file is not editable.");
            }
            catch (IOException ex)
            {
                return SaveFailureResult(ex);
            }
        });

        // AGT-4746: append one section to prompt.md. A repeated append of the same
        // section changes nothing; the brief change is recorded on the card timeline.
        group.MapPost("/{jobId}/prompt/append", (string jobId, string? project, string? watchPath, AppendPromptSectionRequest req,
            HttpContext context, TaskMutationService mutations, TaskRunnerService runner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            if (TaskMutationService.PromptSectionMarker(req?.Section) is null)
                return Results.BadRequest(new { error = "empty-section", message = "The section is empty." });
            if (req!.Section!.Length > MaxPromptSectionChars)
                return Results.BadRequest(new { error = "section-too-large", message = $"A section holds at most {MaxPromptSectionChars} characters." });
            watchPath = ResolveWatchPath(projects, project, watchPath);
            // Like the move route: an operator API token holds the card's attention lease and sends its revision.
            if (context.RequestServices.GetRequiredService<TaskScannerService>().FindJob(jobId, watchPath) is not { } card)
                return Results.NotFound(new { error = "not-found" });
            if (TaskCrudEndpoints.CheckCardWriteCoordination(context, card,
                    context.RequestServices.GetRequiredService<AgentStudio.Operator.OperatorCoordinationStore>(), requireRevision: false) is { } refusal)
                return refusal;
            if (runner.IsJobLive(jobId, watchPath))
                return Results.Conflict(new
                {
                    error = "card-running",
                    message = "The card is running; its run keeps the prompt it started with. Append after the run ends.",
                });
            try
            {
                var result = mutations.AppendPromptSection(jobId, req.Section, watchPath, TaskCrudEndpoints.OperatorActor(context));
                return result.Status switch
                {
                    PromptAppendStatus.Appended => Results.Ok(new { appended = true, marker = result.Marker }),
                    PromptAppendStatus.AlreadyPresent => Results.Ok(new { appended = false, reason = "section-present", marker = result.Marker }),
                    _ => Results.NotFound(new { error = "not-found" }),
                };
            }
            catch (IOException ex)
            {
                return SaveFailureResult(ex);
            }
        });

        // Prompt-editor screenshot uploads — written to <job>/attachments/<id>.<ext> and
        // referenced from prompt.md as a relative path so the CLI agent finds them on disk.
        group.MapPost("/{jobId}/attachments", async (string jobId, string? project, string? watchPath, HttpRequest request, TaskMutationService mutations, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            if (!request.HasFormContentType)
                return Results.BadRequest(new { error = "multipart/form-data expected" });

            var form = await request.ReadFormAsync();
            var file = form.Files["file"] ?? form.Files.FirstOrDefault();
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { error = "No file uploaded" });

            using var ms = new MemoryStream();
            await file.CopyToAsync(ms);

            var (fileName, error) = mutations.SaveAttachment(jobId, watchPath, ms.ToArray(), file.FileName, file.ContentType);
            if (fileName is null) return Results.BadRequest(new { error });

            // Relative URL so the editor renders it via the API; markdown stores `attachments/<file>`.
            var watchPathQuery = string.IsNullOrEmpty(watchPath) ? "" : $"?watchPath={Uri.EscapeDataString(watchPath)}";
            return Results.Ok(new
            {
                fileName,
                relativePath = $"attachments/{fileName}",
                url = $"/api/tasks/{Uri.EscapeDataString(jobId)}/attachments/{fileName}{watchPathQuery}"
            });
        }).DisableAntiforgery();

        group.MapGet("/{jobId}/attachments/{fileName}", (string jobId, string fileName, string? project, string? watchPath, TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var (path, contentType) = scanner.ResolveAttachment(jobId, fileName, watchPath);
            return path is null ? Results.NotFound() : Results.File(path, contentType);
        });

        // Read-only task-artifact route for the job's `results/` folder. It
        // remains the image source used by protocol markdown, and also serves
        // report HTML plus nested result artifacts linked from Activity, Task,
        // Result, and Docs. HTML renders inline only inside a Studio frame
        // (ResultHtmlDispositionPolicy) and is a download everywhere else.
        // Unknown types retain octet-stream/download behavior. ResolveResult
        // confines every path to the current task.
        group.MapGet("/{jobId}/results/{**path}", (string jobId, string path, string? project, string? watchPath, HttpContext ctx, HttpResponse response, TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            var product = ContributorAccessPolicy.IsProductSession(ctx);
            if (product && !ContributorAccessPolicy.AllowsResultFile(path))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var (resolved, contentType) = scanner.ResolveResult(jobId, path, watchPath);
            if (resolved is null) return Results.NotFound();
            if (product && !ContributorAccessPolicy.AllowsResultFile(resolved))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (contentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true)
            {
                response.Headers.ContentSecurityPolicy =
                    "sandbox allow-scripts; default-src 'none'; script-src 'unsafe-inline'; " +
                    "style-src 'unsafe-inline'; img-src data: blob:; font-src data:; frame-ancestors 'self'";
                response.Headers.XContentTypeOptions = "nosniff";
                response.Headers.Vary = $"{ResultHtmlDispositionPolicy.FetchDestHeader}, {ResultHtmlDispositionPolicy.FetchSiteHeader}";
                var request = ctx.Request.Headers;
                if (!ResultHtmlDispositionPolicy.ServesInline(
                        request[ResultHtmlDispositionPolicy.FetchDestHeader],
                        request[ResultHtmlDispositionPolicy.FetchSiteHeader]))
                    return Results.File(resolved, contentType, Path.GetFileName(resolved), enableRangeProcessing: true);
                response.Headers.ContentDisposition = "inline";
            }
            return Results.File(resolved, contentType, enableRangeProcessing: true);
        });

        // Ordered listing of every image under <job>/results/ (recursive),
        // captioned per spec/folder, with pass-fail status pulled from the
        // Playwright harvest index when available. Drives the protocol-pane
        // screenshot strip and the lightbox prev/next navigation.
        group.MapGet("/{jobId}/screenshots", (string jobId, string? project, string? watchPath, ScreenshotIndexService screenshots, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var entries = screenshots.ListJobScreenshots(jobId, watchPath);
            return Results.Ok(new TaskScreenshotsResponse
            {
                JobId = jobId,
                Screenshots = entries.ToList()
            });
        });

        // The before and after pictures of the card, matched by view, width and
        // theme, with the marks of results/picture-pairs.json (AGT-5597).
        group.MapGet("/{jobId}/picture-pairs", (string jobId, string? project, string? watchPath, PicturePairService pairs, AgentStudio.Registry.ProjectRegistry projects) =>
            pairs.Read(jobId, ResolveWatchPath(projects, project, watchPath)) is { } response
                ? Results.Ok(response)
                : Results.NotFound());

        // All pictures of the card grouped into scenes, with who judged them and
        // when they were taken. Drives the gallery and Overview (AGT-5869).
        group.MapGet("/{jobId}/pictures", (string jobId, string? project, string? watchPath, TaskScannerService scanner, CardPicturesReader pictures, AgentStudio.Registry.ProjectRegistry projects) =>
            scanner.FindJob(jobId, ResolveWatchPath(projects, project, watchPath)) is { } card
                ? Results.Ok(pictures.Read(card))
                : Results.NotFound());

        // Compatibility image endpoint used by screenshot listings. General
        // result links now use the guarded, sub-path-aware /results route above.
        // Path traversal is rejected inside ResolveScreenshotFile.
        group.MapGet("/{jobId}/screenshot", (string jobId, string? path, string? project, string? watchPath, ScreenshotIndexService screenshots, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            if (string.IsNullOrWhiteSpace(path)) return Results.BadRequest(new { error = "path is required" });
            var (resolved, contentType) = screenshots.ResolveScreenshotFile(jobId, path, watchPath);
            return resolved is null ? Results.NotFound() : Results.File(resolved, contentType);
        });

    }

    /// <summary>
    /// Status for a job-file save that failed on disk. A missing folder or file
    /// means the task moved or vanished under the write (409, reload first);
    /// only a remaining IO failure is the transient lock a client may retry.
    /// </summary>
    internal static IResult SaveFailureResult(IOException ex)
    {
        if (ex is DirectoryNotFoundException or FileNotFoundException)
            return Results.Json(
                new { error = "The task moved while saving. Reload it and save again.", detail = ex.Message },
                statusCode: StatusCodes.Status409Conflict);

        // File was locked by another process (editor, indexer, AV) for longer than
        // the retry window. Surface a tidy 503 instead of a stack-trace modal.
        return Results.Json(
            new { error = "File is temporarily locked by another process — try saving again in a moment.", detail = ex.Message },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static bool TryStripOperationSuffix(string path, string suffix, out string filePath)
    {
        filePath = "";
        if (string.IsNullOrWhiteSpace(path)) return false;

        var normalized = path.Replace('\\', '/').TrimEnd('/');
        var marker = "/" + suffix;
        if (!normalized.EndsWith(marker, StringComparison.OrdinalIgnoreCase))
            return false;

        filePath = normalized[..^marker.Length];
        return !string.IsNullOrWhiteSpace(filePath);
    }

    /// <summary>Response header that names the derived source facts state: ready, warming or unavailable.</summary>
    public const string SourceFactsStateHeader = "X-Source-Facts-State";

    private static IResult HistoryResult(TaskFileLookupResult<IReadOnlyList<TaskFileHistoryEntry>> result, HttpContext context)
    {
        if (!result.Success) return ErrorResult(result, context);
        return Results.Ok(result.Value ?? []);
    }

    private static IResult FileContentResult(TaskFileLookupResult<TaskFileContent> result, HttpContext context)
    {
        if (!result.Success) return ErrorResult(result, context);
        var content = result.Value!;
        return Results.Text(content.Content, content.ContentType, Encoding.UTF8);
    }

    private static IResult ErrorResult<T>(TaskFileLookupResult<T> result, HttpContext? context = null)
    {
        if (result.StatusCode == StatusCodes.Status503ServiceUnavailable && context is not null)
            context.Response.Headers["Retry-After"] = "1";
        var body = new { error = result.Error ?? "File lookup failed." };
        return result.StatusCode switch
        {
            StatusCodes.Status400BadRequest => Results.BadRequest(body),
            StatusCodes.Status404NotFound => Results.NotFound(body),
            StatusCodes.Status503ServiceUnavailable => Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable),
            _ => Results.Json(body, statusCode: result.StatusCode)
        };
    }

}
