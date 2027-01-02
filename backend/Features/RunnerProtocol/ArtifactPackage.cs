using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.RunnerProtocol;

/// <summary>
/// Decides which files of an upload package the server refuses, from the
/// request alone and before anything is stored (AGT-5484).
/// </summary>
internal static class ArtifactPackage
{
    /// <summary>The refusal of <paramref name="artifact"/>, as if it were sent alone, or null when it can be stored.</summary>
    public static ArtifactRefusal? Refusal(RunnerArtifactUpload artifact, long maxFileBytes)
    {
        var size = ArtifactTransferPolicy.DecodedLength(artifact.ContentBase64);
        if (size > maxFileBytes)
            return new ArtifactRefusal(artifact.Path, StatusCodes.Status413PayloadTooLarge,
                JsonSerializer.Serialize(ArtifactRequestLimitMiddleware.ProblemBody(maxFileBytes, size)));
        try
        {
            var path = ArtifactIngestionEndpoints.NormalizeResultsPath(artifact.Path);
            using var content = new MemoryStream();
            ArtifactIngestionEndpoints.DecodeBase64(artifact.ContentBase64 ?? string.Empty, content, artifact.Path);
            var bytes = content.ToArray();
            if (!string.IsNullOrWhiteSpace(artifact.Sha256))
                ArtifactIngestionEndpoints.RequireDigest(artifact, SHA256.HashData(bytes));
            if (ArtifactIngestionEndpoints.IsText(path)) ArtifactIngestionEndpoints.RedactTextArtifact(path, bytes);
            return null;
        }
        catch (ArtifactIngestException refused)
        {
            return new ArtifactRefusal(artifact.Path, StatusCodes.Status400BadRequest,
                CredentialRedactor.Redact(refused.Message));
        }
    }
}
