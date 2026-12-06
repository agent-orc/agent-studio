using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal static class ClaimedInvocationCapture
{
    internal static ModelInvocationCapture? Create(RunnerOptions options, string? grant, string cli, Action<string> log)
    {
        if (grant is null) return null;
        var outbox = new ModelInvocationOutbox(options.StateDir, Owner(options), log);
        var id = Guid.NewGuid().ToString("N");
        return new(cli, (usage, ready) => outbox.Save(id, usage, ready, item => new ClaimedModelInvocation(grant, item)));
    }

    internal static async Task PollAsync(RunnerOptions options, TaskServerClient client, Action<string> log, CancellationToken ct)
    {
        var outbox = new ModelInvocationOutbox(options.StateDir, Owner(options), log);
        var coding = new ModelInvocationOutbox(options.StateDir, $"coding:{options.RunnerId}", log);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                await FlushAsync(() => outbox.FlushAsync<ClaimedModelInvocation>(client.DeliverClaimedInvocationAsync, ct));
                if (client.CanDeliverCodexCalls && options.Role == "coding")
                    await FlushAsync(() => coding.FlushAsync<CodingModelInvocation>(client.DeliverCodingInvocationAsync, ct));
            } while (await timer.WaitForNextTickAsync(ct));

            async Task FlushAsync(Func<Task> send)
            {
                try { await send(); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is
                    (IOException or HttpRequestException or UnauthorizedAccessException or TaskServerException or
                     OperationCanceledException or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException))
                {
                    log($"Model-call delivery will retry ({ex.GetType().Name}).");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            log("Model-call delivery stopped.");
        }
    }

    private static string Owner(RunnerOptions options) => $"claimed:{options.RunnerId}";
}
