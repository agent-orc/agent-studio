using System.Text;
using AgentStudio.Cli;
using AgentStudio.Prompts;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Shared;

namespace AgentStudio.Review;

/// <summary>Supplies local review screenshots and design references to the multimodal one-shot adapter.</summary>
internal static class LocalVisualScreenshotEvidence
{
    internal sealed record Selection(string[] Delivered, IReadOnlyList<DesignReviewReferences.ReferenceImage> References)
    {
        public IReadOnlyList<string> Omitted { get; init; } = [];
    }

    internal static Selection Select(string jobFolderPath, string? repositoryPath, DateTime? runStartedUtc = null)
    {
        var results = Path.Combine(jobFolderPath, "results");
        var directory = new DirectoryInfo(results);
        if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return new([], []);
        var files = directory.EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            })
            .Where(file => VisualReviewEvidence.IsScreenshot(file.Name));
        string Name(FileInfo file) => Path.GetRelativePath(results, file.FullName).Replace('\\', '/');
        var selection = new VisualScreenshotSelection<FileInfo>(files, Name,
            file => runStartedUtc is null || file.LastWriteTimeUtc >= runStartedUtc);
        var delivered = new List<string>();
        foreach (var file in selection.Candidates())
        {
            if (delivered.Count == VisualReviewEvidence.MaximumImages) break;
            if (!IsReadableImage(file.FullName)) continue;
            delivered.Add(file.FullName);
            selection.Attach(Name(file));
        }
        var references = DesignReviewReferences.Select(repositoryPath,
                delivered.Select(path => Path.GetRelativePath(results, path).Replace('\\', '/')),
                VisualReviewEvidence.MaximumImages - delivered.Count)
            .Where(reference => IsReadableImage(Path.Combine(repositoryPath!, reference.RelativePath)))
            .ToArray();
        return new([.. delivered], references) { Omitted = selection.Omitted };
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
        if (selection.Omitted.Count > 0)
            text.AppendLf(VisualReviewEvidence.OmissionNote(selection.Omitted));
        if (repositoryPath is not null)
            text.Append(DesignReviewReferences.PromptSection(DesignReviewReferences.LoadSoftRules(repositoryPath),
                selection.References, (i, _) => $"Image {paths.Length + i + 1} (reference)"));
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
            .ToArray();
}
