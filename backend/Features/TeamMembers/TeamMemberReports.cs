using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberReportItemV1(string ItemId, string Title, int Importance)
{
    public string? Body { get; init; }
}
public sealed record TeamMemberPublishedGoalReport(string ProjectId, string Key, string State, string Trend);

public sealed record TeamMemberReportRecordV1(string Id, string TeamMemberId, string RoleId,
    string OccurrenceKey, string Template, string State, string Reason, DateTime PublishedAtUtc,
    IReadOnlyList<TeamMemberReportItemV1> OpenItems,
    IReadOnlyList<string> SourcesRead, IReadOnlyList<string> SourcesMissing,
    long TokensUsed, int SessionsUsed)
{
    [JsonPropertyOrder(-3), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Status { get; init; }
    [JsonPropertyOrder(-2), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StatusReason { get; init; }
    [JsonPropertyOrder(-1), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TeamMemberFigure>? Figures { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DesignWalkReport? DesignWalk { get; init; }
    public string? InstanceId { get; init; }
    public IReadOnlyList<string> Coverage { get; init; } = [];
    /// <summary>Published article refs (<c>magazine:scope/slug@revision</c>) this report contributes to the team issue.</summary>
    public IReadOnlyList<string> ReportRefs { get; init; } = [];
    public IReadOnlyList<TeamMemberPublishedGoalReport> GoalReports { get; init; } = [];
    public IReadOnlyList<TeamMemberShadowEffect> WouldHaveDone { get; init; } = [];
    public IReadOnlyList<string> ShadowNotes { get; init; } = [];
    internal bool IsCompleted => State is "published" or "shadow";
}

/// <summary>Application-owned workspace reports and staged fleet diagnosis reports.</summary>
public sealed class TeamMemberReportStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = TeamMemberDataNames.StorageResolver,
        WriteIndented = true };
    private readonly object _gate = new();
    private readonly string? _root;
    private readonly Dictionary<string, IReadOnlyList<TeamMemberReportRecordV1>> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<OperatorWeeklyAggregate>> _weeks = new(StringComparer.Ordinal);

    public TeamMemberReportStore(IConfiguration configuration) : this(
        string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null
            : TeamMemberStorageFolders.Migrate(Path.Combine(configuration["TaskRepository"]!, ".metadata", "team-member-reports"))) { }
    public TeamMemberReportStore(string? root) => _root = root;

    public IReadOnlyList<TeamMemberReportRecordV1> List(string workspaceId)
    {
        lock (_gate) return [.. Load(workspaceId)];
    }

    public TeamMemberReportRecordV1 SaveStub(string workspaceId, TeamMemberOccurrenceReceipt receipt,
        TeamMemberDescriptorV1 descriptor, IReadOnlyList<TeamMemberItemV1> items,
        IReadOnlyList<TeamMemberOccurrenceReceipt> receipts, DateTime now)
        => SaveStub(workspaceId, receipt, descriptor.Report.Template, descriptor.Report.MaxItems, items, receipts, now);

    internal TeamMemberReportRecordV1 SaveFleetStub(TeamMemberOccurrenceReceipt receipt,
        IReadOnlyList<TeamMemberOccurrenceReceipt> receipts, DateTime now)
        => SaveStub(receipt.WorkspaceId, receipt, FleetOperatorPolicy.ReportTemplate, 0, [], receipts, now);

    private TeamMemberReportRecordV1 SaveStub(string workspaceId, TeamMemberOccurrenceReceipt receipt,
        string template, int maxItems, IReadOnlyList<TeamMemberItemV1> items,
        IReadOnlyList<TeamMemberOccurrenceReceipt> receipts, DateTime now)
    {
        lock (_gate)
        {
            var reports = Load(workspaceId);
            var existing = reports.FirstOrDefault(r => r.OccurrenceKey == receipt.Key &&
                (r.State == "stub" || template == FleetOperatorPolicy.ReportTemplate));
            if (existing is not null) return existing;
            var start = now.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7));
            var week = receipts.Where(r => r.InstanceId == receipt.InstanceId
                && r.CreatedAtUtc >= start && r.CreatedAtUtc < start.AddDays(7)).ToArray();
            var open = items.Where(i => (i.InstanceId ?? TeamMemberActivationStore.InstanceKey(workspaceId, i.TeamMemberId)) == receipt.InstanceId && i.State is "open" or "draft")
                .OrderByDescending(i => i.Importance).ThenBy(i => i.CreatedAtUtc)
                .Take(maxItems)
                .Select(i => new TeamMemberReportItemV1(i.Id, i.Title, i.Importance)).ToArray();
            var report = new TeamMemberReportRecordV1("prp_" + Guid.CreateVersion7().ToString("N"),
                receipt.TeamMemberId, receipt.RoleId, receipt.Key, template,
                "stub", receipt.Reason ?? "team-member-admission-refused", now, open, [],
                receipt.TriggerRefs, week.Sum(r => r.BudgetTokens),
                week.Count(r => r.State != TeamMemberOccurrenceStates.Waiting)) { InstanceId = receipt.InstanceId };
            Save(workspaceId, [.. reports, report]);
            return report;
        }
    }

    public TeamMemberReportRecordV1 SaveCompleted(string workspaceId, TeamMemberOccurrenceReceipt receipt,
        TeamMemberActivationV1 activation, TeamMemberGroundsV1 grounds,
        IReadOnlyList<TeamMemberItemV1> items, IReadOnlyList<TeamMemberReportItemV1> completionItems,
        DateTime now, IReadOnlyList<TeamMemberPublishedGoalReport>? goalReports = null,
        TeamMemberOccurrenceResponseV1? response = null, string? leadItemId = null)
    {
        var report = BuildCompleted(receipt, activation, grounds, items, now, completionItems, leadItemId)
            with { GoalReports = goalReports ?? [] };
        if (TeamMemberActivationStore.IsHiringShadow(activation) && response is not null)
        {
            report = report with { State = "shadow", OpenItems = completionItems,
                WouldHaveDone = HiringShadow.Effects(response), ShadowNotes = response.ShadowNotes ?? [] };
        }
        if (report.Template == DepartmentReport.Template && response is not null)
        {
            report = report with
            {
                Status = response.Status,
                StatusReason = response.StatusReason!.Trim(),
                Figures = response.Figures!.Select(figure =>
                    new TeamMemberFigure(figure!.Name.Trim(), figure.Value, figure.Unit.Trim(), figure.Source.Trim(), null)).ToArray(),
            };
        }
        if (grounds.DesignWalk is { } walk && response?.DesignWalkFindings is { } findings)
            report = report with { DesignWalk = DesignWalkSession.Report(walk, findings) };
        return SaveCompleted(workspaceId, report);
    }

    internal static TeamMemberReportRecordV1 BuildCompleted(TeamMemberOccurrenceReceipt receipt,
        TeamMemberActivationV1 activation, TeamMemberGroundsV1 grounds, IReadOnlyList<TeamMemberItemV1> items,
        DateTime now, IReadOnlyList<TeamMemberReportItemV1>? completionItems = null, string? leadItemId = null)
    {
        var templateId = grounds.ReportTemplate ?? activation.Descriptor.Report.Template;
        var template = TeamMemberReportTemplates.Find(activation.Descriptor.Report.Template);
        var kinds = grounds.Sources.Select(s => s.Kind).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var coverage = template?.Anchors.Select(anchor => anchor + ":" +
            (grounds.Sources.Any(s => s.Summary.Contains(anchor.Replace('-', ' '), StringComparison.OrdinalIgnoreCase)
                || s.Summary.Contains(anchor, StringComparison.OrdinalIgnoreCase))
                ? "observed" : "no-evidence")).ToArray() ?? [];
        var completedById = completionItems?.ToDictionary(i => i.ItemId, StringComparer.Ordinal);
        var reportItems = items.Where(i => completionItems is null || !TeamMemberFingerprint.IsRefusal(i))
            .Select(i => (Item: i, Completion: completedById?.GetValueOrDefault(i.Id)))
            .Where(entry => entry.Completion is not null || entry.Item.State is "open" or "draft")
            .OrderByDescending(entry => entry.Item.Id == leadItemId)
            .ThenByDescending(entry => entry.Completion is not null)
            .ThenByDescending(entry => entry.Completion?.Importance ?? entry.Item.Importance)
            .Take(activation.Descriptor.Report.MaxItems)
            .Select(entry => entry.Completion ??
                new TeamMemberReportItemV1(entry.Item.Id, entry.Item.Title, entry.Item.Importance)
                { Body = completionItems is null ? null : entry.Item.Body }).ToArray();
        return new TeamMemberReportRecordV1("prp_" + Guid.CreateVersion7().ToString("N"),
            activation.TeamMemberId, activation.RoleId ?? activation.Descriptor.Id, receipt.Key,
            templateId,
            receipt.WindowEndUtc <= activation.ShadowUntil ? "shadow" : "published", "completed", now,
            reportItems,
            grounds.Sources.Select(s => s.Ref).ToArray(),
            template?.SourceKinds.Where(kind => !kinds.Contains(kind)).ToArray() ?? [],
            receipt.Tokens, 1) { InstanceId = receipt.InstanceId, Coverage = coverage };
    }

    /// <summary>The operator's contribution to the team issue: brief items plus the published article ref.</summary>
    internal static TeamMemberReportRecordV1 BuildOperatorBrief(TeamMemberOccurrenceReceipt receipt,
        OperatorBriefDocument brief, string reportRef, DateTime now)
        => new("prp_" + Guid.CreateVersion7().ToString("N"), receipt.TeamMemberId, FleetOperatorPolicy.RoleId,
            receipt.Key, FleetOperatorPolicy.ReportTemplate, "published", brief.NoCall ? "no-call" : "completed", now,
            brief.Items, [.. brief.Sources.Select(s => s.Kind + ":" + s.Ref)], [], receipt.Tokens, 1)
        {
            InstanceId = receipt.InstanceId, ReportRefs = [reportRef],
        };

    internal TeamMemberReportRecordV1 SaveCompleted(string workspaceId, TeamMemberReportRecordV1 report)
    {
        lock (_gate)
        {
            var reports = Load(workspaceId);
            report = WithInstanceId(workspaceId, report);
            var existing = reports.FirstOrDefault(r => r.OccurrenceKey == report.OccurrenceKey && r.IsCompleted);
            if (existing is not null) return existing;
            if (report.Template == DepartmentReport.Template)
            {
                var response = new TeamMemberOccurrenceResponseV1([])
                {
                    Status = report.Status, StatusReason = report.StatusReason,
                    Figures = report.Figures?.Select(figure =>
                        new TeamMemberFigureDraft(figure.Name, figure.Value, figure.Unit, figure.Source)).ToArray(),
                };
                if (DepartmentReport.Validate(response) is { } error)
                    throw new ArgumentException(error, nameof(report));
                report = WithTrends(report, reports);
            }
            if (report.Template == FleetOperatorPolicy.ReportTemplate &&
                reports.FirstOrDefault(r => r.OccurrenceKey == report.OccurrenceKey && r.State == "stub") is { } stub)
            {
                report = report with { Id = stub.Id };
                Save(workspaceId, [.. reports.Where(row => row.Id != stub.Id), report]);
            }
            else
                Save(workspaceId, [.. reports, report]);
            return report;
        }
    }

    internal TeamMemberHistoryPage ReadSeries(string workspaceId, string instanceId, TeamMemberHistoryQuery query)
    {
        lock (_gate)
        {
            var points = PublishedFigures(Load(workspaceId), instanceId, query.Figure)
                .Select(entry => new TeamMemberHistoryPoint(entry.At, entry.Figure, entry.Figure.Name));
            return TeamMemberHistoryPage.Select(points, query);
        }
    }

    internal IReadOnlyList<string>? LatestFigureNames(string workspaceId, string instanceId)
    {
        lock (_gate)
            return Load(workspaceId).Where(report => report.InstanceId == instanceId && report.State == "published" &&
                    report.Template == DepartmentReport.Template && report.Figures is not null)
                .MaxBy(report => report.PublishedAtUtc)?.Figures?.Select(figure => figure.Name).ToArray();
    }

    private static TeamMemberReportRecordV1 WithTrends(TeamMemberReportRecordV1 report, IReadOnlyList<TeamMemberReportRecordV1> history)
    {
        var at = new DateTimeOffset(report.PublishedAtUtc);
        var target = at - TimeSpan.FromDays(7);
        var prior = PublishedFigures(history, report.InstanceId!, null).Where(point => point.At < at)
            .ToLookup(point => (point.Figure.Name, point.Figure.Unit));
        return report with
        {
            Figures = report.Figures!.Select(figure =>
            {
                var closest = prior[(figure.Name, figure.Unit)]
                    .OrderBy(point => (point.At - target).Duration()).ThenBy(point => point.At).FirstOrDefault();
                if (closest.Figure is null) return figure with { Trend = null };
                var direction = figure.Value.CompareTo(closest.Figure.Value) switch
                {
                    < 0 => "down",
                    > 0 => "up",
                    _ => "flat",
                };
                return figure with { Trend = new(direction, closest.Figure.Value, closest.At) };
            }).ToArray(),
        };
    }

    private static IEnumerable<(DateTimeOffset At, TeamMemberFigure Figure)> PublishedFigures(
        IReadOnlyList<TeamMemberReportRecordV1> reports, string instanceId, string? name) =>
        reports.Where(report => report.InstanceId == instanceId && report.State == "published" &&
                report.Template == DepartmentReport.Template && report.Figures is not null)
            .SelectMany(report => report.Figures!
                .Where(figure => name is null || figure.Name == name)
                .Select(figure => (new DateTimeOffset(report.PublishedAtUtc), figure)));

    /// <summary>Folds one published night into the workspace's retained weekly operator aggregates.</summary>
    internal IReadOnlyList<OperatorWeeklyAggregate> FoldOperatorWeek(string workspaceId,
        Func<IReadOnlyList<OperatorWeeklyAggregate>, IReadOnlyList<OperatorWeeklyAggregate>> fold)
    {
        lock (_gate)
        {
            var path = PathFor(workspaceId) is { } reports ? Path.ChangeExtension(reports, ".operator-weeks.json") : null;
            IReadOnlyList<OperatorWeeklyAggregate> weeks = _weeks.TryGetValue(workspaceId, out var cached) ? cached
                : path is not null && File.Exists(path)
                    ? JsonSerializer.Deserialize<List<OperatorWeeklyAggregate>>(File.ReadAllText(path), Json) ?? [] : [];
            var next = fold(weeks);
            if (path is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temp, JsonSerializer.Serialize(next, Json));
                    File.Move(temp, path, true);
                }
                finally
                {
                    File.Delete(temp);
                }
            }
            return _weeks[workspaceId] = next;
        }
    }

    private void Save(string workspaceId, IReadOnlyList<TeamMemberReportRecordV1> reports)
    {
        if (PathFor(workspaceId) is { } path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(reports, Json));
                File.Move(temp, path, true);
            }
            finally
            {
                File.Delete(temp);
            }
        }
        _states[workspaceId] = reports;
    }

    private IReadOnlyList<TeamMemberReportRecordV1> Load(string workspaceId)
    {
        if (_states.TryGetValue(workspaceId, out var reports)) return reports;
        var path = TeamMemberDataNames.ReadPath(PathFor(workspaceId));
        reports = path is not null && File.Exists(path)
            ? JsonSerializer.Deserialize<List<TeamMemberReportRecordV1>>(File.ReadAllText(path), Json) ?? [] : [];
        return _states[workspaceId] = reports.Select(report => WithInstanceId(workspaceId, report)).ToArray();
    }

    private static TeamMemberReportRecordV1 WithInstanceId(string workspaceId, TeamMemberReportRecordV1 report)
        => report.InstanceId is not null ? report : report with
        {
            InstanceId = TeamMemberActivationStore.InstanceKey(workspaceId, report.TeamMemberId),
        };

    private string? PathFor(string workspaceId)
    {
        if (_root is null) return null;
        if (!TeamMemberSlug.Pattern().IsMatch(workspaceId))
            throw new ArgumentException("Invalid workspace id.");
        return Path.Combine(_root, workspaceId + ".json");
    }
}
