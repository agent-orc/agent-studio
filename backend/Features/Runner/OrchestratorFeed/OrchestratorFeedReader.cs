using System.Globalization;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Docs;
using AgentStudio.Magazine;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.Watcher;

namespace AgentStudio.Runner;

/// <summary>The four row groups of the workspace feed, each newest first.</summary>
internal sealed record OrchestratorFeedResponse(
    IReadOnlyList<OrchestratorFeedRow> Entries,
    IReadOnlyList<OwnerActivityProjection.Entry> OwnerEntries,
    IReadOnlyList<MagazineOwnerAttentionFeedEntry> MagazineEntries,
    IReadOnlyList<TeamChangeFeedRow> TeamEntries)
{
    public OrchestratorFeedResponse Shortened() => new(
        [.. Entries.Select(FeedText.Shorten)], [.. OwnerEntries.Select(FeedText.Shorten)],
        [.. MagazineEntries.Select(FeedText.Shorten)], [.. TeamEntries.Select(FeedText.Shorten)]);
}

/// <summary>
/// The workspace activity feed (AGT-5413). What all readers share is kept
/// without a reader filter: the card order per published index generation, the
/// owner rows of the timelines, and the feedback history per card. Every
/// request then selects what its caller may see and composes the rows from that
/// selection only. A cached part never holds a text or a count that was
/// computed from the projects of another reader.
/// </summary>
public sealed class OrchestratorFeedReader(
    TaskScannerService scanner, OrchestratorLog log, TimelineLog timeline, ProjectDocsService docs,
    SteeringFeedbackProjection feedback, ProjectRegistry projects, PipelineHealthService health,
    MagazineStore magazine, WorkspaceRegistry workspaces, StudioDecisionStore decisions,
    AccessSecurityStore security, WatcherActivityProjector? watcherActivity = null)
{
    /// <summary>
    /// Rows the workspace feed returns. Each journal contributes only its
    /// newest rows of this count, read as a bounded tail (AGT-4821).
    /// </summary>
    internal const int FeedLimit = 500;
    private const int FeedbackCards = 200;
    private static readonly TimeSpan FeedbackWindow = TimeSpan.FromDays(7);

    private sealed record CardOrder(long Revision, IReadOnlyList<TaskInfo> NewestFirst);

    // The revisions below restart with the process, so a tag of an earlier
    // process must never match one of this process.
    private readonly string _instance = Guid.NewGuid().ToString("N");
    private readonly OwnerTimelineIndex _ownerTimelines = new(timeline);
    private long _indexScans;

    /// <summary>Card orders built since the process started, one per index generation.</summary>
    internal long IndexScans => Interlocked.Read(ref _indexScans);

    /// <summary>The caller's selection. Its tag is known before the rows are composed.</summary>
    internal sealed record Selection(string ETag, Func<OrchestratorFeedResponse> Compose);

    internal Selection Select(HttpContext context)
    {
        var access = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var readable = scanner.GetWatchPaths().Where(path => MayRead(path.Name)).ToArray();
        var readableNames = readable.Select(path => path.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var cutoff = DateTime.UtcNow - FeedbackWindow;
        var order = scanner.ReadPerGeneration("orchestrator-feed-cards", 0, OrderCards);
        var cards = order.NewestFirst.TakeWhile(task => task.LastActivity >= cutoff)
            .Where(task => MayRead(task.ProjectName)).Take(FeedbackCards).ToArray();
        var histories = feedback.ReadHistories(cards);
        var owner = scanner.ReadPerGeneration("orchestrator-feed-owner", timeline.Version, _ownerTimelines.Rebuild);

        // Workspace-wide Watcher findings (e.g. quota probe silence/drift) are
        // not attributable to one project; they carry project: null and are
        // visible to every authorized reader (dossier §4a).
        var workspacePath = watcherActivity?.WorkspaceWatchPath();
        // Versions are read before the rows they stand for. A write in between
        // costs the client one more full response and is never hidden by a 304.
        var journals = readable.Select(path => log.ReadVersion(path.Path)).ToArray();
        var workspaceJournal = log.ReadVersion(workspacePath ?? "");

        // These sources have no version. They are small, so their rows are read
        // now and their content is part of the tag.
        var pushes = readable.Select(path => health.ResultPushEntries(path.Name, path.Path)
            .Select(entry => OrchestratorFeedRow.From(path.Name, path.Path, entry)).ToArray()).ToArray();
        var dossiers = readableNames.SelectMany(name => docs.GetPublishedWikiWorkbenches(name)
            .Select(dossier => OwnerActivityProjection.FromDossier(name, dossier)).OfType<OwnerActivityProjection.Entry>())
            .ToArray();
        // ED-11: articles that ask the owner to act. Each Magazine scope is
        // authorized before its titles or counts are read, and the row cap
        // applies after that check.
        var articles = MagazineOwnerAttentionFeed.Read(context, magazine, projects, workspaces);
        var team = TeamChanges(context);

        var etag = BoardReadValidator.FormatETag(BoardReadValidator.Compose(
            "orchestrator-feed", _instance,
            "index=" + Number(order.Revision),
            "owner=" + Number(owner.Revision),
            "readable=" + JsonSerializer.Serialize(readable.Select(path => new[] { path.Name, path.Path })),
            "feedback=" + string.Join(',', histories.Select(history => Number(history.Revision))),
            "journals=" + string.Join(',', journals),
            "workspace=" + workspaceJournal,
            "pushes=" + JsonSerializer.Serialize(pushes),
            "dossiers=" + JsonSerializer.Serialize(dossiers),
            "magazine=" + JsonSerializer.Serialize(articles),
            "team=" + JsonSerializer.Serialize(team)));

        return new Selection(etag, () => new OrchestratorFeedResponse(
            readable.SelectMany((path, i) => JournalRows(path.Name, path.Path).Concat(pushes[i]))
                .Concat(string.IsNullOrWhiteSpace(workspacePath) ? [] : JournalRows(null, workspacePath))
                .Concat(OrchestratorFeedRow.FromSteering(cards.Zip(histories)))
                .OrderByDescending(row => row.Ts).Take(FeedLimit).ToArray(),
            owner.Rows.Where(row => readableNames.Contains(row.Project)).Take(FeedLimit)
                .Concat(dossiers)
                .OrderByDescending(row => row.Ts).Take(FeedLimit).ToArray(),
            articles, team));

        bool MayRead(string? project)
        {
            var name = project ?? "";
            if (!access.TryGetValue(name, out var allowed))
                access[name] = allowed = ProjectAccessAuthorization.ShowsProject(context, project, projects);
            return allowed;
        }

        IEnumerable<OrchestratorFeedRow> JournalRows(string? project, string path)
            => log.ReadLatest(path, FeedLimit)
                .Select(entry => OrchestratorFeedRow.From(project, project is null ? null : path, entry));
    }

    /// <summary>
    /// The full text of one row of the caller's own feed, or null. The row's
    /// text id decides between rows that share project, time and topic. A row
    /// whose text changed since the list was read answers with its current text.
    /// </summary>
    internal OrchestratorFeedEntryResponse? FindEntry(
        HttpContext context, string? project, DateTime ts, string topic, string? textId)
    {
        var feed = Select(context).Compose();
        var matches = feed.Entries.Cast<IFeedRow>()
            .Concat(feed.OwnerEntries).Concat(feed.MagazineEntries).Concat(feed.TeamEntries)
            .Where(row => row.Ts.Ticks == ts.Ticks
                && string.Equals(row.Topic, topic, StringComparison.Ordinal)
                && string.Equals(row.Project ?? "", project ?? "", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        // Without a match by text id, several candidates stay ambiguous: no answer is better than another row's text.
        var row = matches.FirstOrDefault(row => FeedText.Identity(row) == textId)
            ?? (matches.Length == 1 || string.IsNullOrEmpty(textId) ? matches.FirstOrDefault() : null);
        return row is null ? null : new(row.Project, row.Ts, row.Topic, row.Summary, row.Reasoning);
    }

    private CardOrder OrderCards(TaskIndexPublication index)
    {
        TaskIndexWork.SnapshotRows(index.Live.Count + index.Archive.Count);
        return new CardOrder(Interlocked.Increment(ref _indexScans),
            index.Live.Concat(index.Archive).Where(task => !task.Fixture)
                .OrderByDescending(task => task.LastActivity).ToArray());
    }

    private TeamChangeFeedRow[] TeamChanges(HttpContext context)
        => StudioDecisionContext.Owner(context, security) is null
            ? []
            : decisions.TeamDecisions()
                .Where(record => StudioDecisionEndpoints.IsTopChange(record)
                    && StudioDecisionEndpoints.CanReadProject(context, record.Project, projects))
                .Select(record => new TeamChangeFeedRow(
                    record.Project is { } id ? projects.FindById(id)?.DisplayName : null,
                    record.Timeline[0].AtUtc, "decision", "Team change",
                    record.Question, record.Timeline[0].Reasons, record.Id))
                .Take(FeedLimit).ToArray();

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
}
