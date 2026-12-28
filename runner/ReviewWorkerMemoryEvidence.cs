using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// The raises and stops of a review worker's memory limit (AGT-5623). A review
/// ships no run log, so the lines wait in the worker directory, survive a
/// daemon restart, and travel as an artifact of the review report.
/// </summary>
internal static class ReviewWorkerMemoryEvidence
{
    internal const string FileName = ReviewArtifactNames.WorkerMemory;

    public static void Append(string workerDirectory, string line, DateTimeOffset at)
        => File.AppendAllText(Path.Combine(workerDirectory, FileName),
            at.ToString("yyyy-MM-dd'T'HH:mm:ss'Z' ", CultureInfo.InvariantCulture) + line + "\n");

    public static ReviewExecutionEvidence Attach(
        ReviewExecutionEvidence evidence, string workerDirectory, Action<string> log)
    {
        byte[] content;
        try
        {
            var path = Path.Combine(workerDirectory, FileName);
            if (!File.Exists(path)) return evidence;
            content = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log($"review worker memory evidence unavailable: {exception.Message}");
            return evidence;
        }
        return evidence with
        {
            Artifacts =
            [
                .. evidence.Artifacts,
                new ReviewArtifactEvidenceDto(ReviewArtifactNames.WorkerMemory, "text/plain",
                    Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(), content.LongLength,
                    Convert.ToBase64String(content)),
            ],
        };
    }
}
