using System.Net;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

public sealed partial class TaskServerClient
{
    public async Task<PersonaLeaseWire?> ClaimPersonaAsync(string runnerId, CancellationToken ct)
    {
        var path = "/api/runner/personas/claim";
        var url = _useV1 ? _options?.PostMergeStateUrl is { } studio ? studio + path : null : path;
        if (url is null) return null;
        try
        {
            return await SendJsonAsync<object, PersonaLeaseWire>(HttpMethod.Post, url,
                new { runnerId, instanceId = RunnerInstanceId, fleetDiagnosisSupported = true,
                    routedProviderSupported = true, slotAvailable = true, historySupported = true },
                ct, allowEmptyResponse: true);
        }
        catch (TaskServerException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    internal async Task<string> ReadPersonaHistoryAsync(PersonaLeaseHistoryRequest request, CancellationToken ct)
    {
        var path = "/api/runner/personas/history";
        var url = _useV1 ? _options?.PostMergeStateUrl is { } studio ? studio + path : null : path;
        if (url is null) throw new InvalidOperationException("Persona history needs a Studio API route.");
        try
        {
            var page = await PostJsonAsync<PersonaLeaseHistoryRequest, JsonElement>(url, request, ct);
            return page.GetRawText();
        }
        catch (TaskServerException ex) when (ex.StatusCode is 400 or 404)
        {
            return JsonSerializer.Serialize(new { error = ex.StatusCode == 400
                ? "history-query-invalid" : "history-source-unavailable" });
        }
    }

    public async Task<bool> CompletePersonaAsync(PersonaLeaseCompletionWire completion, CancellationToken ct)
    {
        var path = "/api/runner/personas/complete";
        var url = _useV1 ? _options?.PostMergeStateUrl is { } studio ? studio + path : null : path;
        if (url is null) return false;
        try
        {
            _ = await PostJsonAsync<PersonaLeaseCompletionWire, object>(url,
                completion, ct);
            return true;
        }
        catch (TaskServerException ex) when (ex.StatusCode is 409 or 422)
        {
            return false;
        }
    }
}
