using AgentStudio.Cli;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Personas;

public sealed record PersonaHistoryPoint(DateTimeOffset At, object Data, string? Series = null);
public sealed record PersonaHistoryPage(IReadOnlyList<PersonaHistoryPoint> Points, bool Truncated)
{
    internal const int Limit = 500;

    internal static PersonaHistoryPage Select(IEnumerable<PersonaHistoryPoint> points, PersonaHistoryQuery query)
    {
        var ordered = points.Where(point => point.At >= query.From && point.At <= query.To)
            .OrderByDescending(point => point.At);
        IEnumerable<PersonaHistoryPoint> selected = ordered;
        if (query.Granularity is not (null or "raw"))
            selected = ordered.DistinctBy(point => (Bucket(point.At, query.Granularity), point.Series));

        var page = selected.Take(Limit + 1).ToArray();
        return new(page.Take(Limit).Reverse().ToArray(), page.Length > Limit);
    }

    private static long Bucket(DateTimeOffset at, string granularity)
    {
        var utc = at.UtcDateTime;
        var days = utc.Ticks / TimeSpan.TicksPerDay;
        return granularity switch
        {
            "hour" => utc.Ticks / TimeSpan.TicksPerHour,
            "day" => days,
            "week" => days / 7, // The UTC calendar starts on Monday.
            "month" => utc.Year * 12 + utc.Month,
            _ => throw new ArgumentOutOfRangeException(nameof(granularity)),
        };
    }

    internal static bool ValidRange(PersonaHistoryQuery query) =>
        query.From is not null && query.To is not null && query.From <= query.To &&
        query.Granularity is null or "raw" or "hour" or "day" or "week" or "month";

    internal static bool ValidFigure(string? figure) =>
        !string.IsNullOrWhiteSpace(figure) && figure.Length <= 80 && !figure.Any(char.IsControl);
}

public sealed class PersonaHistory(PersonaReportStore reports, ProjectRegistry projects,
    HealthCheckStore health, QuotaHistoryStore quotas, TaskScannerService cards, TimelineLog timeline)
{
    internal (PersonaHistoryPage? Page, string? Error) Read(string workspace, PersonaActivationV1 activation,
        PersonaHistoryQuery query)
    {
        if (!PersonaHistoryPage.ValidRange(query) || (query.Figure is null) == (query.Source is null) ||
            query.Figure is not null && !PersonaHistoryPage.ValidFigure(query.Figure) ||
            query.Source is { Length: > 240 } || query.Source?.Any(char.IsControl) == true)
            return (null, "history-query-invalid");

        if (query.Figure is not null)
            return (reports.ReadSeries(workspace, activation.InstanceId ?? activation.PersonaId, query), null);

        var source = query.Source!;
        var parts = source.Split(':', 2);
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[1]))
            return (null, "history-query-invalid");

        var points = parts[0] switch
        {
            "health" => Health(workspace, activation, parts[1], query),
            "quota" => Quota(activation, parts[1], query.From!.Value),
            "card" => Card(workspace, activation, parts[1]),
            _ => null,
        };
        return points is null ? (null, "history-source-unavailable") : (PersonaHistoryPage.Select(points, query), null);
    }

    internal IEnumerable<PersonaGroundsSourceV1> Sources(PersonaActivationV1 activation,
        IReadOnlyList<ProjectRecord> allowed, DateTimeOffset from, DateTimeOffset to)
    {
        if (HealthArea(activation) is { } area)
            foreach (var project in allowed)
            foreach (var (key, state) in health.Load(project.DisplayName).Checks)
            {
                if (state.LastSample is not { } sample || sample.At < from || sample.At > to) continue;
                yield return new("health:" + project.Id + "/" + key, "environment-health", project.DisplayName,
                    40, $"Last health sample: ok {sample.Ok}, latency {sample.LatencyMs} ms.", sample.MeasuresAvailability,
                    ObservedAtUtc: sample.At.UtcDateTime) { Area = area };
            }

        if (CanReadQuota(activation))
            foreach (var cli in CliTypes.All)
                yield return new("quota:" + cli, "provider-quota", null,
                    40, "Retained provider quota window readings.", false) { Area = "quota.workspace" };
    }

    private IEnumerable<PersonaHistoryPoint>? Health(string workspace, PersonaActivationV1 activation,
        string selector, PersonaHistoryQuery query)
    {
        var path = selector.Split('/');
        if (path.Length != 3 || path.Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".." || part.Contains('\\')) ||
            HealthArea(activation) is null || projects.FindById(path[0]) is not { } project ||
            !Allows(workspace, activation, project) ||
            !health.Load(project.DisplayName).Checks.ContainsKey(HealthCheckStore.Key(path[1], path[2])))
            return null;

        var (raw, hourly) = health.ReadHistory(project.DisplayName, path[1], path[2], query.From!.Value, query.To!.Value);
        return raw.Select(sample => new PersonaHistoryPoint(sample.At, sample))
            .Concat(hourly.Select(hour => new PersonaHistoryPoint(hour.Hour, hour)));
    }

    private IEnumerable<PersonaHistoryPoint>? Quota(PersonaActivationV1 activation, string cli, DateTimeOffset from) =>
        CanReadQuota(activation) && CliTypes.IsValid(cli)
            ? quotas.Read(cli, from.UtcDateTime).Select(point => new PersonaHistoryPoint(new(point.At), point,
                point.Window + "/" + point.SubscriptionKey))
            : null;

    private IEnumerable<PersonaHistoryPoint>? Card(string workspace, PersonaActivationV1 activation, string cardId)
    {
        var candidates = TaskScannerService.FindMatches(cards.GetResidentIdentityFacts(), cardId, null)
            .Where(card => projects.FindByStorageLocation(card.WatchPath) is { } project &&
                Allows(workspace, activation, project) &&
                (PersonaGroundsPolicy.AllowsArea(activation, "cards.history") ||
                 PersonaGroundsPolicy.Area(activation, card.Title) is not null))
            .Take(2).ToArray();
        if (candidates.Length != 1) return null;
        return timeline.ReadAll(candidates[0].FolderPath).Select(row =>
            new PersonaHistoryPoint(new(row.Ts), new { row.Kind }));
    }

    private static string? HealthArea(PersonaActivationV1 activation) =>
        PersonaGroundsPolicy.AllowsArea(activation, "environments.health") ? "environments.health" :
        PersonaGroundsPolicy.AllowsArea(activation, "api.latency") ? "api.latency" : null;

    private static bool CanReadQuota(PersonaActivationV1 activation) =>
        PersonaGroundsPolicy.AllowsArea(activation, "quota.workspace") &&
        activation.Scope.Projects.Contains("*", StringComparer.Ordinal) &&
        activation.Descriptor.Scope.Projects.Contains("*", StringComparer.Ordinal);

    private static bool Allows(string workspace, PersonaActivationV1 activation, ProjectRecord project) =>
        !project.Archived && project.WorkspaceId == workspace &&
        (activation.Place is not { Kind: PersonaPlaces.Project } place || place.Id == project.Id) &&
        PersonaGroundsPolicy.AllowsProject(activation, project.Id, project.DisplayName);
}
