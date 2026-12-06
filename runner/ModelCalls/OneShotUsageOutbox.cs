using AgentStudio.CliHosting;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal sealed class OneShotUsageOutbox(string stateRoot, string runner, Action<string> log)
{
    private readonly CodexCallOutbox storage = new(stateRoot);
    private readonly Dictionary<string, DateTimeOffset> deferred = new(StringComparer.Ordinal);
    private int capacityBand;

    internal void Save(OneShotLedgerDelivery delivery)
    {
        using var db = storage.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        var used = ModelCallOutboxDatabase.UsedBytes(db, transaction);
        const long limit = ModelCallOutboxDatabase.VolumeLimit;
        var band = used >= limit * 9 / 10 ? 90 : used >= limit * 7 / 10 ? 70 : 0;
        if (band > capacityBand) log($"one-shot model-call outbox reached {band}% capacity");
        capacityBand = band;
        if (used >= limit) throw new IOException("The one-shot usage outbox is full.");
        if (used >= limit - ModelCallOutboxDatabase.GapReserve)
        {
            log($"one-shot model-call coverage gap job={delivery.JobId}");
            delivery = delivery with { TurnUsage = null, Responses = [] };
        }

        command.CommandText = """
            INSERT INTO pending_one_shot(runner, claim, payload, observed_ms) VALUES ($runner, $claim, $payload, $at)
            ON CONFLICT(runner, claim) DO UPDATE SET payload = excluded.payload, observed_ms = excluded.observed_ms;
            """;
        command.Parameters.AddWithValue("$runner", runner);
        command.Parameters.AddWithValue("$claim", delivery.ClaimToken);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(delivery));
        command.Parameters.AddWithValue("$at", delivery.FinishedAtMs);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    internal async Task FlushAsync(TaskServerClient client, CancellationToken ct)
    {
        if (!storage.Exists) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var claim in deferred.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray())
            deferred.Remove(claim);

        var pending = new List<(OneShotLedgerDelivery Delivery, string Payload)>();
        using (var db = storage.Open())
        using (var query = db.CreateCommand())
        {
            query.CommandText = """
                SELECT payload FROM pending_one_shot WHERE runner = $runner
                 AND claim NOT IN (SELECT value FROM json_each($deferred))
                 ORDER BY observed_ms, claim LIMIT 16;
                """;
            query.Parameters.AddWithValue("$runner", runner);
            query.Parameters.AddWithValue("$deferred", JsonSerializer.Serialize(deferred.Keys));
            using var rows = query.ExecuteReader();
            while (rows.Read())
            {
                var payload = rows.GetString(0);
                pending.Add((JsonSerializer.Deserialize<OneShotLedgerDelivery>(payload)!, payload));
            }
        }
        foreach (var (delivery, payload) in pending)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var ack = await client.DeliverOneShotUsageAsync(delivery, deadline.Token);
                if (ack.Disposition is not ("committed" or "replayed" or "quarantined"))
                    throw new InvalidDataException("Task Server returned an unknown one-shot usage acknowledgement.");
                if (ack.Disposition == "quarantined") log($"one-shot model-call usage quarantined job={delivery.JobId}");
                using var db = storage.Open();
                using var delete = db.CreateCommand();
                delete.CommandText = "DELETE FROM pending_one_shot WHERE runner = $runner AND claim = $claim AND payload = $payload;";
                delete.Parameters.AddWithValue("$runner", runner);
                delete.Parameters.AddWithValue("$claim", delivery.ClaimToken);
                delete.Parameters.AddWithValue("$payload", payload);
                delete.ExecuteNonQuery();
            }
            catch (TaskServerException ex) when (ex.StatusCode is 400 or 403 or 409 or 413)
            {
                deferred[delivery.ClaimToken] = now.AddMinutes(5);
                log($"one-shot model-call usage refused job={delivery.JobId} status={ex.StatusCode}; retained for retry");
            }
        }
    }
}
