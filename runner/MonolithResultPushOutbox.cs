using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Retains result push receipts independently of the lifetime of a coding slot.</summary>
internal sealed class MonolithResultPushOutbox(RunnerOptions options, TaskServerClient client, Action<string> log)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string RecoveryFilePrefix = "pending-result-push-";
    private readonly string _directory = Path.Combine(options.StateDir, "result-push-outbox");
    private readonly string _fallbackDirectory = Path.Combine(options.WorkDir, "result-push-outbox");

    internal async Task RecordAsync(RunLeaseInfoDto lease, ResultPushReceipt receipt)
    {
        if (lease.AttemptId is null) return;
        var identity = WireDigest.Hash(
            $"{receipt.AttemptId}\n{receipt.Repository}\n{receipt.Remote}\n{receipt.Ref}\n{receipt.LocalSha}\n{receipt.Refusal is null}");
        var request = new LogIngestRequest(
            lease.TaskKey, [], lease.RunnerId, lease.LeaseId, lease.FencingToken,
            lease.AttemptId, lease.FencingToken, lease.AuthorityEpoch, $"result-push:{identity}", receipt);
        var name = $"{Guid.NewGuid():N}.json";
        var payload = JsonSerializer.Serialize(request, Json);
        string path;
        try
        {
            path = Persist(_directory, name, payload);
        }
        catch (Exception ex) when (receipt.Refusal is not null && ex is (IOException or UnauthorizedAccessException))
        {
            log($"result-push-outbox-write-failed attempt={receipt.AttemptId} error={ex.Message}");
            try
            {
                path = Persist(_fallbackDirectory, name, payload);
            }
            catch (Exception fallback) when (fallback is IOException or UnauthorizedAccessException)
            {
                await RecordWithRecoveryAsync(request, name, payload, new AggregateException(ex, fallback));
                return;
            }
        }

        await SendAsync(request, CancellationToken.None);
        File.Delete(path);
    }

    internal async Task ReplayAsync(CancellationToken ct)
    {
        if (client.UsesDurableTaskServer) return;
        await ReplayDirectoryAsync(options.StateDir, RecoveryFilePrefix + "*.json", ct);
        foreach (var directory in new[] { _directory, _fallbackDirectory }.Distinct())
            await ReplayDirectoryAsync(directory, "*.json", ct);
    }

    private async Task RecordWithRecoveryAsync(
        LogIngestRequest request, string name, string payload, Exception outboxFailure)
    {
        var receipt = request.ResultPush!;
        // The existing slot state root can still accept a file if creation of
        // both outbox directories failed. Keep this spool independent of slot
        // cleanup so a restart can report the original fenced evidence.
        var path = Path.Combine(options.StateDir, RecoveryFilePrefix + name);
        while (true)
        {
            Exception? writeFailure = null;
            try
            {
                DurableRunOutbox.WriteAtomic(path, payload);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                writeFailure = ex;
            }

            try
            {
                await SendAsync(request, CancellationToken.None);
            }
            catch (Exception report)
            {
                if (writeFailure is null)
                    throw new ResultPushReceiptPersistenceException(receipt, new AggregateException(outboxFailure, report));

                // Nothing can replay this receipt yet. Keep the live callback
                // and its lease heartbeat in place, without retrying the push.
                log($"result-push-receipt-recovery-deferred attempt={receipt.AttemptId} ref={receipt.Ref} " +
                    $"writeError={writeFailure.Message} reportError={report.Message}");
                await Task.Delay(TimeSpan.FromSeconds(5));
                continue;
            }

            if (writeFailure is null) File.Delete(path);
            return;
        }
    }

    private async Task ReplayDirectoryAsync(string directory, string pattern, CancellationToken ct)
    {
        string[] paths;
        try
        {
            paths = Directory.GetFiles(directory, pattern);
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"result-push-outbox-read-failed directory={directory} error={ex.Message}");
            return;
        }

        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var request = JsonSerializer.Deserialize<LogIngestRequest>(File.ReadAllText(path), Json);
                if (request?.ResultPush is not null && request.RunnerId == options.RunnerId)
                {
                    await SendAsync(request, ct);
                    File.Delete(path);
                }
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

    private static string Persist(string directory, string name, string payload)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        DurableRunOutbox.WriteAtomic(path, payload);
        return path;
    }

    private async Task SendAsync(LogIngestRequest request, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var response = await client.IngestLogsAsync(request, timeout.Token);
        // Older monoliths may return 200 with "no lines" for this request.
        if (response?.Message != "result push receipt")
            throw new InvalidDataException("The server did not acknowledge the result push receipt.");
    }
}

internal sealed class ResultPushReceiptPersistenceException(ResultPushReceipt receipt, Exception inner)
    : IOException($"Could not queue or acknowledge the result push receipt for {receipt.AttemptId} at {receipt.Ref}.", inner)
{
    internal ResultPushReceipt Receipt { get; } = receipt;
}
