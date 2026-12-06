using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal sealed class CodexCallDelivery(string stateRoot, string runner,
    Func<string, CodexCallBatch, CancellationToken, Task<CodexCallAck>> send, Action<string> log,
    TimeProvider? clock = null, bool review = false)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly CodexCallOutbox outbox = new(stateRoot);
    private readonly Dictionary<string, DateTimeOffset> rejectedUntil = new(StringComparer.Ordinal);

    internal async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var delay = TimeSpan.FromSeconds(10);
                try
                {
                    if (await FlushAsync(ct)) delay = TimeSpan.FromMilliseconds(250);
                    failures = 0;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested
                    && (CodexSessionCapture.IsCaptureFault(ex) || ex is HttpRequestException
                        or TaskServerException or OperationCanceledException))
                {
                    delay = TimeSpan.FromSeconds(Math.Min(60, 5 * Math.Pow(2, Math.Min(failures++, 4)))
                        + Random.Shared.NextDouble() * 2);
                    log($"model-call delivery will retry ({ex.GetType().Name})");
                }
                await Task.Delay(delay, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal async Task<bool> FlushAsync(CancellationToken ct)
    {
        foreach (var (launch, reader) in outbox.OpenCaptures(runner, review))
        {
            ct.ThrowIfCancellationRequested();
            if (reader.PendingTerminal is not null || !CodexSessionCapture.WorkerAlive(reader))
                CodexSessionCapture.Drain(outbox, launch, reader, "interrupted", log, clock: time);
        }

        var now = time.GetUtcNow();
        foreach (var expired in rejectedUntil.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
            rejectedUntil.Remove(expired);
        var fastReplay = false;
        foreach (var stream in outbox.PendingStreams(runner, review).Where(id => !rejectedUntil.ContainsKey(id)).Take(16))
        {
            ct.ThrowIfCancellationRequested();
            if (outbox.Batch(stream) is not { } batch) continue;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var ack = await send(runner, batch, deadline.Token);
                outbox.Acknowledge(batch, ack);
                if (ack.Quarantined > 0)
                    log($"model-call Task Server quarantine stream={stream} count={ack.Quarantined}");
                fastReplay |= batch.Events.Count == CodexCallBatch.MaxEvents;
            }
            catch (TaskServerException ex) when (ex.StatusCode is 400 or 403 or 409 or 413)
            {
                rejectedUntil[stream] = now.AddMinutes(1);
                log($"model-call batch refused stream={stream} status={ex.StatusCode}; retained for retry");
            }
        }
        return fastReplay;
    }
}
