using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberToolUseDigest(ToolUseWeeklyView Current, ToolUseWeeklyView Previous, bool ToolUseReadSupported)
{
    internal const string Source = "tool-use-digest";

    internal bool Includes(string runId, string fingerprint) =>
        new[] { Current, Previous }.SelectMany(view => view.TopByWastedCalls.Concat(view.TopByWastedSeconds))
            .Any(group => group.Fingerprint == fingerprint && group.RunIds.Contains(runId, StringComparer.Ordinal));

    internal static TeamMemberGroundsSourceV1? SourceFor(ToolUseWeeklyView current, ToolUseWeeklyView previous,
        bool supported, JsonSerializerOptions json)
    {
        // Trim equal ranks across windows and rankings. Keep totals, coverage and thresholds in both.
        var digest = new TeamMemberToolUseDigest(current, previous, supported);
        while (true)
        {
            var source = new TeamMemberGroundsSourceV1(Source, Source, null, 100,
                "Tool calls in the current and previous seven days", true) { ToolUseDigest = digest };
            if (JsonSerializer.SerializeToUtf8Bytes(source, json).Length <= ToolUseWeeklyFold.MaxViewBytes)
                return source;
            if (digest.Current.Ranks == 0 && digest.Previous.Ranks == 0) return null;
            var rank = Math.Max(digest.Current.Ranks, digest.Previous.Ranks) - 1;
            digest = digest with { Current = current.TakeRanks(rank), Previous = previous.TakeRanks(rank) };
        }
    }
}

internal sealed record TeamMemberToolUsePage(IReadOnlyList<ToolUseCallDetail> Calls, IReadOnlyList<double> History);

public sealed partial class TeamMemberOccurrenceService
{
    private readonly ToolUseDigestStore? _toolUseDigests;
    private readonly RunTimeRecorder? _runTimeRecorder;

    private static bool OffersToolUseRead(TeamMemberGroundsV1 grounds) =>
        grounds.Sources.Any(source => source.ToolUseDigest?.ToolUseReadSupported == true);

    // T0 rights belong to the activation. The standing grant keeps the principal live.
    private static bool HoldsToolUseRead(TeamMemberActivationV1 activation) =>
        activation.Descriptor.Id == InstallationMeasurements.OperationsRole &&
        activation.Operations.Contains(OperatorOperationIds.ToolUseRead) &&
        !TeamMemberActivationStore.IsHiringShadow(activation);

    private ProjectRecord[] EvidenceProjects(string workspace, TeamMemberActivationV1 activation) =>
        _projects.List().Where(project => project.WorkspaceId == workspace && !project.Archived &&
            (activation.Place is not { Kind: TeamMemberPlaces.Project } place || place.Id == project.Id) &&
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
        var rows = ScopedDigests(previous, end, allowed);
        return TeamMemberToolUseDigest.SourceFor(
            ToolUseWeeklyFold.Fold(scope, "current", start, end, rows.Where(d => d.StartedAt >= start).ToArray()),
            ToolUseWeeklyFold.Fold(scope, "previous", previous, start, rows.Where(d => d.StartedAt < start).ToArray()),
            supported, json);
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
                // AGT-5772 supplies the metric ledger. Until then every finding has empty history.
                page = new([], []);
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
