using System.Text.Json;

namespace AgentStudio.Personas;

public sealed record PersonaReportItemV1(string ItemId, string Title, int Importance)
{
    public string? Body { get; init; }
}
public sealed record PersonaPublishedGoalReport(string ProjectId, string Key, string State, string Trend);

public sealed record PersonaReportRecordV1(string Id, string PersonaId, string RoleId,
    string OccurrenceKey, string Template, string State, string Reason, DateTime PublishedAtUtc,
    IReadOnlyList<PersonaReportItemV1> OpenItems,
    IReadOnlyList<string> SourcesRead, IReadOnlyList<string> SourcesMissing,
    long TokensUsed, int SessionsUsed)
{
    public string? InstanceId { get; init; }
    public IReadOnlyList<string> Coverage { get; init; } = [];
    /// <summary>Published article refs (<c>magazine:scope/slug@revision</c>) this report contributes to the team issue.</summary>
    public IReadOnlyList<string> ReportRefs { get; init; } = [];
    public IReadOnlyList<PersonaPublishedGoalReport> GoalReports { get; init; } = [];
    internal bool IsCompleted => State is "published" or "shadow";
}

/// <summary>Application-owned workspace reports and staged fleet diagnosis reports.</summary>
public sealed class PersonaReportStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string? _root;
    private readonly Dictionary<string, IReadOnlyList<PersonaReportRecordV1>> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<OperatorWeeklyAggregate>> _weeks = new(StringComparer.Ordinal);

    public PersonaReportStore(IConfiguration configuration) : this(
        string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null
            : Path.Combine(configuration["TaskRepository"]!, ".metadata", "persona-reports")) { }
    public PersonaReportStore(string? root) => _root = root;

    public IReadOnlyList<PersonaReportRecordV1> List(string workspaceId)
    {
        lock (_gate) return [.. Load(workspaceId)];
    }

    public PersonaReportRecordV1 SaveStub(string workspaceId, PersonaOccurrenceReceipt receipt,
        PersonaDescriptorV1 descriptor, IReadOnlyList<PersonaItemV1> items,
        IReadOnlyList<PersonaOccurrenceReceipt> receipts, DateTime now)
        => SaveStub(workspaceId, receipt, descriptor.Report.Template, descriptor.Report.MaxItems, items, receipts, now);

    internal PersonaReportRecordV1 SaveFleetStub(PersonaOccurrenceReceipt receipt,
        IReadOnlyList<PersonaOccurrenceReceipt> receipts, DateTime now)
        => SaveStub(receipt.WorkspaceId, receipt, FleetOperatorPolicy.ReportTemplate, 0, [], receipts, now);

    private PersonaReportRecordV1 SaveStub(string workspaceId, PersonaOccurrenceReceipt receipt,
        string template, int maxItems, IReadOnlyList<PersonaItemV1> items,
        IReadOnlyList<PersonaOccurrenceReceipt> receipts, DateTime now)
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
            var open = items.Where(i => (i.InstanceId ?? PersonaActivationStore.InstanceKey(workspaceId, i.PersonaId)) == receipt.InstanceId && i.State is "open" or "draft")
                .OrderByDescending(i => i.Importance).ThenBy(i => i.CreatedAtUtc)
                .Take(maxItems)
                .Select(i => new PersonaReportItemV1(i.Id, i.Title, i.Importance)).ToArray();
            var report = new PersonaReportRecordV1("prp_" + Guid.CreateVersion7().ToString("N"),
                receipt.PersonaId, receipt.RoleId, receipt.Key, template,
                "stub", receipt.Reason ?? "persona-admission-refused", now, open, [],
                receipt.TriggerRefs, week.Sum(r => r.BudgetTokens),
                week.Count(r => r.State != PersonaOccurrenceStates.Waiting)) { InstanceId = receipt.InstanceId };
            Save(workspaceId, [.. reports, report]);
            return report;
        }
    }

    public PersonaReportRecordV1 SaveCompleted(string workspaceId, PersonaOccurrenceReceipt receipt,
        PersonaActivationV1 activation, PersonaGroundsV1 grounds,
        IReadOnlyList<PersonaItemV1> items, IReadOnlyList<PersonaReportItemV1> completionItems,
        DateTime now, IReadOnlyList<PersonaPublishedGoalReport>? goalReports = null)
        => SaveCompleted(workspaceId, BuildCompleted(receipt, activation, grounds, items, now, completionItems)
            with { GoalReports = goalReports ?? [] });

    internal static PersonaReportRecordV1 BuildCompleted(PersonaOccurrenceReceipt receipt,
        PersonaActivationV1 activation, PersonaGroundsV1 grounds, IReadOnlyList<PersonaItemV1> items,
        DateTime now, IReadOnlyList<PersonaReportItemV1>? completionItems = null)
    {
        var template = PersonaReportTemplates.Find(activation.Descriptor.Report.Template);
        var kinds = grounds.Sources.Select(s => s.Kind).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var coverage = template?.Anchors.Select(anchor => anchor + ":" +
            (grounds.Sources.Any(s => s.Summary.Contains(anchor.Replace('-', ' '), StringComparison.OrdinalIgnoreCase)
                || s.Summary.Contains(anchor, StringComparison.OrdinalIgnoreCase))
                ? "observed" : "no-evidence")).ToArray() ?? [];
        var completedById = completionItems?.ToDictionary(i => i.ItemId, StringComparer.Ordinal);
        var reportItems = items.Where(i => completionItems is null || !PersonaFingerprint.IsRefusal(i))
            .Select(i => (Item: i, Completion: completedById?.GetValueOrDefault(i.Id)))
            .Where(entry => entry.Completion is not null || entry.Item.State is "open" or "draft")
            .OrderByDescending(entry => entry.Completion is not null)
            .ThenByDescending(entry => entry.Completion?.Importance ?? entry.Item.Importance)
            .Take(activation.Descriptor.Report.MaxItems)
            .Select(entry => entry.Completion ??
                new PersonaReportItemV1(entry.Item.Id, entry.Item.Title, entry.Item.Importance)
                { Body = completionItems is null ? null : entry.Item.Body }).ToArray();
        return new PersonaReportRecordV1("prp_" + Guid.CreateVersion7().ToString("N"),
            activation.PersonaId, activation.RoleId ?? activation.Descriptor.Id, receipt.Key,
            activation.Descriptor.Report.Template,
            receipt.WindowEndUtc <= activation.ShadowUntil ? "shadow" : "published", "completed", now,
            reportItems,
            grounds.Sources.Select(s => s.Ref).ToArray(),
            template?.SourceKinds.Where(kind => !kinds.Contains(kind)).ToArray() ?? [],
            receipt.Tokens, 1) { InstanceId = receipt.InstanceId, Coverage = coverage };
    }

    /// <summary>The operator's contribution to the team issue: brief items plus the published article ref.</summary>
    internal static PersonaReportRecordV1 BuildOperatorBrief(PersonaOccurrenceReceipt receipt,
        OperatorBriefDocument brief, string reportRef, DateTime now)
        => new("prp_" + Guid.CreateVersion7().ToString("N"), receipt.PersonaId, FleetOperatorPolicy.RoleId,
            receipt.Key, FleetOperatorPolicy.ReportTemplate, "published", brief.NoCall ? "no-call" : "completed", now,
            brief.Items, [.. brief.Sources.Select(s => s.Kind + ":" + s.Ref)], [], receipt.Tokens, 1)
        {
            InstanceId = receipt.InstanceId, ReportRefs = [reportRef],
        };

    internal PersonaReportRecordV1 SaveCompleted(string workspaceId, PersonaReportRecordV1 report)
    {
        lock (_gate)
        {
            var reports = Load(workspaceId);
            report = WithInstanceId(workspaceId, report);
            var existing = reports.FirstOrDefault(r => r.OccurrenceKey == report.OccurrenceKey && r.IsCompleted);
            if (existing is not null) return existing;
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

    private void Save(string workspaceId, IReadOnlyList<PersonaReportRecordV1> reports)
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

    private IReadOnlyList<PersonaReportRecordV1> Load(string workspaceId)
    {
        if (_states.TryGetValue(workspaceId, out var reports)) return reports;
        var path = PathFor(workspaceId);
        reports = path is not null && File.Exists(path)
            ? JsonSerializer.Deserialize<List<PersonaReportRecordV1>>(File.ReadAllText(path), Json) ?? [] : [];
        return _states[workspaceId] = reports.Select(report => WithInstanceId(workspaceId, report)).ToArray();
    }

    private static PersonaReportRecordV1 WithInstanceId(string workspaceId, PersonaReportRecordV1 report)
        => report.InstanceId is not null ? report : report with
        {
            InstanceId = PersonaActivationStore.InstanceKey(workspaceId, report.PersonaId),
        };

    private string? PathFor(string workspaceId)
    {
        if (_root is null) return null;
        if (!PersonaSlug.Pattern().IsMatch(workspaceId))
            throw new ArgumentException("Invalid workspace id.");
        return Path.Combine(_root, workspaceId + ".json");
    }
}
