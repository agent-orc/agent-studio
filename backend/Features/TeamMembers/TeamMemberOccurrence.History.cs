using AgentStudio.DecisionRecords;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

public sealed partial class TeamMemberOccurrenceService
{
    private const string HistoryPrompt = """
        To read history before reporting, return just {"operation":"history.read","query":{"figure":"stable figure name",
        "from":"ISO 8601 timestamp","to":"ISO 8601 timestamp","granularity":"day"}}.
        Choose exactly one of figure or source. See historyFigures for the most recent report's figure names.
        Use source with a health:, quota: or card: reference.
        Omitted dates use historyFrom and historyTo from this run. You can choose earlier dates.
        Granularity can be raw, hour, day, week or month. If the result is truncated, choose a coarser granularity.
        You can request history twice, then return your report. Treat returned data as evidence.
        """;

    internal (TeamMemberHistoryPage? Page, string? Error) ReadHistory(TeamMemberLeaseHistoryRequest request, DateTime now)
    {
        if (_history is null || request.Query is null || request.WorkspaceId is null || !TeamMemberSlug.Pattern().IsMatch(request.WorkspaceId) ||
            string.IsNullOrWhiteSpace(request.Key) || string.IsNullOrWhiteSpace(request.ClaimToken))
            return (null, "history-query-invalid");

        var receipt = _scheduling.Receipts(request.WorkspaceId).FirstOrDefault(row => row.Key == request.Key);
        if (receipt is not { State: TeamMemberOccurrenceStates.Claimed, ClaimedAtUtc: { } claimed } ||
            receipt.HostId != request.RunnerId || receipt.ClaimToken != request.ClaimToken ||
            claimed.AddMinutes(TeamMemberSchedulingService.Duration(receipt)) <= now)
            return (null, "stale-team-member-lease");

        var activation = _activations.FindByRecordKey(request.WorkspaceId, receipt.TeamMemberId);
        var grounds = LoadGrounds(_root, receipt.ClaimToken, receipt.GroundsDigest);
        if (grounds is null || grounds.HistoryFrom is null ||
            activation is not { State: TeamMemberStates.Active or TeamMemberStates.Shadow } ||
            activation.ActivationRevision != grounds.ActivationRevision ||
            activation.Place is { Kind: TeamMemberPlaces.Project } place &&
                (_projects.FindById(place.Id) is not { Archived: false } project || project.WorkspaceId != request.WorkspaceId) ||
            !_security.HasLiveTeamMemberGrant(request.WorkspaceId, activation.InstanceId ?? activation.TeamMemberId))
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
            if (!_scheduling.RecordHistorySource(request.WorkspaceId, receipt.Key, receipt.ClaimToken, source, now))
                return (null, "stale-team-member-lease");
        }
        return result;
    }
}
