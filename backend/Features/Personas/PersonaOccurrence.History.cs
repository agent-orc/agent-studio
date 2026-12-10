using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Personas;

public sealed partial class PersonaOccurrenceService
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

    internal (PersonaHistoryPage? Page, string? Error) ReadHistory(PersonaLeaseHistoryRequest request, DateTime now)
    {
        if (_history is null || request.Query is null || request.WorkspaceId is null || !PersonaSlug.Pattern().IsMatch(request.WorkspaceId) ||
            string.IsNullOrWhiteSpace(request.Key) || string.IsNullOrWhiteSpace(request.ClaimToken))
            return (null, "history-query-invalid");

        var receipt = _scheduling.Receipts(request.WorkspaceId).FirstOrDefault(row => row.Key == request.Key);
        if (receipt is not { State: PersonaOccurrenceStates.Claimed, ClaimedAtUtc: { } claimed } ||
            receipt.HostId != request.RunnerId || receipt.ClaimToken != request.ClaimToken ||
            claimed.AddMinutes(PersonaSchedulingService.Duration(receipt)) <= now)
            return (null, "stale-persona-lease");

        var activation = _activations.FindByRecordKey(request.WorkspaceId, receipt.PersonaId);
        var grounds = LoadGrounds(receipt.ClaimToken);
        if (grounds is null || grounds.HistoryFrom is null || receipt.GroundsDigest != GroundsDigest(grounds) ||
            activation is not { State: PersonaStates.Active or PersonaStates.Shadow } ||
            activation.ActivationRevision != grounds.ActivationRevision ||
            activation.Place is { Kind: PersonaPlaces.Project } place &&
                (_projects.FindById(place.Id) is not { Archived: false } project || project.WorkspaceId != request.WorkspaceId) ||
            !_security.HasLivePersonaGrant(request.WorkspaceId, activation.InstanceId ?? activation.PersonaId))
            return (null, "history-not-granted");

        return _history.Read(request.WorkspaceId, activation, request.Query with
        {
            From = request.Query.From ?? grounds.HistoryFrom,
            To = request.Query.To ?? grounds.HistoryTo,
        });
    }
}
