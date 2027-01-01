using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using static AgentStudio.Review.V1ReviewPlaneEndpoints;
using AgentStudio.Tasks;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>One delivered picture. The path comes from the folder listing, never from a request.</summary>
internal sealed record RunScreenshot(string ArtifactId, string Name, string MediaType, FileInfo File)
{
    public static string IdOf(string name)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..32];
}

/// <summary>
/// The delivered pictures of a run's card, for the runner that reviews the run (AGT-5419).
/// Both artifact read routes admit the caller and select the pictures here.
/// </summary>
internal sealed class RunScreenshotCatalog(
    AttemptAuthorityService authority,
    TaskScannerService scanner,
    ProjectRegistry projects)
{
    /// <summary>Returns the run and its pictures, or the refusal the route answers with.</summary>
    public (RunAttemptDto? Run, IReadOnlyList<RunScreenshot> Screenshots, IResult? Refusal) Open(
        HttpContext context, string runId)
    {
        if (authority.GetRun(runId) is not { } run)
            return Refuse(StatusCodes.Status404NotFound, "run-not-found", "Run was not found.");
        // A missing folder is not an empty delivery: the card moved or is gone.
        if (FindTask(scanner, run.TaskKey) is not { } task || !Directory.Exists(task.FolderPath))
            return Refuse(StatusCodes.Status404NotFound, "run-not-found", "The card of this run was not found.");

        var runner = RunnerProjectBinding.Runner(context);
        if (!RunnerProjectBinding.Allows(runner, ReviewAttemptProject(run.TaskKey, projects, scanner), projects))
            return Refuse(StatusCodes.Status403Forbidden, "runner-project-denied",
                "The Runner credential is not bound to this project.");
        if (!authority.ListActiveReviewAttempts().Any(review =>
                string.Equals(review.SourceRunAttemptId, run.AttemptId, StringComparison.OrdinalIgnoreCase)
                && (runner is null || string.Equals(review.Lease?.ExecutorId, runner.RunnerId, StringComparison.Ordinal))))
            return Refuse(StatusCodes.Status403Forbidden, "review-lease-required",
                "A runner may read the pictures of a run only while it holds the lease of its review.");

        return (run, Select(task.FolderPath, run.CreatedAt, IncludeEarlier(context)), null);
    }

    internal static bool IncludeEarlier(HttpContext context) =>
        string.Equals(context.Request.Query["includeEarlier"], "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The pictures written since the run was created, or every picture of the
    /// card when the run wrote none or the reviewer requests earlier evidence.
    /// Links are skipped, so no entry leaves <c>results/</c>.
    /// </summary>
    internal static IReadOnlyList<RunScreenshot> Select(string taskFolder, DateTime runCreatedAt, bool includeEarlier = false)
    {
        var results = new DirectoryInfo(Path.Combine(taskFolder, TaskPaths.ResultsDirName));
        if (!results.Exists || results.Attributes.HasFlag(FileAttributes.ReparsePoint)) return [];
        var all = results.EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false,
            })
            .Where(file => Contract.VisualReviewEvidence.IsScreenshot(file.Name)
                || (includeEarlier && file.DirectoryName == results.FullName && file.Name == PicturePairFile.FileName
                    && file.LastWriteTimeUtc >= runCreatedAt && file.Length <= PicturePairFile.MaximumBytes))
            .Select(file =>
            {
                var name = Path.GetRelativePath(taskFolder, file.FullName)
                    .Replace(Path.DirectorySeparatorChar, '/');
                return new RunScreenshot(RunScreenshot.IdOf(name), name, MediaType(file.Extension), file);
            })
            .OrderBy(screenshot => screenshot.Name, StringComparer.Ordinal)
            .ToArray();
        if (includeEarlier) return all;
        var ofRun = all.Where(screenshot => screenshot.File.LastWriteTimeUtc >= runCreatedAt).ToArray();
        return ofRun.Length > 0 ? ofRun : all;
    }

    private static string MediaType(string extension) => extension.ToLowerInvariant() switch
    {
        ".json" => "application/json",
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "image/jpeg",
    };

    private static (RunAttemptDto?, IReadOnlyList<RunScreenshot>, IResult?) Refuse(int status, string code, string message)
        => (null, [], Results.Json(new Contract.ApiError(code, message), statusCode: status));
}
