using System.Text.Json;

namespace AgentStudio.Concept;

/// <summary>
/// The declaration a concept run writes when its result is a small story:
/// one UI wish, at most <see cref="ConceptSmallStoryContract.MaxCards"/>
/// cards, and no open decision. The page is attached to the concept card
/// instead of becoming a repository Dossier (Owner decision E7, 2026-12-07).
/// </summary>
public sealed record ConceptSmallStory
{
    public int SchemaVersion { get; init; } = 1;
    public string Title { get; init; } = "";
    public string? Summary { get; init; }

    /// <summary>The attached page, as a task-relative <c>results/...html</c> path.</summary>
    public string Page { get; init; } = "";

    /// <summary>The planned cards, created as children of the concept card in this order.</summary>
    public List<ConceptImplementationTask> Cards { get; init; } = [];
}

public sealed record ConceptSmallStoryReview(
    bool IsComplete,
    ConceptSmallStory? Story,
    IReadOnlyList<string> Findings)
{
    public string Summary => IsComplete
        ? $"Small story '{Story!.Title}' with {Story.Cards.Count} card(s); page `{Story.Page}` attached to the card."
        : string.Join(" ", Findings);
}

/// <summary>
/// Deterministic contract of the small-story path of a concept run. A concept
/// delivery that changes no repository file and carries
/// <see cref="DeclarationRelativePath"/> is a small story: placement records
/// "small story" as the card's no-dossier reason, keeps the page on the card,
/// and creates the cards as children of the concept card. A delivery that
/// changes the repository is always a Dossier delivery.
/// </summary>
public static class ConceptSmallStoryContract
{
    /// <summary>The most cards a small story may plan. More cards need a Dossier.</summary>
    public const int MaxCards = 5;

    /// <summary>The no-dossier reason placement records for a small story.</summary>
    public const string Reason = "small story";

    public const string DeclarationRelativePath = "results/small-story.json";

    private const string ResultsPrefix = "results/";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    public static bool IsDeclared(string taskFolder)
        => File.Exists(DeclarationPath(taskFolder));

    public static ConceptSmallStoryReview Review(string taskFolder)
    {
        var findings = new List<string>();
        ConceptSmallStory? story;
        try
        {
            story = JsonSerializer.Deserialize<ConceptSmallStory>(
                File.ReadAllText(DeclarationPath(taskFolder)), JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new(false, null, [$"{DeclarationRelativePath} is invalid: {ex.Message}"]);
        }
        if (story is null)
            return new(false, null, [$"{DeclarationRelativePath} is empty."]);

        if (string.IsNullOrWhiteSpace(story.Title))
            findings.Add($"{DeclarationRelativePath} title is required.");

        var page = NormalizePage(story.Page);
        if (page is null)
            findings.Add($"{DeclarationRelativePath} page must name an .html file under results/.");
        else if (!File.Exists(Path.Combine(taskFolder, page.Replace('/', Path.DirectorySeparatorChar))))
            findings.Add($"The small story page {page} does not exist in the card results.");

        var cards = story.Cards ?? [];
        if (cards.Count == 0)
            findings.Add("A small story plans at least one card.");
        else if (cards.Count > MaxCards)
            findings.Add($"A small story plans at most {MaxCards} cards; this one plans {cards.Count}. Deliver a Dossier instead.");
        for (var i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            if (card.Decision is not null)
                findings.Add($"cards[{i}] is a decision. A small story has no open decision; deliver a Dossier instead.");
            else if (string.IsNullOrWhiteSpace(card.Title) || string.IsNullOrWhiteSpace(card.PromptMarkdown))
                findings.Add($"cards[{i}] requires title and promptMarkdown.");
            else if (DossierImplementationCardPolicy.Validate(card) is { } scopeFinding)
                findings.Add($"cards[{i}] is not workflow-sized: {scopeFinding}");
        }
        findings.AddRange(DossierImplementationCardPolicy.ValidateDependencies(cards)
            .Select(finding => finding.Replace("implementationTasks[", "cards[", StringComparison.Ordinal)));

        story = story with { Page = page ?? story.Page, Cards = cards };
        return findings.Count == 0 ? new(true, story, []) : new(false, story, findings);
    }

    /// <summary>
    /// The page as <c>results/&lt;file&gt;.html</c>. A bare file name is read
    /// relative to the results directory; any other location is refused.
    /// </summary>
    public static string? NormalizePage(string? page)
    {
        if (string.IsNullOrWhiteSpace(page)) return null;
        var normalized = page.Trim().Replace('\\', '/');
        if (!normalized.StartsWith(ResultsPrefix, StringComparison.OrdinalIgnoreCase))
            normalized = ResultsPrefix + normalized;
        if (normalized.Contains("..", StringComparison.Ordinal)
            || normalized.Contains("//", StringComparison.Ordinal)
            || normalized.Length <= ResultsPrefix.Length
            || Path.IsPathRooted(normalized[ResultsPrefix.Length..])
            || !(normalized.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                 || normalized.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        return ResultsPrefix + normalized[ResultsPrefix.Length..];
    }

    private static string DeclarationPath(string taskFolder)
        => Path.Combine(AgentStudio.Shared.TaskPaths.ResultsDir(taskFolder), "small-story.json");
}
