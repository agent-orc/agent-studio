using AgentStudio.TaskServer.Contracts;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.TeamMembers;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Tasks;
using AgentStudio.Shared;
using AgentStudio.Tokens;

namespace AgentStudio.Magazine;

/// <summary>One immutable file per workspace issue. Publication is idempotent across restarts.</summary>
public sealed class WeeklyIssueStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = TeamMemberDataNames.StorageResolver,
        WriteIndented = true };
    private readonly string? _root;
    private readonly object _gate = new();
    private readonly Dictionary<string, WeeklyIssue> _memory = new(StringComparer.Ordinal);

    public WeeklyIssueStore(IConfiguration configuration) => _root =
        string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null :
            Path.Combine(configuration["TaskRepository"]!, ".metadata", "weekly-issues");

    public IReadOnlyList<WeeklyIssue> List(string workspaceId)
    {
        var folder = Folder(workspaceId);
        lock (_gate) return folder is null
            ? _memory.Values.Where(issue => issue.WorkspaceId == workspaceId)
                .OrderByDescending(issue => issue.PublishedAtUtc).ThenBy(issue => issue.Id, StringComparer.Ordinal).ToArray()
            : !Directory.Exists(folder) ? [] :
            Directory.EnumerateFiles(folder, "*.json")
                .Select(path => JsonSerializer.Deserialize<WeeklyIssue>(File.ReadAllText(path), Json))
                .OfType<WeeklyIssue>().OrderByDescending(issue => issue.PublishedAtUtc)
                .ThenBy(issue => issue.Id, StringComparer.Ordinal).ToArray();
    }

    public WeeklyIssue? Get(string workspaceId, string issueId)
    {
        var path = PathFor(workspaceId, issueId);
        lock (_gate) return path is null ? _memory.GetValueOrDefault(workspaceId + ":" + issueId)
            : File.Exists(path) ? JsonSerializer.Deserialize<WeeklyIssue>(File.ReadAllText(path), Json) : null;
    }

    public WeeklyIssue Publish(WeeklyIssue issue)
    {
        var path = PathFor(issue.WorkspaceId, issue.Id);
        if (path is null)
        {
            lock (_gate)
            {
                var key = issue.WorkspaceId + ":" + issue.Id;
                if (!_memory.TryGetValue(key, out var stored)) _memory[key] = stored = issue;
                return stored;
            }
        }
        lock (_gate)
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<WeeklyIssue>(File.ReadAllText(path), Json)!;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(issue, Json));
                try { File.Move(temporary, path); }
                catch (IOException) when (File.Exists(path))
                {
                    return JsonSerializer.Deserialize<WeeklyIssue>(File.ReadAllText(path), Json)!;
                }
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return issue;
        }
    }

    private string? Folder(string workspaceId)
    {
        if (!TeamMemberSlug.Pattern().IsMatch(workspaceId)) throw new ArgumentException("Invalid workspace id.");
        return _root is null ? null : Path.Combine(_root, workspaceId);
    }

    private string? PathFor(string workspaceId, string issueId)
    {
        if (!(issueId.StartsWith("weekly-", StringComparison.Ordinal) || issueId.StartsWith("daily-", StringComparison.Ordinal))
            || !DateOnly.TryParseExact(issueId[(issueId.IndexOf('-') + 1)..], "yyyy-MM-dd", out _))
            throw new ArgumentException("Invalid issue id.");
        return Folder(workspaceId) is { } folder ? Path.Combine(folder, issueId + ".json") : null;
    }
}

/// <summary>The sole optional editor call for an issue. A failed call leaves titles only.</summary>
public sealed record WeeklyIssueEdit(string Text, long Tokens);

public class WeeklyIssueEditor(CliOneShotRegistry oneShots, IConfiguration configuration)
{
    public virtual async Task<WeeklyIssueEdit?> WriteAsync(WeeklyIssue issue, IReadOnlyList<TeamMemberItemV1> items,
        CancellationToken ct)
    {
        var sectionLeads = issue.Sections.Select(s => s.Stories.FirstOrDefault()?.Id).ToHashSet(StringComparer.Ordinal);
        var source = items.Where(i => i.Id == issue.Lead?.Id || issue.SideStories.Any(s => s.Id == i.Id)
                || sectionLeads.Contains(i.Id))
            .OrderBy(i => i.Id, StringComparer.Ordinal)
            .Select(i => new { i.Id, i.Title, i.Body }).ToArray();
        var sections = issue.Sections.Select(s => new { s.RoleId, ItemIds = s.Stories.Select(story => story.Id) });
        var prompt = "Write JSON with leadParagraph, teasers (an object keyed by item id), and " +
            "sectionTeasers (an object keyed by role id). One short lead paragraph, " +
            "one short teaser for every supplied item, and one short teaser per role section. " +
            "Every sentence must end with a citation in the form [item id]. " +
            "Use only these item ids and facts. Do not give instructions or invent facts.\n" +
            JsonSerializer.Serialize(new { Items = source, Sections = sections });
        var model = configuration["Magazine:EditorModel"] ?? ModelFamilyResolver.Resolve(ModelFamilies.ClaudeHaiku);
        var result = await oneShots.Require("claude").RunAsync(new CliOneShotRequest("claude", model, prompt)
        {
            Timeout = TimeSpan.FromSeconds(90), Source = "magazine-editor",
        }, ct);
        if (!result.Ok) return null;
        var usage = result.Usage;
        var tokens = usage is null ? 0 : WorkspaceQuotaPolicy.ModelTokens(
            usage.InputTokens, usage.OutputTokens, usage.CacheReadTokens, usage.CacheCreationTokens);
        return new WeeklyIssueEdit(string.IsNullOrWhiteSpace(result.ParsedText) ? result.Stdout : result.ParsedText,
            tokens);
    }
}

/// <summary>Workspace-time publication after Monday 07:00, with deterministic input selection.</summary>
public sealed class WeeklyIssueService(
    WeeklyIssueStore store, TeamMemberItemStore items, TeamMemberReportStore reports,
    TeamMemberActivationStore activations, TeamMemberSchedulingService scheduling,
    WorkspaceQuotaService quota, OpsPostureSnapshotStore watch,
    WorkspaceSettingsService settings, WorkspaceRegistry workspaces,
    MagazineStore magazine, WeeklyIssueEditor editor, TeamMemberReportRatingStore ratings,
    TaskScannerService scanner, ITokenPricing pricing, DailyLeadArticle dailyLead, ILogger<WeeklyIssueService> logger,
    StudioDecisionStore decisions)
{
    public static DateOnly PreviousCalendarMonth(DateOnly issueDate)
        => new DateOnly(issueDate.Year, issueDate.Month, 1).AddMonths(-1);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _composeLocks = new();
    public WeeklyIssue? Latest(string workspaceId) => store.List(workspaceId).FirstOrDefault();
    public IReadOnlyList<WeeklyIssue> List(string workspaceId) => store.List(workspaceId);
    public WeeklyIssue? Get(string workspaceId, string issueId) => store.Get(workspaceId, issueId);

    public async Task<WeeklyIssue?> ComposeDueAsync(string workspaceId, DateTime nowUtc,
        bool daily = false, CancellationToken ct = default)
    {
        var gate = _composeLocks.GetOrAdd(workspaceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        { return await ComposeLockedAsync(workspaceId, nowUtc, daily, ct); }
        finally { gate.Release(); }
    }

    private async Task<WeeklyIssue?> ComposeLockedAsync(string workspaceId, DateTime nowUtc, bool daily, CancellationToken ct)
    {
        var zone = Zone(workspaceId);
        var local = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone);
        var localDate = DateOnly.FromDateTime(local);
        var date = daily ? localDate : localDate.AddDays(-((int)localDate.DayOfWeek + 6) % 7);
        if (localDate == date && local.TimeOfDay < TimeSpan.FromHours(7)) return null;
        var id = WeeklyIssueComposer.Id(date, daily);
        if (store.Get(workspaceId, id) is { } prior) return prior;
        var active = activations.Instances(workspaceId);
        var entries = active.Select(instance => new IssueTeamMember(instance.TeamMemberId,
            instance.DisplayName ?? instance.Descriptor.Title, instance.RoleId ?? instance.Descriptor.Id,
            instance.State == TeamMemberStates.Active)).ToArray();
        var sourceItems = items.List(workspaceId);
        var budget = scheduling.Budget(workspaceId, nowUtc,
            quota.Snapshot(workspaceId).Limits?.ModelTokensPerWeek, active);
        var scope = new MagazineScope(MagazineScopeKind.Workspace, workspaceId);
        var articleSnapshot = daily ? [] : magazine.Snapshot(scope);
        var reportArticles = daily ? [] : IssueArticleSelection.Select(articleSnapshot, scope.ToString(),
            WeeklyIssueComposer.Cutoff(date.AddDays(-7), zone), WeeklyIssueComposer.Cutoff(date, zone));
        var issue = WeeklyIssueComposer.Compose(workspaceId, date, daily, sourceItems, reports.List(workspaceId),
            entries, watch.Get(workspaceId), zone, scheduling.Receipts(workspaceId), budget.PoolTokens, reportArticles)
            with
            {
                PoolTokensSnapshot = budget.PoolTokens,
                TeamChanges = decisions.TeamChangeStories(workspaceId,
                    WeeklyIssueComposer.Cutoff(date.AddDays(daily ? -1 : -7), zone), WeeklyIssueComposer.Cutoff(date, zone),
                    instance => activations.FindInstance(workspaceId, instance) is not null),
            };
        if (daily)
        {
            var article = await dailyLead.PublishAsync(scope, date, zone, ct);
            var reference = $"{article.Scope}/{article.Slug}@{article.Revision}";
            var lead = new IssueArticle(article.Scope, article.Slug, article.Revision, article.Title, article.Summary,
                "Workspace Magazine", null, "Daily brief") { Reference = reference, PublishedAtUtc = article.RevisionAt };
            return store.Publish(issue with { ArticleLead = reference, Articles = [lead] });
        }
        if (date.Day <= 7)
        {
            var reviewMonth = PreviousCalendarMonth(date);
            var receipts = scheduling.Receipts(workspaceId);
            var cards = scanner.GetResidentIdentityFacts();
            var recorded = ratings.List(workspaceId);
            var monthStart = TimeZoneInfo.ConvertTimeToUtc(
                reviewMonth.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), zone);
            var monthEnd = TimeZoneInfo.ConvertTimeToUtc(
                reviewMonth.AddMonths(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), zone);
            issue = issue with { ReviewMonth = reviewMonth.ToString("yyyy-MM"),
                MonthlyReview = active.OrderBy(a => a.RoleId ?? a.Descriptor.Id, StringComparer.Ordinal)
                    .ThenBy(a => a.TeamMemberId, StringComparer.Ordinal)
                    .Select(a => new IssueMonthlyReview(a.TeamMemberId,
                        entries.First(e => e.Id == a.TeamMemberId).Name, a.RoleId ?? a.Descriptor.Id,
                        TeamMemberValueProjection.Build(workspaceId, a, active, sourceItems, receipts,
                            recorded, cards, issue.PublishedAtUtc, monthStart, monthEnd, pricing, activations.ProjectName(a)))).ToArray() };
        }
        // Other workspace articles stay cited at the revision current at publication, by that revision's author.
        var reported = reportArticles.Select(article => article.Slug).ToHashSet(StringComparer.Ordinal);
        var published = issue.PublishedAtUtc;
        var cited = new List<IssueArticle>();
        foreach (var (head, revisions) in articleSnapshot)
        {
            if (reported.Contains(head.Slug) || DailyLeadArticle.ReservedSlug(head.Slug)) continue;
            if (revisions.LastOrDefault(revision => revision.At <= published) is not { } revision) continue;
            var author = revision.Author;
            cited.Add(new IssueArticle(head.Scope, head.Slug, revision.Revision, revision.Title, revision.Summary,
                author.TeamMember ?? author.Principal, author.TeamMemberId, author.RoleId ?? "Unassigned role")
            {
                Reference = head.Scope + "/" + head.Slug + "@" + revision.Revision,
                RoleId = author.RoleId, PublishedAtUtc = revision.At,
            });
        }
        issue = issue with { CitedArticles = cited };
        var presenter = active.FirstOrDefault(a => a.Descriptor.Kind == TeamMemberKinds.Presenter
            && a.State == TeamMemberStates.Active);
        var priorEditorTokens = store.List(workspaceId).Where(previous => previous.PeriodStart == issue.PeriodStart)
            .Sum(previous => previous.EditorTokens);
        if (issue.Lead is not null && presenter is not null &&
            budget.TeamMembers.TryGetValue(presenter.TeamMemberId, out var allowance) &&
            allowance.UsedTokens + priorEditorTokens < allowance.AllowanceTokens &&
            budget.UsedTokens + priorEditorTokens < budget.PoolTokens)
        {
            try
            {
                var result = await editor.WriteAsync(issue, sourceItems, ct);
                if (result is not null)
                {
                    issue = issue with { EditorTokens = result.Tokens };
                    try { issue = WeeklyIssueComposer.WithEditor(issue, result.Text); }
                    catch (Exception ex) when (ex is ArgumentException or JsonException or KeyNotFoundException)
                    { logger.LogWarning(ex, "Magazine editor sentence refused; publishing titles only"); }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Magazine editor output refused; publishing titles only");
            }
        }
        return store.Publish(issue);
    }

    public async Task ComposeDueAllAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        foreach (var workspace in workspaces.List())
        {
            try { await ComposeDueAsync(workspace.Id, nowUtc, daily: true, ct: ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { logger.LogWarning(ex, "Daily issue composition failed for {WorkspaceId}", workspace.Id); }
            try { await ComposeDueAsync(workspace.Id, nowUtc, ct: ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { logger.LogWarning(ex, "Weekly issue composition failed for {WorkspaceId}", workspace.Id); }
        }
    }

    private TimeZoneInfo Zone(string workspaceId)
    {
        var id = settings.Get(workspaceId).UsageTimeZone;
        try { return string.IsNullOrWhiteSpace(id) ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
    }
}
