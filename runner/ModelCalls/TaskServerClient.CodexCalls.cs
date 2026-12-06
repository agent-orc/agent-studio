using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

public sealed partial class TaskServerClient
{
    internal bool CanDeliverCodexCalls => _useV1 && _usesServiceCredential;

    internal async Task<CodexCallAck> SendCodexCallBatchAsync(string runner, CodexCallBatch batch, CancellationToken ct)
        => await PostJsonAsync<CodexCallBatch, CodexCallAck>(
            batch.Launch.ReviewStepId is null
                ? $"/api/v1/runners/{Uri.EscapeDataString(runner)}/model-calls/codex"
                : $"/api/v1/runners/{Uri.EscapeDataString(runner)}/model-calls/review-codex", batch, ct)
            ?? throw new IOException("The Task Server returned an empty Codex batch acknowledgement.");
}
