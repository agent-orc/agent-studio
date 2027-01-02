using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

public sealed partial class TaskServerClient
{
    public async Task<TeamMemberLeaseWire?> ClaimTeamMemberAsync(string runnerId, CancellationToken ct)
    {
        var path = "/api/runner/team-members/claim";
        var url = _useV1 ? _options?.PostMergeStateUrl is { } studio ? studio + path : null : path;
        if (url is null) return null;
        try
        {
            return await SendJsonAsync<object, TeamMemberLeaseWire>(HttpMethod.Post, url,
                new { runnerId, instanceId = RunnerInstanceId, fleetDiagnosisSupported = true,
                    routedProviderSupported = true, slotAvailable = true, historySupported = true, toolUseReadSupported = true, designWalkSupported = true, cardPlanningSupported = true },
                ct, allowEmptyResponse: true);
        }
        catch (TaskServerException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    internal Task<string> ReadTeamMemberHistoryAsync(TeamMemberLeaseHistoryRequest request, CancellationToken ct)
        => ReadEvidenceAsync("/api/runner/team-members/history", "history", request, ct);

    internal Task<string> ReadTeamMemberToolUseAsync(TeamMemberLeaseToolUseRequest request, CancellationToken ct)
        => ReadEvidenceAsync("/api/runner/team-members/tool-use", "tool-use", request, ct);

    private async Task<string> ReadEvidenceAsync<T>(string path, string kind, T request, CancellationToken ct)
    {
        var url = _useV1 ? _options?.PostMergeStateUrl is { } studio ? studio + path : null : path;
        if (url is null) throw new InvalidOperationException("Team member evidence needs a Studio API route.");
        try
        {
            var page = await PostJsonAsync<T, JsonElement>(url, request, ct);
            return page.GetRawText();
        }
        catch (TaskServerException ex) when (ex.StatusCode is 400 or 404)
        {
            return JsonSerializer.Serialize(new { error = ex.StatusCode == 400
                ? kind + "-query-invalid" : kind + "-source-unavailable" });
        }
    }

    /// <summary>Returns null when the server accepts the completion, otherwise its refusal.</summary>
    internal async Task<TeamMemberLeaseRefusal?> CompleteTeamMemberAsync(TeamMemberLeaseCompletionWire completion,
        CancellationToken ct)
    {
        var path = "/api/runner/team-members/complete";
        var url = _useV1 ? _options?.PostMergeStateUrl is { } studio ? studio + path : null : path;
        if (url is null) return new(false, "team-member-route-unavailable");
        using var response = await _http.PostAsJsonAsync(url, completion, Json, ct);
        if (response.IsSuccessStatusCode) return null;
        var text = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
            return TryReadError<TeamMemberLeaseRefusal>(text) ?? new(false, null);
        throw new TaskServerException((int)response.StatusCode,
            $"POST {url} -> {(int)response.StatusCode}: {Trim(text)}", TryReadApiErrorCode(text));
    }
}
