using AgentStudio.Infrastructure.Persistence;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>Task-folder evidence for fenced coding generations and a single recovery delta.</summary>
public static class SessionContinuationLedgerStore
{
    public const string LedgerFileName = "session-continuation-ledger.jsonl";
    public const string DeltaFileName = "mechanical-round-delta.json";
    public const string FreshReasonFileName = "session-continuation-fresh-reason.txt";
    /// <summary>The card's route was set to another provider than the one of its last session.</summary>
    public const string RouteProviderChangedReason = "route-provider-changed";
    private static readonly object PublicationGate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static SessionContinuationLedgerEntry WithReceiptFallback(
        SessionContinuationLedgerEntry entry, long? receiptTotalTokens)
        => entry with
        {
            // The task log receipt can span process generations. A resumed
            // generation must only use usage measured from its own worker log.
            TotalTokens = entry.TotalTokens
                ?? (entry.InputSessionId is null ? receiptTotalTokens : null),
        };

    public static SessionContinuationLedgerEntry? Latest(string folder)
        => Latest(folder, null, out _);

    internal static SessionContinuationLedgerEntry? Latest(string folder,
        Func<SessionContinuationLedgerEntry, bool>? matches, out bool found)
    {
        found = false;
        var path = Path.Combine(folder, LedgerFileName);
        if (!File.Exists(path)) return null;
        SessionContinuationLedgerEntry? latest = null;
        foreach (var line in File.ReadLines(path))
        {
            try
            {
                latest = JsonSerializer.Deserialize<SessionContinuationLedgerEntry>(line, Json)
                    ?? throw new JsonException("Session continuation row was empty.");
                if (!found && matches is not null) found = matches(latest);
            }
            catch (JsonException exception)
            {
                SilentCatch.Note(exception, "SessionContinuationLedgerStore: torn row cannot authorize resume");
                found = false;
                return null;
            }
        }
        return latest;
    }

    internal static void RecordCompletion(string folder, SessionContinuationLedgerEntry entry,
        SessionRouteOrigin? admitted, long? receiptTotalTokens)
    {
        // Only the fence owner knows whether this was a fallback. The worker supplies the session.
        var evidence = WithReceiptFallback(entry with { RouteOrigin = admitted }, receiptTotalTokens);
        Publish(folder, evidence, ParentDirectoryPolicy.MustExist);
    }

    public static void Append(string folder, SessionContinuationLedgerEntry entry)
        => Publish(folder, entry, ParentDirectoryPolicy.Create);

    private static void Publish(string folder, SessionContinuationLedgerEntry entry, ParentDirectoryPolicy parent)
    {
        var path = Path.Combine(folder, LedgerFileName);
        // A retry can follow either a refused publication or a lost acknowledgement.
        // Publish the entire row together so a partial attempt id cannot mask the retry.
        lock (PublicationGate)
        {
            Latest(folder, row => row.AttemptId == entry.AttemptId, out var recorded);
            if (recorded)
            {
                AtomicFilePublication.FlushDirectory(path);
                return;
            }
            AtomicFilePublication.Replace(path, parent, stream =>
            {
                using var writer = new StreamWriter(stream, Encoding.UTF8, leaveOpen: true);
                if (File.Exists(path))
                    foreach (var row in File.ReadLines(path)) writer.WriteLine(row);
                writer.WriteLine(JsonSerializer.Serialize(entry, Json));
            });
        }
    }

    public static void SaveDelta(string folder, MechanicalRoundDelta delta)
    {
        var path = Path.Combine(folder, DeltaFileName);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(delta, Json));
        File.Move(temp, path, overwrite: true);
    }

    public static MechanicalRoundDelta? ConsumeDelta(string folder)
    {
        var path = Path.Combine(folder, DeltaFileName);
        if (!File.Exists(path)) return null;
        var content = File.ReadAllText(path);
        MechanicalRoundDelta? delta;
        try { delta = JsonSerializer.Deserialize<MechanicalRoundDelta>(content, Json); }
        catch (JsonException exception)
        {
            SilentCatch.Note(exception, "SessionContinuationLedgerStore: invalid delta cannot authorize resume");
            delta = null;
        }
        File.Delete(path);
        return delta;
    }

    public static MechanicalRoundDelta? PeekDelta(string folder)
    {
        var path = Path.Combine(folder, DeltaFileName);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<MechanicalRoundDelta>(File.ReadAllText(path), Json); }
        catch (JsonException) { return null; }
    }

    public static void SaveFreshReason(string folder, string reason)
    {
        var path = Path.Combine(folder, FreshReasonFileName);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, reason);
        File.Move(temp, path, overwrite: true);
    }

    public static string? ConsumeFreshReason(string folder)
    {
        var path = Path.Combine(folder, FreshReasonFileName);
        if (!File.Exists(path)) return null;
        var reason = File.ReadAllText(path).Trim();
        File.Delete(path);
        return reason;
    }

    public static string? PeekFreshReason(string folder)
    {
        var path = Path.Combine(folder, FreshReasonFileName);
        return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    }
}
