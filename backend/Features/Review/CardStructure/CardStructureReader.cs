using AgentStudio.CodeQuality;
using AgentStudio.Diagnostics;
using AgentStudio.Integration;

namespace AgentStudio.Review;

/// <summary>
/// Joins the change of a card with the stored code quality measurement (AGT-5862).
/// It starts no Git process, no measurement and no model call. The result is kept
/// by the card's change and the reports it was read from, so a later read neither
/// reads the reports nor the patches again.
/// </summary>
public sealed class CardStructureReader(
    GitCardFactReader git, ProjectSettingsService settings, CardIntegrationReader integrations, CodeQualityService quality)
    : IBoundedCacheOwner
{
    private const long CacheBytes = 16L * 1024 * 1024;
    private readonly ByteBudgetLruCache<CardStructureResponse> _views = new(CacheBytes);

    public IEnumerable<BoundedCacheReading> BoundedCaches()
    {
        yield return BoundedCacheReading.Of(nameof(CardStructureReader), "card-structures", _views,
            "git facts store and code quality reports");
    }

    /// <summary>The view, or null while Git facts are still missing.</summary>
    internal (CardStructureResponse? View, GitPublishedFacts? Facts) Read(TaskInfo card)
    {
        var facts = TaskGitFactReads.Facts(git, card, settings);
        if (facts is null) return (null, null);
        var misses = new List<GitFactWork>();
        var change = TaskGitFactReads.Change(card, facts, misses);
        if (TaskGitFactReads.Queue(git, card, misses)) return (null, facts);
        if (change is null)
            return (CardStructureResponse.Empty(TaskIntegrationStatusService.AttributedCommits(card).Count == 0
                ? CardTestDeliveryStates.None : CardTestDeliveryStates.Unavailable), facts);

        var view = Structure(card, facts, change, misses);
        var integration = integrations.Read(card, facts, change.HeadSha, misses);
        CardMeasuredAt? Dated(CardMeasuredAt? measured) => measured is null ? null : measured with
            { OlderThanChange = CardIntegrationReader.IsOlder(facts, measured.Commit, integration, change.HeadSha, misses) };
        view = view is null ? null : view with { Measurement = Dated(view.Measurement), Coverage = Dated(view.Coverage) };
        return (TaskGitFactReads.Queue(git, card, misses) ? null : view, facts);
    }

    /// <summary>Everything that the change and the reports decide. Whether the reports are older is not known here.</summary>
    private CardStructureResponse? Structure(TaskInfo card, GitPublishedFacts facts, GitCardChange change, List<GitFactWork> misses)
    {
        var key = string.Join('\n', card.ProjectName, TaskGitFactReads.ChangeId(facts, change), change.HeadSha,
            quality.ReportKey(card.ProjectName));
        if (_views.TryGet(key, _ => true, out var known)) return known;

        var files = TaskGitFactReads.ChangeFiles(git, facts, change, misses)?.Files;
        var lines = TaskGitFactReads.ChangeLines(git, facts, change, CardParts.IsProduct, misses);
        if (files is null || lines is null) return null;
        var (measurement, coverage) = quality.Reports(card.ProjectName);
        var view = CardParts.Build(files, measurement, coverage) with
        {
            HeadSha = change.HeadSha,
            Created = NewThings.Read(lines),
            UnreadFiles = lines.Paths.Count(path => !lines.HasEveryLine(path)),
        };
        _views.Set(key, view, EstimatedBytes(view));
        return view;
    }

    private static long EstimatedBytes(CardStructureResponse view)
        => 1024 + 256L * view.Parts.Count + 256L * view.Links.Count
            + view.Files.Sum(file => 160L + 2 * file.Path.Length)
            + view.Created.Sum(thing => 96L + 2 * thing.Name.Length);
}
