using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentRunner;

/// <summary>
/// Places the source run's screenshot artifacts beside the disposable review checkout.
/// The daemon prepares the bundle and a detached worker runs the plan, so the
/// captured list is persisted as <c>visual-evidence/index.json</c> and the
/// worker reloads it instead of relying on daemon memory (AGT-3718).
/// </summary>
internal static class VisualReviewScreenshotBundle
{
    internal const string DirectoryName = "visual-evidence";
    internal const string IndexFileName = "index.json";
    internal const string NoScreenshots = "No delivered screenshots were attached to this run.";
    private const int MaximumImages = VisualReviewEvidence.MaximumImages;
    private const int MaximumFailureDetails = 8;
    private const long MaximumImageBytes = VisualReviewEvidence.MaximumImageBytes;
    private const long MaximumTotalBytes = 100L * 1024 * 1024;

    internal static async Task<string> CaptureAsync(TaskServerClient client, string runId,
        string attemptRoot, Action<string> log, CancellationToken ct, CardDesignReference? design = null)
    {
        try
        {
            return await CaptureAsync(await client.ListRunArtifactsAsync(runId, ct, includeEarlier: true),
                (artifact, token) => client.GetArtifactContentAsync(runId, artifact.ArtifactId, token, includeEarlier: true),
                attemptRoot, ct, design,
                design?.TaskKey is { Length: > 0 } key
                    ? (file, token) => client.ReadTaskAttachmentAsync(key, file, MaximumImageBytes, token)
                    : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log($"visual screenshot evidence unavailable: {ex.Message}");
            var index = new VisualScreenshotIndex([], [$"Delivered screenshots could not be loaded: {ex.Message}"], ex.Message,
                Comparison: design is null ? null : new(design.Source, [],
                    [design.Problem ?? "The delivered screenshots could not be loaded for design comparison."], []));
            try { await WriteIndexAsync(attemptRoot, index, ct); }
            catch (Exception writeEx) when (writeEx is IOException or UnauthorizedAccessException)
            {
                log($"visual screenshot index not written: {writeEx.Message}");
            }
            return Render(index, Path.Combine(attemptRoot, DirectoryName));
        }
    }

    internal static async Task<string> CaptureAsync(IReadOnlyList<ArtifactDto> runArtifacts,
        Func<ArtifactDto, CancellationToken, Task<ArtifactContentDto?>> readContent,
        string attemptRoot, CancellationToken ct, CardDesignReference? design = null,
        Func<string, CancellationToken, Task<byte[]>>? readPicture = null)
    {
        var artifacts = runArtifacts.Where(VisualReviewEvidence.IsScreenshot).ToArray();
        // A legacy list with no run ids is one delivery. File timestamps inside
        // a single delivery never determine the order of its views.
        var latestRun = artifacts.Where(item => !string.IsNullOrWhiteSpace(item.RunId))
            .OrderByDescending(item => item.CreatedAt).ThenBy(item => item.RunId, StringComparer.Ordinal)
            .FirstOrDefault()?.RunId;
        bool Latest(ArtifactDto item) => item.FromReviewedRun ?? (latestRun is null || item.RunId == latestRun);
        var manifest = runArtifacts.FirstOrDefault(item => item.Name == PicturePairFile.RelativePath
            && Latest(item) && item.SizeBytes is > 0 and <= PicturePairFile.MaximumBytes);
        var pairs = manifest is null ? null : await ReadPairsAsync(manifest, readContent, ct);
        var selection = new VisualScreenshotSelection<ArtifactDto>(artifacts, item => item.Name, Latest, pairs);
        var directory = Path.Combine(attemptRoot, DirectoryName);
        if (artifacts.Length == 0 && design is null)
        {
            var empty = new VisualScreenshotIndex([], []);
            await WriteIndexAsync(attemptRoot, empty, ct);
            return Render(empty, directory);
        }
        Directory.CreateDirectory(directory);
        var copiedImages = new List<VisualScreenshot>();
        var additional = new List<VisualScreenshot>();
        var failures = new List<string>();
        var omittedBySize = 0;
        var failedCount = 0;
        void AddFailure(string detail)
        {
            failedCount++;
            if (failures.Count < MaximumFailureDetails) failures.Add(detail);
        }
        // Only an after screenshot that did not arrive explains missing evidence.
        string? transferError = null;
        void NoteTransferError(ArtifactDto artifact, string detail)
        {
            if (VisualReviewEvidence.IsAfterScreenshot(artifact.Name)) transferError ??= detail;
        }
        long total = 0;
        var copied = 0;
        foreach (var (artifact, picture) in selection.Candidates(design))
        {
            if (artifact.SizeBytes > MaximumImageBytes || total + artifact.SizeBytes > MaximumTotalBytes)
            {
                omittedBySize++;
                continue;
            }
            string? pendingPath = null;
            try
            {
                var content = await readContent(artifact, ct);
                if (content is null)
                {
                    AddFailure($"- {JsonSerializer.Serialize(artifact.Name)}: unavailable");
                    NoteTransferError(artifact, "Artifact fetch failed (HTTP 404)");
                    continue;
                }
                var bytes = Convert.FromBase64String(content.ContentBase64);
                var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (bytes.LongLength != artifact.SizeBytes
                    || !string.Equals(sha, artifact.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    AddFailure($"- {JsonSerializer.Serialize(artifact.Name)}: integrity check failed");
                    continue;
                }
                var mediaType = VisualReviewEvidence.ImageMediaType(bytes, artifact.Name);
                if (mediaType is null)
                {
                    AddFailure($"- {JsonSerializer.Serialize(artifact.Name)}: invalid image");
                    continue;
                }
                var extension = Path.GetExtension(artifact.Name).ToLowerInvariant();
                var stage = VisualReviewEvidence.IsAfterScreenshot(artifact.Name) ? "after" : "before";
                var fileName = $"{stage}-image-{copied + 1:D2}{extension}";
                var path = Path.Combine(directory, fileName);
                pendingPath = Path.Combine(directory, $"capture-{Guid.NewGuid():N}.tmp");
                await File.WriteAllBytesAsync(pendingPath, bytes, ct);
                File.Move(pendingPath, path, overwrite: true);
                pendingPath = path;
                if (picture is null)
                {
                    selection.Attach(artifact.Name);
                }
                else
                {
                    var written = await CopyPictureAsync(directory, selection.Comparison!.Pairs.Count, picture, readPicture, ct);
                    selection.RecordPair(picture, artifact.Name, written);
                    if (!written) continue;
                }
                pendingPath = null;
                total += bytes.LongLength;
                copied++;
                (selection.SecondPass ? additional : copiedImages).Add(new VisualScreenshot(artifact.Name, fileName, mediaType, Theme(artifact.Name)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AddFailure($"- {JsonSerializer.Serialize(artifact.Name)}: unavailable ({ex.GetType().Name})");
                NoteTransferError(artifact, ex.Message);
            }
            finally
            {
                if (pendingPath is not null)
                {
                    try { File.Delete(pendingPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
        if (failedCount > failures.Count)
            failures.Add($"- {failedCount - failures.Count} more failed screenshots omitted from this list.");
        if (omittedBySize > 0)
            failures.Add($"- {omittedBySize} screenshots omitted by the {MaximumImageBytes / (1024 * 1024)} MiB per-image or " +
                $"{MaximumTotalBytes / (1024 * 1024)} MiB total size limit.");
        if (selection.Remaining == 0 && selection.Omitted.Count > failedCount + omittedBySize)
            failures.Add($"- Additional screenshots were omitted by the {(additional.Count > 0 ? 2 : 1) * MaximumImages}-image review limit.");

        var captured = new VisualScreenshotIndex(copiedImages, failures, transferError, selection.Omitted, selection.Comparison,
            additional.Count > 0 ? additional : null);
        await WriteIndexAsync(attemptRoot, captured, ct);
        return Render(captured, directory);
    }

    /// <summary>
    /// Rebuilds the evidence the preparing process captured. A missing index
    /// means no capture ran for this attempt.
    /// </summary>
    internal static string LoadEvidence(string attemptRoot)
    {
        var directory = Path.Combine(attemptRoot, DirectoryName);
        var indexPath = Path.Combine(directory, IndexFileName);
        if (!File.Exists(indexPath)) return NoScreenshots;
        VisualScreenshotIndex? index;
        try { index = JsonSerializer.Deserialize<VisualScreenshotIndex>(File.ReadAllText(indexPath), IndexJson); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return $"Delivered screenshot index could not be read: {ex.Message}";
        }
        if (index is null) return "Delivered screenshot index could not be read: the index is empty.";
        return Render(index, directory);
    }

    private static async Task<string?> ReadPairsAsync(ArtifactDto file,
        Func<ArtifactDto, CancellationToken, Task<ArtifactContentDto?>> readContent, CancellationToken ct)
    {
        try
        {
            var content = await readContent(file, ct);
            if (content?.ContentBase64 is not { } encoded
                || encoded.Length > 4 * ((PicturePairFile.MaximumBytes + 2) / 3))
                return null;
            var bytes = Convert.FromBase64String(encoded);
            return bytes.Length <= PicturePairFile.MaximumBytes && bytes.LongLength == file.SizeBytes
                && Convert.ToHexStringLower(SHA256.HashData(bytes))
                .Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)
                ? Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF') : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException
            or TaskServerException or FormatException or InvalidDataException or JsonException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static VisualScreenshotIndex? Continuation(string attemptRoot) =>
        ReadIndex(attemptRoot) is { Additional.Count: > 0 } index
            ? new(index.Additional, [], Omitted: index.Omitted) : null;

    private static string Render(VisualScreenshotIndex index, string directory)
    {
        var lines = new List<string>();
        var unavailable = new List<string>();
        foreach (var screenshot in index.Screenshots ?? [])
        {
            // The index names a file inside its own directory; never follow a
            // path that leaves it.
            var path = Path.Combine(directory, Path.GetFileName(screenshot.Path));
            if (!File.Exists(path))
            {
                unavailable.Add($"- {JsonSerializer.Serialize(screenshot.Name)}: unavailable after preparation");
                continue;
            }
            var theme = string.IsNullOrEmpty(screenshot.Theme) ? string.Empty : $" ({screenshot.Theme} theme)";
            lines.Add($"- {JsonSerializer.Serialize(screenshot.Name)}: {JsonSerializer.Serialize(path)}{theme}");
        }
        if (index.Additional is { Count: > 0 })
            lines.Add(VisualReviewEvidence.Pending(index.Additional.Select(image => image.Name)));
        if (index.Omitted is { Count: > 0 })
            unavailable.Add("- " + VisualReviewEvidence.OmissionNote(index.Omitted));
        var text = string.Join('\n', lines.Concat(unavailable).Concat(index.Notes ?? []));
        return text.Length == 0 ? NoScreenshots : text;
    }

    private static async Task WriteIndexAsync(string attemptRoot, VisualScreenshotIndex index, CancellationToken ct)
    {
        var directory = Path.Combine(attemptRoot, DirectoryName);
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $"index-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporaryPath, JsonSerializer.Serialize(index, IndexJson), ct);
            File.Move(temporaryPath, Path.Combine(directory, IndexFileName), overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static readonly JsonSerializerOptions IndexJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static string PicturePath(string directory, int index, DesignPicture image)
        => Path.Combine(directory, $"mockup-{index + 1:D2}{Path.GetExtension(image.Image).ToLowerInvariant()}");

    private static async Task<bool> CopyPictureAsync(string directory, int index, DesignPicture picture,
        Func<string, CancellationToken, Task<byte[]>>? readPicture, CancellationToken ct)
    {
        if (readPicture is null) return false;
        var temporary = Path.Combine(directory, $"capture-{Guid.NewGuid():N}.tmp");
        try
        {
            var bytes = await readPicture(picture.FileName, ct);
            if (VisualReviewEvidence.ImageMediaType(bytes, picture.Image) is null) return false;
            await File.WriteAllBytesAsync(temporary, bytes, ct);
            File.Move(temporary, PicturePath(directory, index, picture), overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TaskServerException
            or HttpRequestException or InvalidDataException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A failed temporary copy is absent from the index. Attempt cleanup removes the directory.
            }
        }
    }

    internal static DesignComparison? Comparison(string attemptRoot, CardDesignReference? expected = null)
    {
        var index = ReadIndex(attemptRoot);
        if (index?.Comparison is not { } comparison)
            return expected is null ? null : new(expected.Source, [],
                [expected.Problem ?? "Card design evidence index unavailable after preparation."], []);
        var directory = Path.Combine(attemptRoot, DirectoryName);
        for (var i = 0; i < comparison.Pairs.Count; i++)
        {
            var pair = comparison.Pairs[i];
            if (!File.Exists(PicturePath(directory, i, pair.Picture))
                || !index.Screenshots.Any(item => item.Name == pair.Screenshot
                    && File.Exists(Path.Combine(directory, Path.GetFileName(item.Path)))))
                comparison.Concerns.Add($"{pair.Picture.Label}: pair unavailable after preparation");
        }
        return comparison;
    }

    /// <summary>Reads <c>light</c> or <c>dark</c> from screenshot names such as <c>after-1920-light.png</c>.</summary>
    internal static string? Theme(string name) => DesignReviewReferences.Theme(name);

    internal static bool HasReadableAfterScreenshot(string attemptRoot)
    {
        var directory = Path.Combine(attemptRoot, DirectoryName);
        if (ReadIndex(attemptRoot) is not { } index) return false;
        return index.Screenshots.Concat(index.Additional ?? []).Any(image =>
            VisualReviewEvidence.IsAfterScreenshot(image.Name)
            && File.Exists(Path.Combine(directory, Path.GetFileName(image.Path))));
    }

    /// <summary>
    /// Delivered names of the pictures the reviewer received in the passes that
    /// answered (AGT-5869). Null when no index tells which ones those were.
    /// </summary>
    internal static IReadOnlyList<string>? JudgedPictures(string attemptRoot, bool secondPass)
    {
        var directory = Path.Combine(attemptRoot, DirectoryName);
        return ReadIndex(attemptRoot) is not { } index ? null
            : [.. index.Screenshots.Concat(secondPass ? index.Additional ?? [] : [])
                .Where(image => File.Exists(Path.Combine(directory, Path.GetFileName(image.Path))))
                .Select(image => image.Name)];
    }

    /// <summary>Why delivered screenshots did not reach this attempt; null when no transfer failed.</summary>
    internal static string? TransferError(string attemptRoot) => ReadIndex(attemptRoot)?.TransferError;

    /// <summary>
    /// Delivered names of the screenshots copied for this attempt, read from
    /// its index; empty when no index exists or it cannot be read.
    /// </summary>
    private static IReadOnlyList<string> CapturedNames(string? attemptRoot)
        => attemptRoot is null ? []
            : ReadIndex(attemptRoot)?.Screenshots?.Select(screenshot => screenshot.Name).ToArray() ?? [];

    private static VisualScreenshotIndex? ReadIndex(string attemptRoot)
    {
        var indexPath = Path.Combine(attemptRoot, DirectoryName, IndexFileName);
        try
        {
            return File.Exists(indexPath)
                ? JsonSerializer.Deserialize<VisualScreenshotIndex>(File.ReadAllText(indexPath), IndexJson)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static string PromptSection(string screenshotEvidence, string repositoryPath, string? attemptRoot = null,
        CardDesignReference? expected = null, VisualScreenshotIndex? continuation = null)
    {
        if (continuation is not null)
            screenshotEvidence = Render(continuation, Path.Combine(attemptRoot!, DirectoryName));
        var text = new StringBuilder();
        text.AppendLf("\n## Delivered screenshot files");
        text.AppendLf(screenshotEvidence);
        text.AppendLf("Open the absolute paths above with the image-viewing tool. The filename before each path is the citation to use in the verdict. If none is available, return a concern naming missing screenshot evidence.");
        // AGT-5040: the Studio design rules file replaced the hard-rules page;
        // repositories without it keep the older page.
        var productRules = new[] { "docs/quality/design/studio-design-rules.md", "docs/quality/design/style-guide-hard-rules.md" }
            .FirstOrDefault(path => File.Exists(Path.Combine(repositoryPath, path)));
        if (productRules is not null)
        {
            text.AppendLf($"\n## Applicable product visual rules ({productRules})");
            text.AppendLf(File.ReadAllText(Path.Combine(repositoryPath, productRules)));
        }
        var adminRules = Path.Combine(repositoryPath, "docs/operations/admin-design-guideline/index.html");
        if (File.Exists(adminRules))
        {
            text.AppendLf("\n## Applicable admin design rules (docs/operations/admin-design-guideline/index.html)");
            foreach (Match match in Regex.Matches(File.ReadAllText(adminRules), @"(?s)<li>.*?</li>"))
            {
                var plain = Regex.Replace(match.Value, "<[^>]+>", " ");
                if (plain.Contains("MUST", StringComparison.Ordinal)
                    && (plain.Contains("flat", StringComparison.OrdinalIgnoreCase)
                        || plain.Contains("theme", StringComparison.OrdinalIgnoreCase)
                        || plain.Contains("contrast", StringComparison.OrdinalIgnoreCase)
                        || plain.Contains("spacing", StringComparison.OrdinalIgnoreCase)
                        || plain.Contains("width", StringComparison.OrdinalIgnoreCase)))
                    text.AppendLf(Regex.Replace(plain, @"\s+", " ").Trim());
            }
        }
        // AGT-5041: soft rules as a checklist and the Increment 3 reference of
        // each delivered view, within the review's image limit.
        var rules = DesignReviewReferences.LoadSoftRules(repositoryPath);
        if (attemptRoot is not null && Comparison(attemptRoot, expected) is { } comparison)
        {
            var directory = Path.GetFullPath(Path.Combine(attemptRoot, DirectoryName));
            if (continuation is null)
                text.Append(comparison.Prompt((i, pair) => JsonSerializer.Serialize(PicturePath(directory, i, pair.Picture))));
            text.Append(DesignReviewReferences.PromptSection(rules, [], (_, _) => string.Empty, cardDesign: true));
            return text.ToString();
        }
        var captured = continuation?.Screenshots.Select(image => image.Name).ToArray() ?? CapturedNames(attemptRoot);
        var references = DesignReviewReferences.Select(repositoryPath, captured, MaximumImages - captured.Count);
        text.Append(DesignReviewReferences.PromptSection(rules, references,
            (_, reference) => JsonSerializer.Serialize(Path.GetFullPath(Path.Combine(repositoryPath, reference.RelativePath)))));
        return text.ToString();
    }
}

/// <summary>
/// Persisted form of the screenshots captured for one review attempt.
/// <c>TransferError</c> is set when the server did not hand over a delivered
/// screenshot; an index written before AGT-5419 has none.
/// </summary>
internal sealed record VisualScreenshotIndex(
    IReadOnlyList<VisualScreenshot> Screenshots,
    IReadOnlyList<string> Notes,
    string? TransferError = null,
    IReadOnlyList<string>? Omitted = null,
    DesignComparison? Comparison = null,
    IReadOnlyList<VisualScreenshot>? Additional = null);

/// <summary>
/// One copied screenshot: the delivered artifact name used as citation, the
/// file name inside <c>visual-evidence/</c>, the media type proven by the image
/// header, and the theme read from the name when it names one.
/// </summary>
internal sealed record VisualScreenshot(string Name, string Path, string MediaType, string? Theme);
