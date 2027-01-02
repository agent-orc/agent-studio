using System.Text;
using AgentStudio.Cli;
using AgentStudio.Prompts;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Review;

/// <summary>Supplies local review screenshots and design references to the multimodal one-shot adapter.</summary>
internal static class LocalVisualScreenshotEvidence
{
    internal sealed record Selection(string[] Delivered, IReadOnlyList<DesignReviewReferences.ReferenceImage> References)
    {
        public Selection? Next { get; init; }
        public bool HasCardDesign { get; init; }
        public DesignComparison? Comparison { get; init; }
        public List<CliOneShotImage> Mockups { get; init; } = [];
        public IReadOnlyList<string> Omitted { get; init; } = [];

        /// <summary>The pictures attached to the calls that answered, as paths below the card folder.</summary>
        internal IReadOnlyList<string> Judged(string jobFolderPath, bool secondPass) =>
            [.. Delivered.Concat(secondPass ? Next?.Delivered ?? [] : [])
                .Select(path => Path.GetRelativePath(jobFolderPath, path).Replace('\\', '/'))];
    }

    internal static Selection Select(string jobFolderPath, string? repositoryPath, DateTime? runStartedUtc = null,
        CardDesignReference? design = null)
    {
        design ??= ReadDesign(jobFolderPath);
        var results = Path.Combine(jobFolderPath, "results");
        var directory = new DirectoryInfo(results);
        var files = !directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)
            ? Enumerable.Empty<FileInfo>()
            : directory.EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            })
            .Where(file => VisualReviewEvidence.IsScreenshot(file.Name));
        string Name(FileInfo file) => Path.GetRelativePath(results, file.FullName).Replace('\\', '/');
        bool Latest(FileInfo file) => runStartedUtc is null || file.LastWriteTimeUtc >= runStartedUtc;
        var selection = new VisualScreenshotSelection<FileInfo>(files, Name, Latest, ReadPairs(jobFolderPath, Latest));
        var delivered = new List<string>();
        var additional = new List<string>();
        var mockups = new List<CliOneShotImage>();
        foreach (var (file, picture) in selection.Candidates(design))
        {
            if (!IsReadableImage(file.FullName)) continue;
            if (picture is null)
            {
                selection.Attach(Name(file));
            }
            else
            {
                var image = LoadPicture(jobFolderPath, picture);
                selection.RecordPair(picture, Name(file), image is not null);
                if (image is null) continue;
                mockups.Add(image);
            }
            (selection.SecondPass ? additional : delivered).Add(file.FullName);
        }
        Selection Batch(List<string> paths)
        {
            var references = design is not null ? [] : DesignReviewReferences.Select(repositoryPath,
                paths.Select(path => Path.GetRelativePath(results, path).Replace('\\', '/')),
                VisualReviewEvidence.MaximumImages - paths.Count)
                .Where(reference => IsReadableImage(Path.Combine(repositoryPath!, reference.RelativePath)))
                .ToArray();
            return new([.. paths], references) { HasCardDesign = design is not null };
        }
        return Batch(delivered) with
        {
            Next = additional.Count > 0 ? Batch(additional) with { Omitted = selection.Omitted } : null,
            Omitted = selection.Omitted,
            Comparison = selection.Comparison,
            Mockups = mockups,
        };
    }

    private static string? ReadPairs(string folder, Func<FileInfo, bool> latest)
    {
        var path = Path.Combine(folder, PicturePairFile.RelativePath);
        try
        {
            if (!FilesystemPathBoundary.IsRegularFileUnder(folder, path) || !latest(new FileInfo(path)))
                return null;
            return BoundedFileRead.ReadAllTextOrNull(path, PicturePairFile.MaximumBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static CardDesignReference? ReadDesign(string folder)
    {
        var path = Path.Combine(folder, "prompt.md");
        try
        {
            return FilesystemPathBoundary.IsRegularFileUnder(folder, path)
                ? CardDesignReference.Parse(BoundedFileRead.ReadAllTextOrNull(path, BoundedFileRead.EvidenceTextBytes))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static CliOneShotImage? LoadPicture(string folder, DesignPicture picture)
    {
        var path = Path.Combine(folder, picture.Image);
        try
        {
            if (!FilesystemPathBoundary.IsRegularFileUnder(folder, path)) return null;
            using var stream = File.OpenRead(path);
            if (stream.Length is < 1 or > VisualReviewEvidence.MaximumImageBytes) return null;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return VisualReviewEvidence.ImageMediaType(bytes, path) is { } mediaType
                ? new CliOneShotImage(Convert.ToBase64String(bytes), mediaType) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsReadableImage(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length is < 1 or > 8L * 1024 * 1024) return false;
            var header = ImageHeaderReader.ReadFile(path);
            if (header is null || (long)header.Width * header.Height > 80_000_000) return false;
            return Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".png" => header.Format == "png",
                ".jpg" or ".jpeg" => header.Format == "jpeg",
                ".webp" => header.Format == "webp",
                _ => false,
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    internal static string PromptSection(string jobFolderPath, string? repositoryPath = null, DateTime? runStartedUtc = null)
        => PromptSection(jobFolderPath, repositoryPath, Select(jobFolderPath, repositoryPath, runStartedUtc));

    internal static string PromptSection(string jobFolderPath, string? repositoryPath, Selection selection)
    {
        var paths = selection.Delivered;
        var text = new StringBuilder("\n\n## Attached screenshot images\n");
        if (paths.Length == 0) text.AppendLf("No delivered screenshots were attached to this run.");
        for (var i = 0; i < paths.Length; i++)
            text.AppendLf($"- Image {i + 1}: {Path.GetRelativePath(Path.Combine(jobFolderPath, "results"), paths[i])}");
        text.AppendLf("The numbered images above are attached to this model call in the same order. Inspect their pixels and cite each relevant filename and region.");
        if (selection.Next is { } next)
            text.AppendLf(VisualReviewEvidence.Pending(next.Delivered.Select(path =>
                Path.GetRelativePath(Path.Combine(jobFolderPath, "results"), path).Replace('\\', '/'))));
        if (selection.Omitted.Count > 0)
            text.AppendLf(VisualReviewEvidence.OmissionNote(selection.Omitted));
        if (selection.Comparison is { } comparison)
            text.Append(comparison.Prompt((i, _) => $"Image {paths.Length + i + 1}"));
        if (repositoryPath is not null)
            text.Append(DesignReviewReferences.PromptSection(DesignReviewReferences.LoadSoftRules(repositoryPath),
                selection.References, (i, _) => $"Image {paths.Length + i + 1} (reference)", selection.HasCardDesign));
        return text.ToString();
    }

    internal static IReadOnlyList<CliOneShotImage> Images(string jobFolderPath, string? repositoryPath = null, DateTime? runStartedUtc = null)
    {
        return Images(Select(jobFolderPath, repositoryPath, runStartedUtc), repositoryPath);
    }

    internal static IReadOnlyList<CliOneShotImage> Images(Selection selection, string? repositoryPath) =>
        selection.Delivered
            .Concat(selection.References.Select(reference => Path.Combine(repositoryPath!, reference.RelativePath)))
            .Select(path => new CliOneShotImage(Convert.ToBase64String(File.ReadAllBytes(path)),
                path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png"
                : path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ? "image/webp"
                : "image/jpeg"))
            .Concat(selection.Mockups)
            .ToArray();
}
