using System.Text.Json;
using AgentStudio.Host;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Magazine;

internal sealed class ModelCallUsageReports(
    IConfiguration configuration, IHttpClientFactory clients, MagazineStore magazine, WorkspaceRegistry workspaces,
    ProjectRegistry projects, WorkspaceSettingsService settings, IAtomicJsonFileWriter writer, TimeProvider clock,
    ILogger<ModelCallUsageReports> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);
    private const int CatchUpPerSweep = 4;
    private const int MaximumHistoryDays = 365;

    private sealed record Schedule(DateOnly NextDay, DateOnly NextWeek, DateOnly FirstDay, DateOnly FirstWeek, int ReplayOffset)
    {
        internal DateOnly Next(string kind) => kind == "day" ? NextDay : NextWeek;
        internal DateOnly First(string kind) => kind == "day" ? FirstDay : FirstWeek;
        internal Schedule Advance(string kind, DateOnly date) => kind == "day" ? this with { NextDay = date } : this with { NextWeek = date };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (TaskServerPlaneProxy.ModelCallLedgerClient(configuration) is null || !workspaces.IsPersistent) return;

        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            try { await SweepAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not publish model usage issues. The schedule will retry.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task SweepAsync(CancellationToken ct)
    {
        using var client = CreateClient();
        if (client is null) return;
        var now = clock.GetUtcNow();
        var registered = projects.List();
        foreach (var workspace in workspaces.List())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var configuredZone = settings.Get(workspace.Id).UsageTimeZone;
                var zone = string.IsNullOrWhiteSpace(configuredZone) ? TimeZoneInfo.Utc
                    : TimeZoneInfo.FindSystemTimeZoneById(configuredZone);
                var members = registered.Where(project => string.Equals(project.WorkspaceId, workspace.Id, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(project => project.Id, StringComparer.Ordinal).ToArray();
                await PublishDueAsync(client, workspace.Id, zone, now, members, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not publish model usage issues for {WorkspaceId}", workspace.Id);
            }
        }
    }

    private async Task PublishDueAsync(HttpClient client, string workspace, TimeZoneInfo zone, DateTimeOffset now,
        IReadOnlyList<ProjectRecord> members, CancellationToken ct)
    {
        var workspaceScope = new MagazineScope(MagazineScopeKind.Workspace, workspace);
        if (!MagazineScope.TryParse(workspaceScope.ToString(), out _)) return;
        var byKind = ModelCallUsagePeriod.Kinds.ToDictionary(kind => kind,
            kind => ModelCallUsagePeriod.LatestDue(kind, now, zone), StringComparer.Ordinal);
        var day = byKind["day"].Date;
        var week = byKind["week"].Date;
        var scheduleFolder = Path.Combine(magazine.Root, ".model-usage-schedule");
        Directory.CreateDirectory(scheduleFolder);
        var path = Path.Combine(scheduleFolder, workspaceScope.FolderName + ".json");
        using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var schedule = File.Exists(path) ? JsonSerializer.Deserialize<Schedule>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("Model usage reporting schedule is unreadable.")
            : new(day, week, day, week, 0);
        if (!File.Exists(path)) writer.WriteJson(path, schedule, Json);

        var policies = new Dictionary<string, ModelCallReportPolicy>(StringComparer.Ordinal);
        foreach (var id in members.Select(member => member.Id).Append(""))
            if (await TryReadAsync<ModelCallReportPolicy>(client, workspace, id, "report-policy", ct) is { } policy
                && SameWorkspace(workspace, policy))
                policies.Add(id, policy);

        // Erasure and detail expiry remove the affected immutable payloads.
        // Leave the head's sequence in place so revision numbers never point to replacement content.
        magazine.PruneUsageIssues(workspaceScope, policies, now);
        foreach (var member in members)
            magazine.PruneUsageIssues(ProjectScope(member.Id), policies, now);

        var projectIds = members.Select(project => project.Id).ToArray();
        var retained = Math.Min(MaximumHistoryDays, policies.Count == 0 ? MaximumHistoryDays
            : policies.Values.Min(policy => policy.DetailRetentionDays));

        async Task<bool> PublishAsync(ModelCallUsagePeriod period)
        {
            var results = new List<ModelCallUsageProject>();
            foreach (var id in projectIds.Append(""))
            {
                ct.ThrowIfCancellationRequested();
                ModelCallReportQuery? query = null;
                if (policies.TryGetValue(id, out var policy) && !Expired(period, policy, now))
                {
                    var route = FormattableString.Invariant($"report-query?fromMs={period.FromMs}&untilMs={period.UntilMs}");
                    var result = await TryReadAsync<ModelCallReportQuery>(client, workspace, id, route, ct);
                    if (result?.Project == id && SameWorkspace(workspace, result.Policy) && !Expired(period, result.Policy, now))
                    {
                        query = result;
                        if (id.Length > 0) magazine.PublishUsageIssue(ProjectScope(id), new(workspace, period, [new(id, query)]));
                    }
                }
                results.Add(new(id, query));
            }

            var complete = results.All(project => project.Query is not null);
            // A failed HTTP read leaves an existing snapshot in place. A first issue
            // can still report observed projects while the remaining sources recover.
            var visible = results.Where(project => project.Id.Length > 0 || project.Query is null
                || project.Query.Window.Totals.Calls > 0 || project.Query.Evidence.OneShots > 0).ToArray();
            if ((complete && visible.Length > 0) || visible.Any(project => project.Query is not null) &&
                magazine.GetUsageIssue(workspaceScope, period.Slug) is null)
                magazine.PublishUsageIssue(workspaceScope, new(workspace, period, visible));
            return complete || results.Where(project => project.Query is null).All(project =>
                policies.TryGetValue(project.Id, out var policy) && Expired(period, policy, now));
        }

        foreach (var (kind, latest) in byKind)
        {
            var step = ModelCallUsagePeriod.Days(kind);
            var next = schedule.Next(kind);
            var oldest = ModelCallUsagePeriod.For(kind, day.AddDays(-retained + 1), zone).Date;
            if (next < oldest) next = oldest;
            var publishedLatest = false;
            for (var count = 0; count < CatchUpPerSweep && next <= latest.Date; count++, next = next.AddDays(step))
            {
                var period = ModelCallUsagePeriod.For(kind, next, zone);
                var complete = await PublishAsync(period);
                publishedLatest = period.Date == latest.Date;
                if (!complete) break;
                schedule = schedule.Advance(kind, next.AddDays(step));
                writer.WriteJson(path, schedule, Json);
            }

            if (!publishedLatest) await PublishAsync(latest);

            // Re-evaluate one older period per kind each sweep. Replaying a
            // period or restarting between a publish and checkpoint is safe.
            // The oldest retained weekly issue can straddle the detail cutoff.
            // Include its slot and let the report policy check the exact end.
            var replay = latest.Date.AddDays(-step * (schedule.ReplayOffset % (retained / step + 1) + 1));
            if (replay >= schedule.First(kind) && replay < schedule.Next(kind))
                await PublishAsync(ModelCallUsagePeriod.For(kind, replay, zone));
        }
        writer.WriteJson(path, schedule with { ReplayOffset = (schedule.ReplayOffset + 1) % (MaximumHistoryDays * 2) }, Json);
    }

    internal async Task<IResult?> ReadRefusalAsync(ModelCallUsageSnapshot snapshot, CancellationToken ct)
    {
        using var client = CreateClient();
        if (client is null) return SourceUnavailable();
        foreach (var project in snapshot.Projects.Where(project => project.Query is not null))
        {
            if (await TryReadAsync<ModelCallReportPolicy>(client, snapshot.Workspace, project.Id, "report-policy", ct) is not { } policy)
                return SourceUnavailable();
            if (!SameWorkspace(snapshot.Workspace, policy) || Expired(snapshot.Period, policy, clock.GetUtcNow())
                || Erased(snapshot.Period, project.Query, policy))
                return MagazineEndpoints.Error(410, "model-usage-report-expired",
                    "The report revision is unavailable under the current source retention and access policy.");
        }
        return null;
    }

    private static IResult SourceUnavailable() => MagazineEndpoints.Error(503, "model-usage-source-unavailable",
        "The model usage source is temporarily unavailable.");

    internal static bool Expired(ModelCallUsagePeriod period, ModelCallReportPolicy policy, DateTimeOffset now)
        => period.UntilMs <= now.AddDays(-policy.DetailRetentionDays).ToUnixTimeMilliseconds();

    internal static bool Erased(ModelCallUsagePeriod period, ModelCallReportQuery? previous, ModelCallReportPolicy policy)
        => previous is not null && period.FromMs < policy.ErasedBeforeMs && previous.Policy.ErasedBeforeMs < policy.ErasedBeforeMs;

    private HttpClient? CreateClient() => TaskServerPlaneProxy.ModelCallLedgerClient(configuration) is { } name
        ? clients.CreateClient(name) : null;

    private static bool SameWorkspace(string workspace, ModelCallReportPolicy policy) =>
        string.Equals(workspace, policy.Workspace, StringComparison.OrdinalIgnoreCase);

    internal static MagazineScope ProjectScope(string id) => new(MagazineScopeKind.Project, id);

    private async Task<T?> TryReadAsync<T>(HttpClient client, string workspace, string project, string route, CancellationToken ct) where T : class
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var address = project.Length > 0 ? $"projects/{Uri.EscapeDataString(project)}" : $"workspaces/{Uri.EscapeDataString(workspace)}";
            return await client.GetFromJsonAsync<T>($"/api/v1/{address}/model-calls/{route}", deadline.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the model usage source for {ProjectId}", project);
            return null;
        }
    }
}
