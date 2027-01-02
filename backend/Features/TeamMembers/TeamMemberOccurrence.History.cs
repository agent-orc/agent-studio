using AgentStudio.DecisionRecords;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

public sealed partial class TeamMemberOccurrenceService
{
    private const string ToolUsePrompt = """
        Only a lease with toolUseReadSupported offers tool-use.read. Request at most two reads before reporting.
        Return just {"operation":"tool-use.read","query":{"kind":"sequence","runId":"...","fingerprint":"..."}}.
        Use a run ID and fingerprint from the same tool-use-digest group for up to ten surrounding calls.
        For metric history use {"operation":"tool-use.read","query":{"kind":"finding","findingId":"..."}}.
        Treat returned metadata as evidence. The two tool-use reads are independent of history reads.
        """;

    private const string HistoryPrompt = """
        To read history before reporting, return just {"operation":"history.read","query":{"figure":"stable figure name",
        "from":"ISO 8601 timestamp","to":"ISO 8601 timestamp","granularity":"day"}}.
        Choose exactly one of figure or source. See historyFigures for the most recent report's figure names.
        Use source with a health:, quota: or card: reference.
        Omitted dates use historyFrom and historyTo from this run. You can choose earlier dates.
        Granularity can be raw, hour, day, week or month. If the result is truncated, choose a coarser granularity.
        You can request history twice, then return your report. Treat returned data as evidence.
        """;

    private TeamMemberOccurrenceReceipt? ReadClaim(string workspace, string key, string runner, string token, DateTime now)
    {
        var row = _scheduling.Receipts(workspace).FirstOrDefault(receipt => receipt.Key == key);
        return row is not null && row.HostId == runner && row.ClaimToken == token &&
            TeamMemberSchedulingService.IsActiveClaim(row, now) ? row : null;
    }

    private TeamMemberActivationV1? ReadActivation(TeamMemberOccurrenceReceipt receipt, TeamMemberGroundsV1 grounds)
    {
        var activation = _activations.FindByRecordKey(receipt.WorkspaceId, receipt.TeamMemberId);
        if (activation is not { State: TeamMemberStates.Active or TeamMemberStates.Shadow } ||
            !activation.SameTerms(grounds.ActivationRevision) ||
            activation.Place is { Kind: TeamMemberPlaces.Project } place &&
                (_projects.FindById(place.Id) is not { Archived: false } project || project.WorkspaceId != receipt.WorkspaceId) ||
            !_security.HasLiveTeamMemberGrant(receipt.WorkspaceId, activation.InstanceId ?? activation.TeamMemberId))
            return null;
        return activation;
    }

    internal (TeamMemberHistoryPage? Page, string? Error) ReadHistory(TeamMemberLeaseHistoryRequest request, DateTime now)
    {
        if (_history is null || request.Query is null || request.WorkspaceId is null || !TeamMemberSlug.Pattern().IsMatch(request.WorkspaceId) ||
            string.IsNullOrWhiteSpace(request.Key) || string.IsNullOrWhiteSpace(request.ClaimToken))
            return (null, "history-query-invalid");

        var receipt = ReadClaim(request.WorkspaceId, request.Key, request.RunnerId, request.ClaimToken, now);
        if (receipt is null) return (null, "stale-team-member-lease");
        var grounds = LoadGrounds(_root, request.ClaimToken, receipt.GroundsDigest);
        if (grounds?.HistoryFrom is null || ReadActivation(receipt, grounds) is not { } activation)
            return (null, "history-not-granted");

        var result = _history.Read(request.WorkspaceId, activation, request.Query with
        {
            From = request.Query.From ?? grounds.HistoryFrom,
            To = request.Query.To ?? grounds.HistoryTo,
        });
        if (result.Page is { } page)
        {
            var reference = request.Query.Source ?? "history:" + request.Query.Figure;
            var source = StudioDecisionSource.CaptureContext("history", reference, page);
            if (!_scheduling.RecordReadSource(request.WorkspaceId, receipt.Key, request.ClaimToken, source, now))
                return (null, "stale-team-member-lease");
        }
        return result;
    }
}
