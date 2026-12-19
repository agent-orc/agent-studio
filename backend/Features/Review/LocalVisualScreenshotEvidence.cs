using System.Text;
using AgentStudio.Cli;
using AgentStudio.Prompts;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Shared;

namespace AgentStudio.Review;

/// <summary>Supplies local review screenshots and design references to the multimodal one-shot adapter.</summary>
internal static class LocalVisualScreenshotEvidence
{
    private const int MaximumImages = 8;

    /// <summary>
    /// The images attached to one visual-review call, in attachment order:
    /// delivered screenshots, then the Increment 3 references (AGT-5041). Within
    /// the eight-image limit after screenshots come first, references for them
    /// next, and before screenshots take the slots that remain.
    /// </summary>
    internal sealed record Selection(string[] Delivered, IReadOnlyList<DesignReviewReferences.ReferenceImage> References);

    internal static Selection Select(string jobFolderPath, string? repositoryPath)
    {
        var results = Path.Combine(jobFolderPath, "results");
        if (!Directory.Exists(results)) return new([], []);
        var readable = Directory.EnumerateFiles(results, "*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.Ordinal)
            .Where(IsReadableImage)
            .ToArray();
        var after = readable.Where(path => VisualReviewEvidence.IsAfterScreenshot(
            Path.GetRelativePath(results, path))).Take(MaximumImages).ToArray();
        var references = DesignReviewReferences.Select(repositoryPath,
                after.Select(path => Path.GetRelativePath(results, path).Replace('\\', '/')),
                MaximumImages - after.Length)
            .Where(reference => IsReadableImage(Path.Combine(repositoryPath!, reference.RelativePath)))
            .ToArray();
        var before = readable.Where(path => !VisualReviewEvidence.IsAfterScreenshot(
            Path.GetRelativePath(results, path))).Take(MaximumImages - after.Length - references.Length);
        return new([.. after, .. before], references);
    }

    private static string[] Paths(string jobFolderPath) => Select(jobFolderPath, null).Delivered;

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

    internal static string PromptSection(string jobFolderPath, string? repositoryPath = null,
        DesignReviewReferences.SoftRuleSet? rules = null)
    {
        var selection = Select(jobFolderPath, repositoryPath);
        var paths = selection.Delivered;
        var text = new StringBuilder("\n\n## Attached screenshot images\n");
        if (paths.Length == 0) text.AppendLf("No delivered screenshots were attached to this run.");
        for (var i = 0; i < paths.Length; i++)
            text.AppendLf($"- Image {i + 1}: {Path.GetRelativePath(Path.Combine(jobFolderPath, "results"), paths[i])}");
        text.AppendLf("The numbered images above are attached to this model call in the same order. Inspect their pixels and cite each relevant filename and region.");
        if (repositoryPath is not null)
            text.Append(DesignReviewReferences.PromptSection(rules ?? DesignReviewReferences.LoadSoftRules(repositoryPath),
                selection.References, (i, _) => $"Image {paths.Length + i + 1} (reference)"));
        return text.ToString();
    }

    internal static IReadOnlyList<CliOneShotImage> Images(string jobFolderPath, string? repositoryPath = null)
    {
        return Images(Select(jobFolderPath, repositoryPath), repositoryPath);
    }

    internal static IReadOnlyList<CliOneShotImage> Images(Selection selection, string? repositoryPath) =>
        selection.Delivered
            .Concat(selection.References.Select(reference => Path.Combine(repositoryPath!, reference.RelativePath)))
            .Select(path => new CliOneShotImage(Convert.ToBase64String(File.ReadAllBytes(path)),
                path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png"
                : path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ? "image/webp"
                : "image/jpeg"))
            .ToArray();

    internal static bool HasAfterScreenshot(string jobFolderPath) =>
        Paths(jobFolderPath).Any(path =>
            VisualReviewEvidence.IsAfterScreenshot(Path.GetRelativePath(
                Path.Combine(jobFolderPath, "results"), path)));
}
