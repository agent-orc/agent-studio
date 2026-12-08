using AgentStudio.Pipeline;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>The review CLI starts in the full checkout of the immutable delivery.</summary>
public static class ConceptDossierReviewMaterial
{
    public static string Render(string taskFolder, string? changedDirectory)
    {
        var entry = new[]
        {
            ConceptWorkbenchStore.Read(taskFolder)?.RepoRelativeEntrypoint,
            ConceptDossierContract.Read(taskFolder).RepoRelativePath,
            changedDirectory is null ? null : changedDirectory + "/index.html",
        }.Select(ConceptDossierContract.NormalizePath).FirstOrDefault(ConceptDossierContract.IsDossierPath);
        if (entry is null && changedDirectory is null && ConceptSmallStoryContract.IsDeclared(taskFolder))
            return ConceptDossierSnapshotSpan.Wrap(SmallStory(taskFolder));
        var location = entry is null
            ? "Locate the delivered index.html and workbench.json using the task brief and changed paths."
            : $"Start with `{entry}` and `{entry[..entry.LastIndexOf('/')]}/workbench.json`.";
        return ConceptDossierSnapshotSpan.Wrap(location + "\n" + ConceptRemoteReviewPolicy.WorkspaceInstructions);
    }

    /// <summary>Bound of each small-story file copied into the prompt.</summary>
    internal const int SmallStoryFileCharacters = 120_000;

    /// <summary>
    /// A small story has no Dossier in the checkout: its declaration and page
    /// live in the card's results, so the material carries both.
    /// </summary>
    private static string SmallStory(string taskFolder)
    {
        var review = ConceptSmallStoryContract.Review(taskFolder);
        var builder = new System.Text.StringBuilder()
            .AppendLine("This delivery is a small story: it changes no repository file and has no Dossier, "
                + "which is correct for a small story. Judge the declaration and the attached page below "
                + "instead of a Dossier. A small story is one UI wish with at most "
                + ConceptSmallStoryContract.MaxCards + " cards and no open decision; "
                + "a small story that needs a decision or more cards is a `block`.")
            .AppendLine();
        if (!review.IsComplete)
            builder.AppendLine("Contract findings: " + review.Summary).AppendLine();
        AppendFile(builder, taskFolder, ConceptSmallStoryContract.DeclarationRelativePath, "json");
        if (review.Story?.Page is { Length: > 0 } page && ConceptSmallStoryContract.NormalizePage(page) is { } normalized)
            AppendFile(builder, taskFolder, normalized, "html");
        return builder.ToString();
    }

    private static void AppendFile(System.Text.StringBuilder builder, string taskFolder, string relativePath, string fence)
    {
        string text;
        try { text = File.ReadAllText(Path.Combine(taskFolder, relativePath.Replace('/', Path.DirectorySeparatorChar))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            builder.AppendLine($"`{relativePath}` could not be read: {ex.Message}").AppendLine();
            return;
        }
        var cut = text.Length > SmallStoryFileCharacters;
        builder.AppendLine($"### `{relativePath}`{(cut ? $" (first {SmallStoryFileCharacters} characters)" : "")}")
            .AppendLine()
            .AppendLine("```" + fence)
            .AppendLine(cut ? text[..SmallStoryFileCharacters] : text)
            .AppendLine("```")
            .AppendLine();
    }
}
