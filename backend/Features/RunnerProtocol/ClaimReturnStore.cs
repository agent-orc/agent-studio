using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.RunnerProtocol;

/// <summary>What a claim took from a Ready card: its position and the single-use start inputs.</summary>
internal sealed record ClaimReturnRecord(
    string AttemptId,
    DateTime EnteredLaneAt,
    ContinuationBaseRecord? ContinuationBase,
    MechanicalRoundDelta? MechanicalDelta,
    string? FreshRunReason);

/// <summary>
/// AGT-5481: lets a run that never started an agent process give the card back
/// exactly as its claim found it. The claim saves the record before it consumes
/// the start inputs. Restoring deletes the record last, so a repeated release
/// after a crash completes the restore.
/// </summary>
internal static class ClaimReturnStore
{
    internal const string FileName = "claim-return.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <param name="folder">The card folder after the move to Progress.</param>
    /// <param name="readyCard">The card as the claim read it in Ready.</param>
    internal static void Save(string folder, TaskInfo readyCard, string attemptId)
    {
        DurableFile.WriteAllText(Path.Combine(folder, FileName), JsonSerializer.Serialize(new ClaimReturnRecord(attemptId,
            (readyCard.EnteredLaneAt == default ? readyCard.CreatedAt : readyCard.EnteredLaneAt).ToUniversalTime(),
            ContinuationBaseStore.Read(folder),
            SessionContinuationLedgerStore.PeekDelta(folder),
            SessionContinuationLedgerStore.PeekFreshReason(folder)), Json));
    }

    /// <summary>Restores the card for the attempt that returned it. False when the claim of another attempt owns the record.</summary>
    internal static bool Restore(string folder, string attemptId)
    {
        var path = Path.Combine(folder, FileName);
        if (!File.Exists(path)
            || JsonSerializer.Deserialize<ClaimReturnRecord>(File.ReadAllText(path), Json) is not { } record
            || record.AttemptId != attemptId)
            return false;
        // A base saved since the claim is newer than the one the claim consumed.
        if (record.ContinuationBase is { } savedBase && ContinuationBaseStore.Read(folder) is null
            && !ContinuationBaseStore.Save(folder, savedBase))
            throw new IOException("The continuation base of the returned card could not be restored.");
        if (record.MechanicalDelta is { } delta && SessionContinuationLedgerStore.PeekDelta(folder) is null)
            SessionContinuationLedgerStore.SaveDelta(folder, delta);
        if (record.FreshRunReason is { } reason && SessionContinuationLedgerStore.PeekFreshReason(folder) is null)
            SessionContinuationLedgerStore.SaveFreshReason(folder, reason);
        TaskJsonFile.UpdateFieldOrThrow(folder, "enteredLaneAt", record.EnteredLaneAt.ToString("o"));
        File.Delete(path);
        return true;
    }
}
