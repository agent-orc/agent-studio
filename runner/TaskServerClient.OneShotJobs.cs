using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

public sealed partial class TaskServerClient
{
    public async Task<OneShotJobWork?> ClaimOneShotJobAsync(string runnerId, CancellationToken ct)
        => await SendJsonAsync<OneShotJobClaimRequest, OneShotJobWork>(HttpMethod.Post,
            "/api/v1/one-shot-jobs/claim", new(runnerId, RunnerInstanceId), ct,
            allowNoContentResponse: true);

    internal async Task<bool> UpdateOneShotJobCapacityAsync(OneShotJobCapacityUpdate update, CancellationToken ct)
        => await PostJsonAsync<OneShotJobCapacityUpdate, bool>("/api/v1/one-shot-jobs/capacity", update, ct);

    public async Task<bool> CompleteOneShotJobAsync(OneShotJobCompletion completion, CancellationToken ct)
        => await PostJsonAsync<OneShotJobCompletion, bool>(
            "/api/v1/one-shot-jobs/complete", completion, ct);

    internal async Task<OneShotLedgerAck> DeliverOneShotUsageAsync(OneShotLedgerDelivery delivery, CancellationToken ct)
        => await PostJsonAsync<OneShotLedgerDelivery, OneShotLedgerAck>("/api/v1/one-shot-jobs/usage", delivery, ct)
            ?? throw new InvalidDataException("Task Server returned no one-shot usage acknowledgement.");
}
