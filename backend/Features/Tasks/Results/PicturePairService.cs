using System.Security.Cryptography;
using AgentStudio.Shared;

namespace AgentStudio.Tasks;

/// <summary>Body of <c>GET /api/tasks/{jobId}/picture-pairs</c>.</summary>
public sealed record PicturePairsResponse(string JobId, IReadOnlyList<PicturePairView> Pairs);

public sealed record PicturePairView(
    string View, int Width, string? Theme, PairedPicture Before, PairedPicture After, IReadOnlyList<PictureMark> Marks);

/// <summary>A picture with the address that serves it and its size in pixels, when its header names one.</summary>
public sealed record PairedPicture(string Path, string Url, int? Width, int? Height);

/// <summary>
/// Reads the before and after pairs of a card from its <c>results/</c> folder:
/// the delivered <see cref="PicturePairFile"/> when it is valid, otherwise the
/// pairs of <see cref="PicturePairing"/> without marks (AGT-5597).
/// </summary>
public sealed class PicturePairService(
    ScreenshotIndexService screenshots,
    TaskScannerService scanner,
    TimelineLog timeline,
    ILogger<PicturePairService> logger)
{
    private const string DigestDetail = "sha256";
    private const int LoggedIssues = 5;

    /// <summary>The pairs of a card, or null when the card does not exist.</summary>
    public PicturePairsResponse? Read(string jobId, string? watchPath)
    {
        return scanner.FindJob(jobId, watchPath) is { } task ? Read(task) : null;
    }

    /// <summary>The pairs of a card the caller already holds.</summary>
    internal PicturePairsResponse Read(TaskInfo task)
    {
        var (pictures, pairs) = Delivered(task);
        var byPath = pictures.ToDictionary(picture => picture.RelativePath, StringComparer.Ordinal);
        return new PicturePairsResponse(task.Id, pairs
            .Select(pair => new PicturePairView(pair.View, pair.Width, pair.Theme,
                Picture(byPath[pair.Before]), Picture(byPath[pair.After]), pair.Marks))
            .ToArray());
    }

    /// <summary>Every picture of a card and the pairs among them.</summary>
    internal (IReadOnlyList<TaskScreenshot> Pictures, IReadOnlyList<PicturePair> Pairs) Delivered(TaskInfo task)
    {
        var pictures = screenshots.ListScreenshots(task);
        var file = ReadFile(task.FolderPath, pictures)?.Result;
        return (pictures, file is { IsValid: true }
            ? file.Pairs
            : PicturePairing.Pair(pictures.Select(picture => new DeliveredPicture(picture.RelativePath, picture.Width))));
    }

    /// <summary>
    /// Names a refused file in the log of the card once per file content and
    /// reason, so a repeated delivery adds no second entry. Never throws: the
    /// file is optional and the delivery is already stored.
    /// </summary>
    public void CheckDelivery(TaskInfo task)
    {
        try
        {
            if (ReadFile(task.FolderPath, screenshots.ListScreenshots(task)) is not { Result.IsValid: false } file) return;
            var issues = file.Result.Issues;
            var summary = $"{PicturePairFile.RelativePath} was ignored: {string.Join("; ", issues.Take(LoggedIssues))}"
                + (issues.Count > LoggedIssues ? $"; and {issues.Count - LoggedIssues} more" : string.Empty) + ".";
            if (timeline.ReadAll(task.FolderPath).Any(entry => entry.Kind == TimelineEventKinds.PicturePairsIgnored
                    && entry.Summary == summary && entry.Details?.GetValueOrDefault(DigestDetail) == file.Digest)) return;
            timeline.Append(task.FolderPath, TimelineEventKinds.PicturePairsIgnored, TimelineActors.System, summary,
                details: new Dictionary<string, string> { ["path"] = PicturePairFile.RelativePath, [DigestDetail] = file.Digest });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "picture-pairs-check-failed jobId={JobId}", task.Id);
        }
    }

    private sealed record StoredFile(PicturePairFileResult Result, string Digest);

    /// <summary>The checked file of a card, or null when the card has none.</summary>
    private StoredFile? ReadFile(string taskFolder, IReadOnlyList<TaskScreenshot> pictures)
    {
        var file = new FileInfo(Path.Combine(taskFolder, TaskPaths.ResultsDirName, PicturePairFile.FileName));
        if (!file.Exists) return null;
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return new StoredFile(PicturePairFile.Refused("it is a link"), string.Empty);
        if (file.Length > PicturePairFile.MaximumBytes)
            return new StoredFile(PicturePairFile.Refused(
                $"it has {file.Length} bytes, the limit is {PicturePairFile.MaximumBytes}"), string.Empty);
        try
        {
            var bytes = File.ReadAllBytes(file.FullName);
            return new StoredFile(
                PicturePairFile.Parse(new System.Text.UTF8Encoding(false).GetString(bytes).TrimStart('\uFEFF'),
                    pictures.Select(picture => picture.RelativePath)),
                Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "picture-pairs-read-failed path={Path}", file.FullName);
            return new StoredFile(PicturePairFile.Refused("it could not be read"), string.Empty);
        }
    }

    private static PairedPicture Picture(TaskScreenshot picture)
        => new(picture.RelativePath, picture.Url, picture.Width, picture.Height);
}
