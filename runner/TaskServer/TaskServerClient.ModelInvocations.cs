using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

public sealed partial class TaskServerClient
{
    internal Task<OneShotLedgerAck> DeliverCodingInvocationAsync(CodingModelInvocation invocation, CancellationToken ct)
        => DeliverInvocationAsync($"/api/v1/runners/{Uri.EscapeDataString(_options!.RunnerId)}/model-calls/invocations",
            invocation, ct);

    internal Task<OneShotLedgerAck> DeliverClaimedInvocationAsync(ClaimedModelInvocation invocation, CancellationToken ct)
    {
        const string path = "/api/runner/model-calls/invocations";
        var url = _useV1 && _options?.PostMergeStateUrl is { } studio ? studio + path : path;
        return DeliverInvocationAsync(url, invocation, ct);
    }

    private async Task<OneShotLedgerAck> DeliverInvocationAsync<T>(string url, T invocation, CancellationToken ct)
    {
        try
        {
            return await PostJsonAsync<T, OneShotLedgerAck>(url, invocation, ct)
                ?? throw new InvalidDataException("Missing model-call acknowledgement.");
        }
        catch (TaskServerException ex) when (ex.StatusCode is >= 400 and < 500)
        {
            throw new ModelInvocationDeliveryRejected(ex.StatusCode);
        }
    }
}
