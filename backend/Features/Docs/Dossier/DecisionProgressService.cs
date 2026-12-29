using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Goals;
using AgentStudio.Registry;
using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Docs;

/// <summary>
/// A confirmed answer of a document. <see cref="Entry"/> is null for a question that stands only in the page.
/// <see cref="OwnText"/> is the answer in the person's own words, which chooses no option and so starts no card.
/// </summary>
internal sealed record ConfirmedAnswer(string Id, IReadOnlyList<string> OptionIds, DocumentDecisionEntry? Entry, DateTime? AnsweredAtUtc,
    string? OwnText = null);

/// <summary>One answer of the last days with its step, for the phone.</summary>
internal sealed record RecentDecisionAnswer(WorkbenchListItem Document, string DecisionId, string Title, string Answer,
    DateTime AnsweredAtUtc, string Step);

/// <summary>
/// Reads what the cards of a confirmed answer say about its progress (AGT-5557). It writes nothing.
/// The step itself comes from <see cref="DecisionProgressPolicy"/>.
/// </summary>
public sealed class DecisionProgressService(ProjectDocsService docs, TaskScannerService scanner, ProjectRegistry projects,
    TimelineLog timeline, DeployService deploy, ProductStateService productState, GoalService goals,
    ILogger<DecisionProgressService> logger)
{
    /// <summary>
    /// The document with the progress of every confirmed decision entry, and with the responsible member
    /// for the confirmed answers that stand only in the page.
    /// </summary>
    public WorkbenchListItem Describe(string projectName, WorkbenchListItem document)
    {
        var answers = Answers(document);
        if (answers.Count == 0) return document;
        var project = ResolveTaskProject(projects, scanner, projectName, null, allowLegacyProjectAlias: true).Project;
        var live = new Lazy<Func<string, bool?>>(() => project is null ? _ => null : DeployedNow(project.Name));
        var planner = new Lazy<string?>(() => Planner(projectName, document));
        var byEntry = answers.Where(answer => answer.Entry is not null).ToDictionary(answer => answer.Entry!, answer =>
        {
            var cards = Cards(answer, project?.WatchPath, live);
            return DecisionProgressPolicy.Of(cards, cards.Count == 0 ? planner.Value : null);
        }, ReferenceEqualityComparer.Instance);
        return document with
        {
            DecisionEntries = document.DecisionEntries?.Select(entry =>
                byEntry.TryGetValue(entry, out var progress) ? entry with { Progress = progress } : entry).ToArray(),
            PlannedBy = answers.Any(answer => answer.Entry is null) ? planner.Value : null,
        };
    }

    /// <summary>
    /// The answers of the published documents since <paramref name="since"/>, newest first. It starts no
    /// Git: the live state comes from the delivery facts the background refresh publishes, so an answer
    /// stays at "checked" until they are there.
    /// </summary>
    internal IReadOnlyList<RecentDecisionAnswer> Recent(ProjectRecord project, DateTime since)
    {
        if (docs.PublishedDecisionWorkbenches(project) is not { } published) return [];
        var live = new Lazy<Func<string, bool?>>(() => productState.CardViews(project.DisplayName) is { } views
            ? key => DecisionProgressPolicy.Live(views.GetValueOrDefault(key), hasProduction: true) : _ => null);
        var recent = new List<RecentDecisionAnswer>();
        foreach (var document in published.Catalogue.Items.Where(item => item.Valid))
        {
            var answers = Answers(document).Where(answer => answer.AnsweredAtUtc >= since).ToArray();
            if (answers.Length == 0) continue;
            // Only a question without an entry has its words in the page alone.
            var points = answers.All(answer => answer.Entry is not null) || document.EntryFormat != DossierEntryFormats.Html ? []
                : WorkbenchDecisionPointCounter.Points(published.Read(document.Id)?.Html ?? "", includeDecided: true);
            recent.AddRange(answers.Select(answer =>
            {
                var point = answer.Entry is null ? points.FirstOrDefault(candidate => candidate.Id == answer.Id) : null;
                string Option(string id) => answer.Entry?.Options.GetValueOrDefault(id)
                    ?? point?.Options.FirstOrDefault(option => option.GetAttribute("data-option-id")?.Trim() == id)?.TextContent ?? id;
                return new RecentDecisionAnswer(document, answer.Id,
                    answer.Entry?.Question ?? answer.Entry?.Title
                        ?? point?.Element.QuerySelector("h1,h2,h3,h4,h5,h6,legend")?.TextContent ?? document.Title,
                    answer.OwnText ?? string.Join(", ", answer.OptionIds.Select(Option)), answer.AnsweredAtUtc!.Value,
                    DecisionProgressPolicy.Of(Cards(answer, project.StorageLocation, live)).Step);
            }));
        }
        return recent.OrderByDescending(answer => answer.AnsweredAtUtc)
            .ThenBy(answer => answer.Document.Id, StringComparer.Ordinal).ThenBy(answer => answer.DecisionId, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Every confirmed answer of the document: the recorded responses, then the entries that the register
    /// decided. A comment beside no answer and a superseded entry are no answer.
    /// </summary>
    internal static IReadOnlyList<ConfirmedAnswer> Answers(WorkbenchListItem document)
    {
        var settled = document.Status is "decided" or "documented" or "archived"
            || document.Decision is { State: "succeeded" } decision && decision.Outcome != "record-only";
        var responses = (settled ? document.Decision?.Responses : null) ?? document.RecordedResponses;
        var answers = responses.Where(response => response.IsAnswered)
            .Select(response => new ConfirmedAnswer(response.DecisionId, response.SelectedOptionIds,
                DocumentDecisionEntries.Find(document.DecisionEntries, response.DecisionId),
                Time(response.AnsweredAt ?? (settled ? document.Decision?.ConfirmedAt : null)),
                response.OwnAnswer ? response.Comment : null))
            .Where(answer => answer.Entry?.Status != "superseded")
            .DistinctBy(answer => answer.Entry?.Id ?? answer.Id, StringComparer.OrdinalIgnoreCase).ToList();
        answers.AddRange((document.DecisionEntries ?? [])
            .Where(entry => entry is { Status: "decided", SelectedOption: not null } && answers.All(answer => answer.Entry != entry))
            .Select(entry => new ConfirmedAnswer(entry.Id, [entry.SelectedOption!], entry, Time(entry.ConfirmedAt))).ToArray());
        return answers;
    }

    private IReadOnlyList<DecisionCardProgress> Cards(ConfirmedAnswer answer, string? watchPath, Lazy<Func<string, bool?>> live) =>
        DocumentOptionCards.Keys(answer.Entry, answer.OptionIds).Select(key =>
        {
            if (watchPath is null || scanner.FindJob(key, watchPath) is not { } card)
                return new DecisionCardProgress(new(key, null, null, null));
            var completed = card.State == TaskStates.Completed || card.State == TaskStates.Archive && ArchivedAfterCompletion(card);
            var started = completed || DecisionProgressPolicy.Started(card);
            // Nothing that never ran is deployed, so a waiting card does not ask for the delivery facts.
            return new DecisionCardProgress(new(key, card.Title, card.State, started ? live.Value(key) : null),
                started, completed, DecisionProgressPolicy.Hold(card));
        }).ToArray();

    /// <summary>The archive holds finished and abandoned cards; the lane before it tells them apart.</summary>
    private bool ArchivedAfterCompletion(TaskInfo card) =>
        timeline.ReadLaneHistory(card.FolderPath).LastOrDefault(row => row.Details?.GetValueOrDefault("to") == TaskStates.Archive)
            ?.Details?.GetValueOrDefault("from") == TaskStates.Completed;

    private Func<string, bool?> DeployedNow(string projectName)
    {
        try
        {
            if (deploy.Environments(projectName)?.Any(environment => environment.Kind == EnvironmentKinds.Production) != true)
                return _ => null;
            var views = (deploy.Cards(projectName) ?? []).GroupBy(view => view.CardKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            return key => DecisionProgressPolicy.Live(views.GetValueOrDefault(key), hasProduction: true);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            // Damaged delivery files must not hide the document and its answers.
            logger.LogWarning(error, "The live state of the cards of {Project} could not be read.", projectName);
            return _ => null;
        }
    }

    private string? Planner(string projectName, WorkbenchListItem document) =>
        document.Goals.Select(goal => goals.Get(projectName, goal)?.Responsible)
            .FirstOrDefault(responsible => responsible is { Filled: true, Name.Length: > 0 })?.Name;

    private static DateTime? Time(string? text) =>
        DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var time) ? time.UtcDateTime : null;
}
