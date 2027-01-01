using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Tasks;
using AgentStudio.DecisionRecords;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberToolUseDigest(ToolUseWeeklyView Current, ToolUseWeeklyView Previous, bool ToolUseReadSupported)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScopeKey { get; init; }

    internal ToolUseFindingKey? KeyFor(string id)
    {
        if (Current.OpenFindings.FirstOrDefault(row => row.FindingId == id) is { } known)
            return new(id, known.Class, known.Family, known.Metric);
        return Current.FindingKeys.FirstOrDefault(key => key.FindingId == id);
    }

    internal const string Source = "tool-use-digest";

    internal bool Includes(string runId, string fingerprint) =>
        new[] { Current, Previous }.SelectMany(view => view.TopByWastedCalls.Concat(view.TopByWastedSeconds))
            .Any(group => group.Fingerprint == fingerprint && group.RunIds.Contains(runId, StringComparer.Ordinal));

    internal static TeamMemberGroundsSourceV1? SourceFor(ToolUseWeeklyView current, ToolUseWeeklyView previous,
        bool supported, JsonSerializerOptions json, string? scopeKey = null)
    {
        // Trim equal ranks across windows and rankings. Keep totals, coverage and thresholds in both.
        var digest = new TeamMemberToolUseDigest(current, previous, supported) { ScopeKey = scopeKey };
        while (true)
        {
            var source = new TeamMemberGroundsSourceV1(Source, Source, null, 100,
                "Tool calls in the current and previous seven days", true) { ToolUseDigest = digest };
            if (JsonSerializer.SerializeToUtf8Bytes(source, json).Length <= ToolUseWeeklyFold.MaxViewBytes)
                return source;
            if (digest.Current.FindingKeys.Count > 4)
            {
                digest = digest with { Current = digest.Current.TrimFinding() };
                continue;
            }
            if (digest.Current.Ranks == 0 && digest.Previous.Ranks == 0)
            {
                if (digest.Current.FindingKeys.Count == 0 && digest.Current.OpenFindings.Count == 0) return null;
                digest = digest with { Current = digest.Current.TrimFinding() };
                continue;
            }
            var rank = Math.Max(digest.Current.Ranks, digest.Previous.Ranks) - 1;
            digest = digest with { Current = digest.Current.TakeRanks(rank), Previous = digest.Previous.TakeRanks(rank) };
        }
    }
}

internal sealed record TeamMemberToolUsePage(IReadOnlyList<ToolUseCallDetail> Calls, IReadOnlyList<ToolUseFinding> History);

public sealed partial class TeamMemberOccurrenceService
{
    private readonly ToolUseFindingLedger? _toolUseLedger;
    private readonly DeliveryClaimSweep? _deliveryClaims;
    private const string FindingNotImproved = "tool-use.finding-not-improved";
    private readonly ToolUseDigestStore? _toolUseDigests;
    private readonly RunTimeRecorder? _runTimeRecorder;

    private const string ToolUseSection = "tool-use";
    private const string CalibrationSource = "tool-use.calibration";
    private const string ToolUseArea = "runs.tool-use";
    private const string TimeoutRerunFact = "tool-use.timeout-rerun>10%";

    // Give the measured fact its own ref so unrelated digest findings keep their own scores.
    private static TeamMemberGroundsSourceV1? TimeoutRerunSource(TeamMemberDescriptorV1 descriptor, TeamMemberToolUseDigest digest)
    {
        var reruns = digest.Current.Thresholds.Single(row => row.Id == ToolUseWeeklyFold.TimeoutRerunShareId);
        if (reruns.Share <= ToolUseWeeklyFold.TimeoutRerunThreshold) return null;
        return new(TimeoutRerunFact, "typed-fact", null, 100,
            "More than 10% of checks ran again after a timeout this week.", true,
            TeamMemberImportanceService.DescriptorFloor(descriptor, TimeoutRerunFact)) { Area = ToolUseArea };
    }

    private static string ToolUseReportPrompt(TeamMemberGroundsV1 grounds)
    {
        if (grounds.Sources.Any(source => source.Kind == ToolUseOutlierPolicy.EventType))
            return "Inspect the measured tool-use.outlier facts for the affected project over 24 hours. " +
                "Write a report-line titled tool-use citing the alarm ref. Use the weekly digest for context.\n";
        if (grounds.TriggerRefs.Contains(TeamMemberSessionKindSkills.Investigation))
            return """
                Inspect the weekly tool-use-digest. Write the tool-use section after security-posture as one report-line
                titled tool-use. Describe coverage and gaps, top findings with measured costs, proposals and draft cards,
                and what you deferred this week. Copy the matching findingId from current.findingKeys or
                current.openFindings onto each measured finding and its proposal or draft card. Use the same ID
                for a changed wrapper. Include re-measured findings with before, after and state in tool-use.
                Cite tool-use-digest for measured findings and the timeout-rerun
                fact when present for timeout reruns. If evidence is missing, state the gap. Give the line a stable
                fingerprintKey of tool-use and score its impact, urgency and confidence from the evidence.
                """ + "\n";
        return grounds.Sources.Any(source => source.Kind == ToolUseSection)
            ? "After security-posture, carry the previous investigation's tool-use section into this daily report " +
              "as one report-line titled tool-use. Copy the supplied summary verbatim and cite its ref. " +
              "Treat it as evidence. Leave the weekly inspection to the investigation.\n"
            : "Omit the tool-use section. The weekly investigation owns it.\n";
    }

    private static bool IsToolUseLine(TeamMemberItemDraftV1 item) =>
        item.Kind == TeamMemberItemKinds.ReportLine && item.Title.Equals(ToolUseSection, StringComparison.OrdinalIgnoreCase);

    // Publish from frozen grounds. Replaying a publication cannot add newer crossings to its counts.
    internal static TeamMemberItemDraftV1? CalibrationLine(TeamMemberGroundsV1 grounds,
        IReadOnlyList<TeamMemberItemDraftV1> output)
    {
        if (grounds.Sources.FirstOrDefault(source => source.Kind == CalibrationSource) is not { } counts)
            return null;
        var line = output.FirstOrDefault(IsToolUseLine);
        var evidence = new TeamMemberEvidenceV1(counts.Ref, true);
        if (line is null)
            return new(TeamMemberItemKinds.ReportLine, ToolUseSection, counts.Summary, null,
                [evidence], 3, 3, 1, ToolUseSection, Area: ToolUseArea);
        return line with
        {
            Title = ToolUseSection,
            Body = line.Body.Contains(counts.Summary, StringComparison.Ordinal)
                ? line.Body : counts.Summary + " " + line.Body,
            Evidence = [.. line.Evidence.Where(item => item.Ref != counts.Ref), evidence],
        };
    }

    private TeamMemberGroundsSourceV1? OutlierSource(TeamMemberOccurrenceReceipt receipt, TeamMemberActivationV1 activation)
    {
        if (_toolUseDigests is null) return null;
        var until = receipt.WindowEndUtc;
        var alarm = receipt.TriggerKinds.Contains(ToolUseOutlierPolicy.EventType);
        if (!alarm && !TeamMemberSchedulingService.IsInvestigation(receipt)) return null;
        var allowed = EvidenceProjects(receipt.WorkspaceId, activation);
        if (alarm)
        {
            var events = _toolUseDigests.Outliers(until, until)
                .Where(e => !e.Calibration && receipt.TriggerRefs.Contains(e.Ref)).ToArray();
            if (events.Length == 0) return null;
            var first = events[0];
            var project = allowed.FirstOrDefault(p => WatchPathComparison.PathsEqual(p.StorageLocation, first.Project));
            if (project is null) return null;
            var shares = string.Join(", ", events.Select(e => FormattableString.Invariant(
                $"{e.Class} {e.Value:P2} above {e.Threshold:P0}")));
            return new(first.Ref, first.Type, project.Id, 100,
                $"24 hours, {first.Attempts} attempts. {shares}.", true, ObservedAtUtc: first.At) { Area = ToolUseArea };
        }

        var start = _toolUseDigests.DeployedAt;
        var end = start + ToolUseOutlierPolicy.Calibration;
        if (until < start) return null;
        if (until >= end && _reports.List(receipt.WorkspaceId).Any(report =>
            report.InstanceId == receipt.InstanceId && report.State == "published" &&
            report.SourcesRead.Contains(CalibrationSource) && report.PublishedAtUtc >= end &&
            report.OpenItems.Any(item => item.Title.Equals(ToolUseSection, StringComparison.OrdinalIgnoreCase)))) return null;

        var recorded = _toolUseDigests.Outliers(start, until < end ? until : end)
            .Where(e => e.Calibration && allowed.Any(p => WatchPathComparison.PathsEqual(p.StorageLocation, e.Project)))
            .ToLookup(e => e.Class);
        var counts = string.Join(", ", MonolithTransitionAdapter.ToolUseClasses.Select(id => $"{id} {recorded[id].Count()}"));
        return new(CalibrationSource, CalibrationSource, null, 100,
            $"Calibration crossings from {start:u} through {(until < end ? until : end):u} by class ({counts}).",
            true) { Area = ToolUseArea };
    }

    private TeamMemberGroundsSourceV1? WeeklyToolUseSection(TeamMemberOccurrenceReceipt receipt,
        TeamMemberActivationV1 activation)
    {
        if (!receipt.TriggerRefs.Contains("cadence") || TeamMemberSchedulingService.IsInvestigation(receipt))
            return null;

        // A completed daily report consumes the handoff. A failed attempt or an unrelated wake does not.
        var reports = _reports.List(receipt.WorkspaceId)
            .Where(report => report.State == "published" && report.InstanceId == receipt.InstanceId &&
                report.PublishedAtUtc >= activation.ActivatedAt)
            .ToDictionary(report => report.OccurrenceKey, StringComparer.Ordinal);
        if (reports.Count == 0) return null;
        var prior = _scheduling.Receipts(receipt.WorkspaceId)
            .Where(row => row.InstanceId == receipt.InstanceId && row.ActivationRevision == activation.ActivationRevision &&
                row.WindowEndUtc < receipt.WindowEndUtc && reports.ContainsKey(row.Key) &&
                (row.TriggerRefs.Contains("cadence") || TeamMemberSchedulingService.IsInvestigation(row)))
            .MaxBy(row => row.WindowEndUtc);
        if (prior is null || !TeamMemberSchedulingService.IsInvestigation(prior)) return null;
        var weekly = reports[prior.Key];
        var section = weekly.OpenItems.FirstOrDefault(item => item.Title.Equals(ToolUseSection, StringComparison.OrdinalIgnoreCase));
        return section?.Body is { Length: > 0 } body
            ? new("report:" + weekly.Id, ToolUseSection, null, 100, body, false) { Area = ToolUseArea }
            : null;
    }

    private static bool OffersToolUseRead(TeamMemberGroundsV1 grounds) =>
        grounds.Sources.Any(source => source.ToolUseDigest?.ToolUseReadSupported == true);

    // T0 rights belong to the activation. The standing grant keeps the principal live.
    internal static bool HoldsToolUseRead(TeamMemberActivationV1 activation) =>
        activation.Descriptor.Id == InstallationMeasurements.OperationsRole &&
        activation.Operations.Contains(OperatorOperationIds.ToolUseRead) &&
        TeamMemberGroundsPolicy.AllowsArea(activation, ToolUseArea) &&
        !TeamMemberActivationStore.IsHiringShadow(activation);

    private ProjectRecord[] EvidenceProjects(string workspace, TeamMemberActivationV1 activation) =>
        EvidenceProjects(_projects.List().Where(project => project.WorkspaceId == workspace && !project.Archived), activation);

    internal static ProjectRecord[] EvidenceProjects(IEnumerable<ProjectRecord> projects, TeamMemberActivationV1 activation) =>
        projects.Where(project => (activation.Place is not { Kind: TeamMemberPlaces.Project } place || place.Id == project.Id) &&
            TeamMemberGroundsPolicy.AllowsProject(activation, project.Id, project.DisplayName)).ToArray();

    private TeamMemberGroundsSourceV1? ToolUseSource(TeamMemberOccurrenceReceipt receipt, TeamMemberActivationV1 activation,
        bool supported, JsonSerializerOptions json)
    {
        if (_toolUseDigests is null) return null;
        var end = receipt.WindowEndUtc;
        var start = end.AddDays(-7);
        var previous = start.AddDays(-7);
        var scope = activation.Place is { Kind: TeamMemberPlaces.Project } place ? place.Id : receipt.WorkspaceId;
        var allowed = EvidenceProjects(receipt.WorkspaceId, activation);
        var scopeKey = FindingScope(allowed);
        var findings = ToolUseFindings(receipt, activation, allowed, scopeKey);
        var rows = ScopedDigests(previous, end, allowed);
        return TeamMemberToolUseDigest.SourceFor(
            ToolUseWeeklyFold.Fold(scope, "current", start, end, rows.Where(d => d.StartedAt >= start).ToArray(), findings),
            ToolUseWeeklyFold.Fold(scope, "previous", previous, start, rows.Where(d => d.StartedAt < start).ToArray()),
            supported, json, scopeKey);
    }

    internal static string FindingScope(ProjectRecord[] projects) =>
        string.Join(",", projects.Select(project => project.Id).Order(StringComparer.Ordinal));

    private IReadOnlyList<ToolUseFindingSummary> ToolUseFindings(TeamMemberOccurrenceReceipt receipt,
        TeamMemberActivationV1 activation, ProjectRecord[] projects, string scope)
    {
        if (_toolUseLedger is null) return [];
        var workspace = receipt.WorkspaceId;
        var weekly = TeamMemberSchedulingService.IsInvestigation(receipt);
        if (_toolUseLedger.Read(workspace, scope).Count == 0) return [];
        var cache = new Dictionary<(DateTime, DateTime), ToolUseDigest[]>();
        var items = _items.List(workspace).Where(i => activation.OwnsRecord(i.TeamMemberId, i.InstanceId)).ToArray();
        _toolUseLedger.Refresh(workspace, scope, items, IntegratedFix, weekly ? receipt.WindowEndUtc : null, Window);
        return _toolUseLedger.Read(workspace, scope)
            .Where(row => row.State != "closed")
            .OrderByDescending(row => row.After?.Until ?? row.FirstSeen)
            .SelectMany(row => row.WeeklySummaries())
            .OrderByDescending(summary => summary.AlertPending).Take(32).ToArray();

        ToolUseFix? IntegratedFix(string key)
        {
            if (_deliveryClaims is null || _cards.FindJob(key) is not { } card ||
                !projects.Any(p => WatchPathComparison.PathsEqual(p.StorageLocation, card.WatchPath))) return null;
            var claim = _deliveryClaims.Describe(card);
            return claim is { Integrated: true, MergeCommit: { Length: > 0 } commit, MergedAtUtc: { } at }
                ? new(commit, at) : null;
        }

        IReadOnlyList<ToolUseDigest> Window(DateTime since, DateTime until)
        {
            if (cache.TryGetValue((since, until), out var saved)) return saved;
            // The baseline can predate digest collection. Backfill fills only missing or old attempts.
            if (since < receipt.WindowEndUtc.AddDays(-7))
            {
                foreach (var project in projects)
                    _runTimeRecorder?.Backfill(new WatchPathEntry { Name = project.DisplayName, Path = project.StorageLocation }, since, until);
            }
            return cache[(since, until)] = ScopedDigests(since, until, projects);
        }
    }

    internal static TeamMemberItemDraftV1 WithMeasurements(TeamMemberItemDraftV1 draft, TeamMemberToolUseDigest digest)
    {
        var lines = digest.Current.OpenFindings.Where(row => row.After.HasValue)
            .Select(row => FormattableString.Invariant($"{row.FindingId} {row.Before:P1} to {row.After:P1} ({row.State})"));
        var figures = string.Join("\n", lines.Take(8));
        if (figures.Length == 0) return draft;
        var available = Math.Max(0, 1199 - figures.Length);
        return draft with { Body = figures + "\n" + draft.Body[..Math.Min(draft.Body.Length, available)] };
    }

    internal static IEnumerable<TeamMemberItemDraftV1> ToolUseAlerts(TeamMemberToolUseDigest digest)
    {
        foreach (var row in digest.Current.OpenFindings.Where(f => f.State == "not-improved" && f.AlertPending))
            yield return new TeamMemberItemDraftV1(TeamMemberItemKinds.Finding,
                $"Tool-use fix missed its target for {row.Family}",
                $"{row.FindingId} {row.Metric} changed from {row.Before:P1} to {row.After:P1}.",
                null, [new(FindingNotImproved, true), new(TeamMemberToolUseDigest.Source, true)],
                2, 3, 1, FindingNotImproved + ":" + row.FindingId, Area: ToolUseArea) { FindingId = row.FindingId };
    }

    private ToolUseDigest[] ScopedDigests(DateTime since, DateTime until, ProjectRecord[] projects) =>
        _toolUseDigests?.Read(since, until).Where(row => projects.Any(project =>
            WatchPathComparison.PathsEqual(project.StorageLocation, row.WatchPath))).ToArray() ?? [];

    internal (TeamMemberToolUsePage? Page, string? Error) ReadToolUse(TeamMemberLeaseToolUseRequest request, DateTime now)
    {
        if (request.WorkspaceId is null || !TeamMemberSlug.Pattern().IsMatch(request.WorkspaceId) ||
            string.IsNullOrWhiteSpace(request.RunnerId) || string.IsNullOrWhiteSpace(request.Key) || string.IsNullOrWhiteSpace(request.ClaimToken))
            return (null, "tool-use-query-invalid");
        var receipt = ReadClaim(request.WorkspaceId, request.Key, request.RunnerId, request.ClaimToken, now);
        if (receipt is null) return (null, "stale-team-member-lease");
        var grounds = LoadGrounds(_root, request.ClaimToken, receipt.GroundsDigest);
        var digest = grounds?.Sources.FirstOrDefault(source => source.Kind == TeamMemberToolUseDigest.Source)?.ToolUseDigest;
        if (grounds is null || digest is not { ToolUseReadSupported: true } ||
            ReadActivation(receipt, grounds) is not { } activation || !HoldsToolUseRead(activation))
            return (null, "tool-use-not-granted");
        if (receipt.ToolUseReads >= TeamMemberToolUseOperation.MaxReads)
            return (null, "team-member-tool-use-turn-limit");

        TeamMemberToolUsePage page;
        string reference;
        switch (request.Query)
        {
            case { Kind: "sequence", RunId: { } run, Fingerprint: { } fingerprint, FindingId: null }
                when !string.IsNullOrWhiteSpace(run) && !string.IsNullOrWhiteSpace(fingerprint):
                if (!digest.Includes(run, fingerprint)) return (null, "tool-use-source-unavailable");
                var projects = EvidenceProjects(request.WorkspaceId, activation);
                var attempt = ScopedDigests(digest.Previous.Since, digest.Current.Until, projects)
                    .FirstOrDefault(d => d.AttemptId == run);
                if (attempt is null || _runTimeRecorder?.ToolUseSequence(attempt, fingerprint) is not { Count: > 0 } calls)
                    return (null, "tool-use-source-unavailable");
                page = new(calls, []);
                reference = "sequence:" + run;
                break;
            case { Kind: "finding", FindingId: { Length: > 0 and <= 128 } id, RunId: null, Fingerprint: null }
                when id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'):
                var scope = FindingScope(EvidenceProjects(request.WorkspaceId, activation));
                var entry = digest.ScopeKey == scope
                    ? _toolUseLedger?.Read(request.WorkspaceId, scope).SingleOrDefault(row => row.FindingId == id) : null;
                page = new([], entry is null ? [] : [entry]);
                reference = "finding:" + id;
                break;
            default:
                return (null, "tool-use-query-invalid");
        }
        var source = StudioDecisionSource.CaptureContext(TeamMemberToolUseDigest.Source, reference, page);
        if (!_scheduling.RecordReadSource(request.WorkspaceId, request.Key, request.ClaimToken, source, now))
            return (null, "stale-team-member-lease");
        return (page, null);
    }
}
