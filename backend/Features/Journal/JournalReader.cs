using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Improvements;
using AgentStudio.Milestones;
using AgentStudio.Operator;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.Data.Sqlite;

namespace AgentStudio.Journal;

/// <summary>Null fields do not filter.</summary>
internal sealed record JournalQuery(string? Kind = null, string? WorkspaceId = null, string? ProjectId = null);

/// <summary>The last entry of a page. Entries that arrive later do not move the next page.</summary>
internal sealed record JournalCursor(DateTime At, string Id)
{
    internal static bool TryParse(string value, out JournalCursor? cursor)
    {
        cursor = null;
        var split = value.IndexOf('_');
        if (split <= 0 || split == value.Length - 1
            || !long.TryParse(value.AsSpan(0, split), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTime.MaxValue.Ticks) return false;
        cursor = new(new DateTime(ticks, DateTimeKind.Utc), value[(split + 1)..]);
        return true;
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{At.Ticks}_{Id}");
}

/// <summary>
/// The journal (AGT-5599): it builds its entries from the stored deploy records, quick changes, milestones,
/// improvement checks and open decisions at every read. It stores no copy, calls no model and reads the
/// pictures only for the entries it returns.
/// </summary>
internal sealed class JournalReader(ProjectRegistry projects, TaskScannerService scanner, DeployRecordStore deployRecords,
    InstanceDeployService instance, ProjectEnvironmentService environments, QuickChangeService quickChanges, MilestoneService milestones,
    MilestoneStore milestoneStore, TimelineLog timeline, PicturePairService pictures, DecisionBriefList decisions,
    ILogger<JournalReader> logger)
{
    internal const int PageSize = 30;

    /// <summary>The Docker deploy reports the update of the runner hosts as an attempt of its own; people see no change.</summary>
    private const string HostUpdatePrefix = "hosts-";

    /// <summary>When a check closed, by card. A closed check never changes, so its timeline is read once.</summary>
    private readonly ConcurrentDictionary<string, DateTime> _closedAt = new(StringComparer.Ordinal);

    /// <summary>One event before its texts and pictures are read.</summary>
    private sealed record Event(string Id, string Kind, DateTime At, Func<JournalEntry> Build);

    internal async Task<JournalPage> Read(HttpContext context, JournalQuery query, JournalCursor? before, int limit, CancellationToken ct)
    {
        var scope = Scope(context, query);
        var unread = new List<string>();
        var events = (await Events(context, query, scope, unread, ct))
            .OrderByDescending(item => item.At).ThenBy(item => item.Id, StringComparer.Ordinal)
            .Where(item => before is null || item.At < before.At
                || item.At == before.At && string.CompareOrdinal(item.Id, before.Id) > 0)
            .Take(limit + 1).ToArray();
        var shown = events.Take(limit).ToArray();
        return new(shown.Select(item => item.Build()).ToArray(),
            events.Length > limit ? new JournalCursor(shown[^1].At, shown[^1].Id).ToString() : null,
            before is null ? Steps(scope, unread) : null, unread.Count == 0 ? null : unread);
    }

    /// <summary>One entry by its id, for an address that names it; null when it does not exist or the person may not read it.</summary>
    internal async Task<JournalEntry?> Find(HttpContext context, string id, CancellationToken ct)
        => (await Events(context, new(), Scope(context, new()), [], ct)).FirstOrDefault(item => item.Id == id)?.Build();

    /// <summary>The readable projects of the query with their cards.</summary>
    private IReadOnlyList<ProjectCards> Scope(HttpContext context, JournalQuery query)
    {
        var readable = projects.List().Where(project => !project.Archived
                && (query.ProjectId is null || project.Id == query.ProjectId)
                && (query.WorkspaceId is null || project.WorkspaceId == query.WorkspaceId)
                && MayRead(context, project)).ToArray();
        var cards = scanner.ScanAllJobsWithArchive().GroupBy(card => card.WatchPath, StringComparer.Ordinal)
            .Select(group => (Project: projects.FindByStorageLocation(group.Key)?.Id, Cards: group))
            .ToLookup(group => group.Project, group => group.Cards);
        return readable.Select(project => new ProjectCards(project,
            cards[project.Id].SelectMany(group => group).GroupBy(KeyOf, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase))).ToArray();
    }

    internal bool MayRead(HttpContext context, ProjectRecord project)
        => ProjectAccessAuthorization.AllowsTasks(context, [project.Id], IamPermissions.ProjectRead, projects);

    private sealed record ProjectCards(ProjectRecord Project, IReadOnlyDictionary<string, TaskInfo> Cards)
    {
        internal JournalCard Card(string key) => new(key, Cards.GetValueOrDefault(key)?.Title is { Length: > 0 } title ? title : key);
    }

    private async Task<IReadOnlyList<Event>> Events(HttpContext context, JournalQuery query, IReadOnlyList<ProjectCards> scope,
        List<string> unread, CancellationToken ct)
    {
        var events = new List<Event>();
        bool Wants(string kind) => query.Kind is null || query.Kind == kind;
        if (Wants(JournalKinds.Changed))
        {
            events.AddRange(Source("deploys", unread, () => Deploys(scope, unread)));
            events.AddRange(Source("quick changes", unread, () => scope.SelectMany(QuickChanges)));
            events.AddRange(Source("milestones", unread, () => scope.SelectMany(Milestones)));
        }
        if (Wants(JournalKinds.Learned))
            events.AddRange(Source("improvements", unread, () => scope.SelectMany(Learned)));
        if (Wants(JournalKinds.Waits))
        {
            var waiting = await decisions.Waiting(context, ct);
            var visible = scope.Select(item => item.Project.Id).ToHashSet(StringComparer.Ordinal);
            events.AddRange(waiting.Items.Where(item => item.Project is null
                    ? query.ProjectId is null : visible.Contains(item.Project)).Select(Waits));
            if (waiting.Unread > 0) unread.Add("decisions");
        }
        return events;
    }

    /// <summary>A source that cannot be read is named in the answer, and the other sources still show.</summary>
    private IReadOnlyList<Event> Source(string name, List<string> unread, Func<IEnumerable<Event>> read)
    {
        try
        {
            return read().ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or SqliteException)
        {
            logger.LogWarning(exception, "journal-source-unreadable source={Source}", name);
            unread.Add(name);
            return [];
        }
    }

    private IEnumerable<Event> Deploys(IReadOnlyList<ProjectCards> scope, List<string> unread)
        => ReachedPeople(scope, unread).Select(deploy => Changed($"deploy:{deploy.Record.Id}", deploy.At, deploy.Cards, deploy.Record.CardsShipped ?? [], () =>
            new(null, Version(deploy.Record), null, deploy.Record.Responsible,
                [new(JournalLinkKinds.Deploy, deploy.Record.Id, Version(deploy.Record))])));

    /// <summary>The successful deploys to people. An environment that is no longer declared stays in the history.</summary>
    private IEnumerable<(DeployRecord Record, DateTime At, ProjectCards Cards)> ReachedPeople(IReadOnlyList<ProjectCards> scope,
        List<string> unread)
    {
        var byId = scope.ToDictionary(item => item.Project.Id, StringComparer.Ordinal);
        var source = new Lazy<string?>(() => instance.SourceProject);
        var elsewhere = new Dictionary<string, IReadOnlySet<string>?>(StringComparer.Ordinal);
        foreach (var record in deployRecords.Records())
        {
            if (record is not { Outcome: "succeeded", EndedAtUtc: { } ended }) continue;
            if ((record.Project ?? source.Value) is not { } name || projects.FindByIdOrDisplayName(name) is not { } project
                || !byId.TryGetValue(project.Id, out var cards)) continue;
            if (record.Project is null && record.Id.StartsWith(HostUpdatePrefix, StringComparison.Ordinal)) continue;
            if (record.Project is not null && record.EnvironmentId is { } environment)
            {
                if (!elsewhere.TryGetValue(project.Id, out var others))
                {
                    elsewhere[project.Id] = others = NotProduction(project);
                    if (others is null) unread.Add("deploys of " + project.DisplayName);
                }
                if (others?.Contains(environment) != false) continue;
            }
            yield return (record, ended.UtcDateTime, cards);
        }
    }

    /// <summary>The declared environments that people do not use; null when a declaration is broken, so the other projects still show.</summary>
    private IReadOnlySet<string>? NotProduction(ProjectRecord project)
    {
        try
        {
            return (environments.DeclarationsWithoutGit(project.DisplayName) ?? [])
                .Where(item => item.Kind != "production").Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        }
        catch (JsonException exception)
        {
            logger.LogWarning(exception, "journal-environments-unreadable project={Project}", project.Id);
            return null;
        }
    }

    private static string Version(DeployRecord record)
        => "Version " + (string.IsNullOrWhiteSpace(record.Version) ? record.ToCommit[..9] : record.Version.Trim());

    private IEnumerable<Event> QuickChanges(ProjectCards cards)
        => (quickChanges.Records(cards.Project.DisplayName) ?? []).Where(change => change.Live is not null).Select(change =>
        {
            var item = Changed($"quick:{cards.Project.Id}:{change.CardKey}", change.Live!.AtUtc, cards, [change.CardKey], () =>
                new(null, change.CardKey, null, cards.Cards.GetValueOrDefault(change.CardKey)?.Quick?.By, []));
            return change.State != QuickChangeStates.TakenBack ? item
                : item with { Build = () => item.Build() with { TakenBack = true } };
        });

    private IEnumerable<Event> Milestones(ProjectCards cards)
        => (milestones.ResolveProject(cards.Project.DisplayName) is { } name ? milestoneStore.List(name) : [])
            .Where(milestone => milestone.State == MilestoneStates.Confirmed)
            .Select(milestone => Changed($"milestone:{cards.Project.Id}:{milestone.Id}", milestone.DecidedAt ?? milestone.CreatedAt, cards,
                (milestone.SourceKind == MilestoneSourceKinds.Concept ? new[] { milestone.SourceRef } : [])
                    .Concat(milestone.UiChange.Views.Select(view => view.After.CardKey))
                    .Concat(milestone.Decisions.Where(link => link.Relation == MilestoneDecisionRelations.Card).Select(link => link.CardKey))
                    .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                () => new(milestone.Name, milestone.Name, milestone.Story, milestone.DecidedBy ?? milestone.ProposedBy,
                    [new(JournalLinkKinds.Milestone, milestone.Id, milestone.Id),
                        .. milestone.DecisionRecordKey is { } key ? [new JournalLink(JournalLinkKinds.DecisionRecord, key, key)] : Array.Empty<JournalLink>()])));

    /// <param name="Title">The stored title of the source; null when it has none and the entry takes that of a card.</param>
    /// <param name="Fallback">The title when no card is known either.</param>
    private sealed record ChangeFacts(string? Title, string Fallback, string? Summary, string? Responsible, IReadOnlyList<JournalLink> Links);

    /// <summary>
    /// A change with the first picture pair of its cards. A deploy and a quick change have no title of their own:
    /// they are named after the card of the picture, or after their first card.
    /// </summary>
    private Event Changed(string id, DateTime at, ProjectCards cards, IReadOnlyList<string> keys, Func<ChangeFacts> read)
        => new(id, JournalKinds.Changed, Utc(at), () =>
        {
            var facts = read();
            var picture = keys.Select(key => cards.Cards.GetValueOrDefault(key)).OfType<TaskInfo>()
                .Select(FirstPicture).FirstOrDefault(found => found is not null);
            var lead = facts.Title is not null ? null : picture?.CardKey ?? keys.FirstOrDefault(cards.Cards.ContainsKey) ?? keys.FirstOrDefault();
            return Entry(id, JournalKinds.Changed, at, cards.Project.Id, cards.Project.DisplayName,
                facts.Title ?? (lead is null ? facts.Fallback : cards.Card(lead).Title),
                lead is null ? facts.Summary : cards.Cards.GetValueOrDefault(lead)?.Summary, facts.Responsible,
                lead is null ? facts.Links : [new(JournalLinkKinds.Card, lead, lead), .. facts.Links]) with
            {
                Picture = picture,
                Cards = keys.Where(key => !string.Equals(key, lead, StringComparison.OrdinalIgnoreCase)).Select(cards.Card).ToArray(),
            };
        });

    private JournalPicture? FirstPicture(TaskInfo card)
    {
        try
        {
            return pictures.Read(card).Pairs is [var first, ..] ? new(KeyOf(card), first) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The card changed its lane while its folder was read.
            logger.LogWarning(exception, "journal-pictures-unreadable card={Card}", KeyOf(card));
            return null;
        }
    }

    private IEnumerable<Event> Learned(ProjectCards cards)
        => cards.Cards.Values.Where(card => card.Improvement?.Effect is not null).Select(card =>
        {
            var (improvement, effect, key) = (card.Improvement!, card.Improvement!.Effect!, KeyOf(card));
            var (id, at) = ($"improvement:{cards.Project.Id}:{key}", ClosedAt(card, effect));
            return new Event(id, JournalKinds.Learned, at, () => Entry(id, JournalKinds.Learned, at,
                cards.Project.Id, cards.Project.DisplayName, card.Title, card.Summary, improvement.Lesson?.Author,
                [new(JournalLinkKinds.Card, key, key),
                    .. improvement.Lesson?.DocumentPath is { } path ? [new JournalLink(JournalLinkKinds.Document, path, path)] : Array.Empty<JournalLink>(),
                    .. improvement.Lesson?.FollowUpCard is { } next ? [new JournalLink(JournalLinkKinds.Card, next, next)] : Array.Empty<JournalLink>()]) with
            {
                Result = new(ImprovementLossBuilder.Label(improvement.LossKey), effect.BeforeMinutesPerCard, effect.AfterMinutesPerCard,
                    improvement.TargetMinutesPerCard, effect.Outcome, effect.Reason, improvement.Lesson),
            });
        });

    /// <summary>The time of the event that closed the check; without it the day whose list closes it.</summary>
    private DateTime ClosedAt(TaskInfo card, TaskImprovementEffect effect)
    {
        if (_closedAt.TryGetValue(card.TaskKey, out var known)) return known;
        if (timeline.ReadHistory(card.FolderPath, row => row.Kind == TimelineEventKinds.ImprovementMeasured).FirstOrDefault() is { } closed)
            return _closedAt[card.TaskKey] = Utc(closed.Ts);
        return ImprovementEffectCalculator.ClosingDay(effect.LiveSince).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
    }

    private Event Waits(DecisionBriefItem item)
    {
        var id = "decision:" + item.OccurrenceId;
        var links = new List<JournalLink> { new(JournalLinkKinds.Decision, item.OccurrenceId, "Decide") };
        if (item.SubjectKind == "record") links.Add(new(JournalLinkKinds.DecisionRecord, item.SubjectKey, item.SubjectKey));
        else if (item.SubjectKind == "dossier") links.Add(new(JournalLinkKinds.Dossier, item.SubjectKey, item.CardKey ?? "Dossier"));
        else if (item.CardKey is { } key) links.Add(new(JournalLinkKinds.Card, key, key));
        return new(id, JournalKinds.Waits, Utc(item.WaitingSince), () => Entry(id, JournalKinds.Waits, item.WaitingSince,
            item.Project, item.ProjectName, item.FullTitle ?? item.Title, item.ShortText, null, links));
    }

    private static JournalEntry Entry(string id, string kind, DateTime at, string? projectId, string? project, string title,
        string? summary, string? responsible, IReadOnlyList<JournalLink> links)
    {
        var (fullTitle, fullSentence) = (title.Trim(), JournalText.FullSentence(summary));
        return new(id, kind, Utc(at), projectId, project, JournalText.Title(fullTitle), fullTitle, JournalText.Sentence(fullSentence),
            fullSentence, string.IsNullOrWhiteSpace(responsible) ? null : responsible.Trim(), links);
    }

    private IReadOnlyList<JournalStep> Steps(IReadOnlyList<ProjectCards> scope, List<string> unread)
    {
        try
        {
            var live = ReachedPeople(scope, []).SelectMany(deploy => (deploy.Record.CardsShipped ?? [])
                .Select(key => (deploy.Cards.Project.Id, key.ToUpperInvariant()))).ToHashSet();
            return JournalSteps.Count(scope.SelectMany(item => item.Cards.Where(card => card.Value.Improvement is not null)
                .Select(card => JournalSteps.Of(card.Value, live.Contains((item.Project.Id, card.Key.ToUpperInvariant()))))));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(exception, "journal-source-unreadable source=steps");
            unread.Add("improvement steps");
            return [];
        }
    }

    private static string KeyOf(TaskInfo card) => string.IsNullOrWhiteSpace(card.Key) ? card.Id : card.Key;

    private static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
