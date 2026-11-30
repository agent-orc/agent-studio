using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Retains result push receipts independently of the lifetime of a coding slot.</summary>
internal sealed class MonolithResultPushOutbox(RunnerOptions options, TaskServerClient client, Action<string> log)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _directory = Path.Combine(options.StateDir, "result-push-outbox");

    internal async Task RecordAsync(RunLeaseInfoDto lease, ResultPushReceipt receipt)
    {
        if (lease.AttemptId is null) return;
        var identity = WireDigest.Hash(
            $"{receipt.AttemptId}\n{receipt.Repository}\n{receipt.Remote}\n{receipt.Ref}\n{receipt.LocalSha}\n{receipt.Refusal is null}");
        var request = new LogIngestRequest(
            lease.TaskKey, [], lease.RunnerId, lease.LeaseId, lease.FencingToken,
            lease.AttemptId, lease.FencingToken, lease.AuthorityEpoch, $"result-push:{identity}", receipt);
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, $"{Guid.NewGuid():N}.json");
        DurableRunOutbox.WriteAtomic(path, JsonSerializer.Serialize(request, Json));
        await SendAsync(path, request, CancellationToken.None);
    }

    internal async Task ReplayAsync(CancellationToken ct)
    {
        if (client.UsesDurableTaskServer || !Directory.Exists(_directory)) return;
        foreach (var path in Directory.EnumerateFiles(_directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var request = JsonSerializer.Deserialize<LogIngestRequest>(File.ReadAllText(path), Json);
                if (request?.ResultPush is not null && request.RunnerId == options.RunnerId)
                    await SendAsync(path, request, ct);
            }
            catch (FileNotFoundException)
            {
                // The initial sender may have acknowledged this receipt.
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log($"result-push-receipt-replay-deferred file={Path.GetFileName(path)} error={ex.Message}");
                if (RemoteRunnerDaemon.IsTransientServerFault(ex))
                    break;
            }
        }
    }

    private async Task SendAsync(string path, LogIngestRequest request, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var response = await client.IngestLogsAsync(request, timeout.Token);
        // Older monoliths may return 200 with "no lines" for this request.
        if (response?.Message != "result push receipt")
            throw new InvalidDataException("The server did not acknowledge the result push receipt.");
        File.Delete(path);
    }
}
