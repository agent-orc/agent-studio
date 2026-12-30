using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// GET /api/v1/runs/{runId}/artifacts: the delivered pictures of the run's card,
/// for the runner that holds the review of the run.
/// </summary>
internal sealed class ListRunArtifactsHandler(RunScreenshotCatalog catalog)
{
    public IResult Handle(HttpContext context, string runId)
    {
        var (run, screenshots, refusal) = catalog.Open(context, runId);
        if (refusal is not null) return refusal;
        var includeEarlier = RunScreenshotCatalog.IncludeEarlier(context);
        return Results.Ok(screenshots.Select(screenshot =>
        {
            using var content = screenshot.File.OpenRead();
            return new Contract.ArtifactDto(
                screenshot.ArtifactId,
                run!.AttemptId,
                screenshot.Name,
                screenshot.MediaType,
                Convert.ToHexStringLower(SHA256.HashData(content)),
                content.Length,
                screenshot.ArtifactId,
                run.LastFence,
                screenshot.File.LastWriteTimeUtc,
                FromReviewedRun: includeEarlier ? screenshot.File.LastWriteTimeUtc >= run.CreatedAt : null);
        }).ToArray());
    }
}
