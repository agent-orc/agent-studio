using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Pipeline;
using AgentStudio.Shared;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Watcher;

namespace AgentStudio.TeamMembers;

/// <summary>One revision-tagged gate stage of one gate attempt (the gate run ID).</summary>
public sealed record SteeringStageReceipt(string Project, string StageId, string Attempt, string? Revision, string Host,
    GateStageOutcome Outcome, long? PeakRssBytes, long DurationMs, long AdmissionMs, DateTimeOffset AtUtc)
{
    /// <summary>Cards and batch of the gate run; used only to join cases and reports.</summary>
    internal IReadOnlyList<string> Cards { get; init; } = [];
    internal string? BatchId { get; init; }

    /// <summary>The verdict of the whole gate run (GP-D9 B red verifications).</summary>
    internal string? RunOutcome { get; init; }

    /// <summary>The plan source that supplied the stage declaration, or null for an undeclared legacy stage.</summary>
    internal string? DeclarationSource { get; init; }
}

/// <summary>A Fleet operator case or Reliability engineer report, cited by its stable ID and revision.</summary>
public sealed record SteeringSourceRef(string Kind, string Id, string Revision, DateTimeOffset ObservedAtUtc);

/// <summary>Project, stage, attempt and revision identity of a condition. Missing parts are named, never guessed.</summary>
public sealed record SteeringIdentity(string ProjectId, string? StageId, IReadOnlyList<string> Attempts, string? Revision,
    IReadOnlyList<string> Unknowns)
{
    public bool Complete => StageId is not null && Attempts.Count > 0 && ReviewSubjectStore.IsValidResultSha(Revision);
}

public sealed record SteeringBaseline(DateTimeOffset FromUtc, DateTimeOffset ToUtc, int Attempts, int Failures,
    IReadOnlyDictionary<string, int> Outcomes, long? P95PeakRssBytes, int RssMeasured, long? P95DurationMs,
    long? P95AdmissionMs);

public sealed record SteeringVerificationReceipt(string Revision, string GateStep, string SourceJobId,
    DateTimeOffset RecordedAtUtc);

/// <summary>
/// One Steering condition: the sources that describe the same failing stage
/// and failure class in one project, the receipts that prove it, and the
/// digest of the attempts seen so far.
/// </summary>
public sealed record SteeringCondition(string Key, IReadOnlyList<SteeringSourceRef> Sources, SteeringIdentity Identity,
    string? FailureClass, string EvidenceDigest, SteeringBaseline? Baseline);

public sealed record SteeringEvidenceSnapshot(IReadOnlyList<SteeringCondition> Conditions,
    SteeringVerificationReceipt? LastGreen, IReadOnlyList<SteeringEvidenceCoverage> Coverage);

/// <summary>
/// Maps Fleet operator cases and Reliability engineer reports to the
/// gate-stage receipts of the gate run ledger and to retained green
/// verification receipts. Only reads; each source is read after the live
/// Steering grant admits it.
/// </summary>
public sealed class SteeringEvidence(IConfiguration config, GateRunLedger gateRuns, OperatorCoordinationStore cases,
    TeamMemberReportStore reports, WatcherCaseStore watcherCases, TimeProvider time, ILogger<SteeringEvidence> logger)
{
    internal const string StageSource = "gate-stage-receipts";
    internal const string VerificationSource = "verification-receipts";
    internal const string FleetSource = "fleet-operator-cases";
    internal const string ReliabilitySource = "reliability-reports";
    internal const string ReliabilityRole = "reliability-engineer";
    private static readonly string[] GateFamilies = [FleetOperatorPolicy.Gates, FleetOperatorPolicy.Guardian];
    private static readonly TimeSpan Window = TimeSpan.FromDays(7);

    internal async Task<SteeringEvidenceSnapshot> ReadAsync(ProjectRecord project, string area, string actor,
        Func<string, bool> admitted, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var coverage = new List<SteeringEvidenceCoverage>();
        IReadOnlyList<SteeringStageReceipt>? stages = null;
        if (admitted(StageSource)) stages = Stages(project, now - Window - Window, now);
        coverage.Add(stages is null
            ? new(StageSource, "not-admitted")
            : new(StageSource, stages.Count > 0 ? "retained-stage-receipts" : "missing", stages.Count,
                stages.Count == 0 ? null : stages.Max(row => row.AtUtc)));

        SteeringVerificationReceipt? lastGreen = null;
        if (admitted(VerificationSource))
        {
            var green = PublishedGateEvidenceStore.Read(project.StorageLocation)
                .Where(row => row.Passed && SameProject(project, row.Project) && ReviewSubjectStore.IsValidResultSha(row.TreeSha))
                .ToArray();
            lastGreen = green.MaxBy(row => row.RecordedAtUtc) is { } latest
                ? new(latest.TreeSha, latest.GateStep, latest.SourceJobId, latest.RecordedAtUtc) : null;
            coverage.Add(new(VerificationSource, green.Length > 0 ? "retained-green-receipts" : "missing", green.Length,
                lastGreen?.RecordedAtUtc));
        }
        else coverage.Add(new(VerificationSource, "not-admitted"));

        var mapped = new List<(SteeringSourceRef Source, IReadOnlyList<SteeringStageReceipt> Failing)>();
        if (admitted(FleetSource))
        {
            var fleet = await FleetCasesAsync(project, actor, stages ?? [], ct);
            coverage.Add(fleet is null
                ? new(FleetSource, "unavailable")
                : new(FleetSource, fleet.Count > 0 ? "retained-cases" : "missing", fleet.Count,
                    fleet.Count == 0 ? null : fleet.Max(row => row.Source.ObservedAtUtc)));
            if (fleet is not null) mapped.AddRange(fleet);
        }
        else coverage.Add(new(FleetSource, "not-admitted"));

        if (admitted(ReliabilitySource))
        {
            var reliability = ReliabilityReports(project, stages ?? []);
            coverage.Add(reliability is null
                ? new(ReliabilitySource, "unavailable")
                : new(ReliabilitySource, reliability.Count > 0 ? "retained-reports" : "missing", reliability.Count,
                    reliability.Count == 0 ? null : reliability.Max(row => row.Source.ObservedAtUtc)));
            if (reliability is not null) mapped.AddRange(reliability);
        }
        else coverage.Add(new(ReliabilitySource, "not-admitted"));

        return new(Conditions(project, area, mapped, stages, now), lastGreen, coverage);
    }

    /// <summary>
    /// Owner preview before activation. Fleet operator cases are counted from
    /// the local case store; a Task Server case store is read with the
    /// team member's own principal after activation.
    /// </summary>
    internal SteeringEvidenceCoverage PreviewCoverage(ProjectRecord project, string source)
    {
        if (source == ReliabilitySource)
            return ReliabilityReports(project, []) is { } reports
                ? new(source, reports.Count > 0 ? "retained-reports" : "missing", reports.Count,
                    reports.Count == 0 ? null : reports.Max(row => row.Source.ObservedAtUtc))
                : new(source, "unavailable");
        if (source != FleetSource) return new(source, "unavailable");
        if (cases.LocalOperatorCases is not { } local) return new(source, "linked-after-activation");
        try
        {
            var views = local.Export(project.Id, null, "prospective").Cases
                .Where(view => !view.Case.DetailExpired && view.Case.Workspace == project.WorkspaceId
                    && GateFamilies.Contains(view.Case.Family, StringComparer.Ordinal)).ToArray();
            return new(source, views.Length > 0 ? "retained-cases" : "missing", views.Length,
                views.Length == 0 ? null : views.Max(view => view.Case.CreatedAtUtc));
        }
        catch (Exception ex) when (ex is OperatorCaseException or IOException or JsonException)
        {
            logger.LogWarning(ex, "Steering preview: Fleet operator cases are unavailable for project {ProjectId}", project.Id);
            return new(source, "unavailable");
        }
    }

    /// <summary>
    /// Sources describing the same failing stage and failure class coalesce
    /// into one condition. A source without a complete stage identity stays a
    /// separate condition that names what is unknown.
    /// </summary>
    internal static IReadOnlyList<SteeringCondition> Conditions(ProjectRecord project, string area,
        IReadOnlyList<(SteeringSourceRef Source, IReadOnlyList<SteeringStageReceipt> Failing)> mapped,
        IReadOnlyList<SteeringStageReceipt>? stages, DateTimeOffset now)
    {
        var grouped = new Dictionary<string, (List<SteeringSourceRef> Sources, List<SteeringStageReceipt> Failing, string? Stage, string? Class)>(
            StringComparer.Ordinal);
        foreach (var (source, failing) in mapped)
        {
            var stage = failing.GroupBy(row => row.StageId, StringComparer.Ordinal)
                .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal).FirstOrDefault();
            var failureClass = stage?.GroupBy(row => row.Outcome).OrderByDescending(group => group.Count())
                .ThenBy(group => group.Key).First().Key.ToString();
            var key = stage is null
                ? "unmapped-" + Hash(source.Kind + "\n" + source.Id)[..24]
                : Hash(string.Join("\n", project.Id, area, stage.Key, failureClass))[..24];
            if (!grouped.TryGetValue(key, out var entry))
                grouped[key] = entry = ([], [], stage?.Key, failureClass);
            entry.Sources.Add(source);
            if (stage is not null) entry.Failing.AddRange(stage.Where(row => row.Outcome.ToString() == failureClass));
        }

        return grouped.Select(pair =>
        {
            var (sources, failing, stage, failureClass) = pair.Value;
            var attempts = failing.Select(row => row.Attempt).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var revision = failing.OrderByDescending(row => row.AtUtc).Select(row => row.Revision).FirstOrDefault();
            var unknowns = new List<string>();
            if (stage is null) unknowns.Add("stage");
            if (attempts.Length == 0) unknowns.Add("attempt");
            if (!ReviewSubjectStore.IsValidResultSha(revision)) unknowns.Add("revision");
            if (failing.Count == 0 || failing.Any(row => row.PeakRssBytes is null)) unknowns.Add("peak-rss");
            if (stages is null) unknowns.Add("stage-receipts");
            var digestInput = attempts.Length == 0
                ? string.Join("\n", sources.Select(source => source.Id + "@" + source.Revision).Order(StringComparer.Ordinal))
                : string.Join("\n", attempts);
            return new SteeringCondition(pair.Key,
                sources.DistinctBy(source => (source.Kind, source.Id)).OrderBy(source => source.Id, StringComparer.Ordinal).ToArray(),
                new SteeringIdentity(project.Id, stage, attempts, ReviewSubjectStore.IsValidResultSha(revision) ? revision : null, unknowns),
                failureClass, "sha256:" + Hash(digestInput),
                stage is null || stages is null ? null : Baseline(stages.Where(row => row.StageId == stage).ToArray(), now));
        }).OrderBy(condition => condition.Key, StringComparer.Ordinal).ToArray();
    }

    internal static SteeringBaseline Baseline(IReadOnlyList<SteeringStageReceipt> receipts, DateTimeOffset now)
    {
        var from = now - Window;
        var rows = receipts.Where(row => row.AtUtc >= from && row.AtUtc < now).ToArray();
        var rss = rows.Select(row => row.PeakRssBytes).OfType<long>().ToArray();
        return new(from, now, rows.Length, rows.Count(row => row.Outcome != GateStageOutcome.Passed),
            rows.GroupBy(row => row.Outcome.ToString()).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal),
            P95(rss), rss.Length, P95(rows.Select(row => row.DurationMs).ToArray()),
            P95(rows.Select(row => row.AdmissionMs).ToArray()));
    }

    /// <summary>Revision-tagged stage receipts finished in <c>[from, to]</c>, or null when the gate ledger is unreadable.</summary>
    internal IReadOnlyList<SteeringStageReceipt>? Stages(ProjectRecord project, DateTimeOffset from, DateTimeOffset to)
    {
        try
        {
            var days = Enumerable.Range(0, (int)Math.Ceiling((to - from).TotalDays) + 1)
                .Select(offset => DateOnly.FromDateTime(to.UtcDateTime).AddDays(-offset));
            return days.SelectMany(day => gateRuns.ReadAll(project.DisplayName, day))
                .SelectMany(run => run.Spans.Where(span => span.Stage is { } stage && SameProject(project, stage.Project))
                    .Select(span => new SteeringStageReceipt(project.Id, span.Stage!.StageId, run.RunId, span.Stage.Revision,
                        span.Stage.Host, span.Stage.Outcome, span.Stage.PeakRssBytes, span.Stage.DurationMs,
                        span.Stage.AdmissionMs, span.FinishedAtUtc ?? run.FinishedAtUtc)
                    {
                        Cards = run.Cards, BatchId = run.BatchId, RunOutcome = run.Outcome,
                        DeclarationSource = span.Stage.DeclarationSource,
                    }))
                .Where(row => row.AtUtc >= from && row.AtUtc <= to)
                .DistinctBy(row => (row.Attempt, row.StageId))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "Steering: gate-stage receipts are unavailable for project {ProjectId}", project.Id);
            return null;
        }
    }

    private async Task<IReadOnlyList<(SteeringSourceRef Source, IReadOnlyList<SteeringStageReceipt> Failing)>?> FleetCasesAsync(
        ProjectRecord project, string actor, IReadOnlyList<SteeringStageReceipt> stages, CancellationToken ct)
    {
        OperatorCaseExport export;
        try
        {
            export = await cases.ExecuteCaseAsync<OperatorCaseExport>(new(project.Id, "export", Provenance: "prospective"),
                project.WorkspaceId, actor, ct);
        }
        catch (Exception ex) when (ex is OperatorCaseException or IOException or JsonException or HttpRequestException)
        {
            logger.LogWarning(ex, "Steering: Fleet operator cases are unavailable for project {ProjectId}", project.Id);
            return null;
        }

        var rows = new List<(SteeringSourceRef, IReadOnlyList<SteeringStageReceipt>)>();
        foreach (var view in export.Cases)
        {
            if (view.Case.DetailExpired || view.Case.Workspace != project.WorkspaceId || view.Case.Project != project.Id
                || !GateFamilies.Contains(view.Case.Family, StringComparer.Ordinal) || view.Revisions.Count == 0) continue;
            var facts = view.Revisions[0].Payload is { } payload && payload.TryGetProperty("snapshot", out var snapshot)
                && snapshot.TryGetProperty("facts", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
            var observed = Read(facts, "observedAtUtc") is { } text && DateTimeOffset.TryParse(text, out var at)
                ? at : view.Case.CreatedAtUtc;
            var subject = Read(facts, "subject");
            var host = Read(facts, "host");
            var failing = stages.Where(row => row.Outcome != GateStageOutcome.Passed
                    && row.AtUtc >= observed - Window && row.AtUtc <= observed + TimeSpan.FromHours(1)
                    && (subject is not null && (row.Cards.Contains(subject, StringComparer.OrdinalIgnoreCase)
                            || string.Equals(row.BatchId, subject, StringComparison.Ordinal)
                            || string.Equals(row.Attempt, subject, StringComparison.Ordinal))
                        || host is not null && string.Equals(row.Host, host, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            rows.Add((new SteeringSourceRef("fleet-operator-case", view.Case.CaseId.ToString("D"),
                view.Case.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture), observed), failing));
        }
        return rows;
    }

    private IReadOnlyList<(SteeringSourceRef Source, IReadOnlyList<SteeringStageReceipt> Failing)>? ReliabilityReports(
        ProjectRecord project, IReadOnlyList<SteeringStageReceipt> stages)
    {
        try
        {
            var root = config["TaskRepository"];
            var watcher = string.IsNullOrWhiteSpace(root) ? [] : watcherCases.All(root)
                .Where(item => SameProject(project, item.Project))
                .ToDictionary(item => "case:" + item.Id, StringComparer.OrdinalIgnoreCase);
            var rows = new List<(SteeringSourceRef, IReadOnlyList<SteeringStageReceipt>)>();
            foreach (var report in reports.List(project.WorkspaceId).Where(report => report.IsCompleted
                         && report.RoleId == ReliabilityRole))
            {
                var linked = report.SourcesRead.Where(watcher.ContainsKey).Select(reference => watcher[reference]).ToArray();
                if (linked.Length == 0) continue;
                var cards = linked.SelectMany(item => item.AffectedCards).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var published = new DateTimeOffset(DateTime.SpecifyKind(report.PublishedAtUtc, DateTimeKind.Utc));
                var failing = stages.Where(row => row.Outcome != GateStageOutcome.Passed
                    && row.AtUtc >= published - Window && row.AtUtc <= published
                    && row.Cards.Any(cards.Contains)).ToArray();
                rows.Add((new SteeringSourceRef("reliability-report", report.OccurrenceKey, report.Id, published), failing));
            }
            return rows;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "Steering: Reliability engineer reports are unavailable for project {ProjectId}", project.Id);
            return null;
        }
    }

    private static string? Read(JsonElement facts, string property)
        => facts.ValueKind == JsonValueKind.Object && facts.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static long? P95(IReadOnlyList<long> values)
    {
        if (values.Count == 0) return null;
        var sorted = values.Order().ToArray();
        return sorted[Math.Max(0, (int)Math.Ceiling(sorted.Length * 0.95) - 1)];
    }

    internal static bool SameProject(ProjectRecord project, string? key)
        => string.Equals(project.Id, key, StringComparison.OrdinalIgnoreCase)
           || string.Equals(project.DisplayName, key, StringComparison.OrdinalIgnoreCase);

    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
