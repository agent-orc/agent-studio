using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// GET /api/v1/runs/{runId}/artifacts/{artifactId}/content: one picture that
/// <see cref="ListRunArtifactsHandler"/> lists, within the review's image size limit.
/// </summary>
internal sealed class GetRunArtifactContentHandler(RunScreenshotCatalog catalog)
{
    public IResult Handle(HttpContext context, string runId, string artifactId)
    {
        var (run, screenshots, refusal) = catalog.Open(context, runId);
        if (refusal is not null) return refusal;
        if (screenshots.FirstOrDefault(item => string.Equals(item.ArtifactId, artifactId, StringComparison.Ordinal))
            is not { } screenshot)
            return Results.NotFound(new Contract.ApiError("artifact-not-found", "Artifact was not found."));
        var limit = screenshot.Name == AgentStudio.Tasks.PicturePairFile.RelativePath
            ? AgentStudio.Tasks.PicturePairFile.MaximumBytes : Contract.VisualReviewEvidence.MaximumImageBytes;
        if (screenshot.File.Length > limit)
            return Results.Json(new Contract.ApiError("artifact-too-large",
                    $"The picture has {screenshot.File.Length} bytes; the limit is {limit}."),
                statusCode: StatusCodes.Status413PayloadTooLarge);

        var bytes = File.ReadAllBytes(screenshot.File.FullName);
        return Results.Ok(new Contract.ArtifactContentDto(
            screenshot.ArtifactId,
            run!.AttemptId,
            screenshot.Name,
            screenshot.MediaType,
            Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Convert.ToBase64String(bytes),
            bytes.LongLength));
    }
}
