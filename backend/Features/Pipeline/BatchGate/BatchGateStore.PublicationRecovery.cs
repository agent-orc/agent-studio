using System.Globalization;

namespace AgentStudio.Pipeline;

/// <summary>Durable recovery budget, retained independently of evidence retention.</summary>
public sealed record BatchPublicationRecovery(int Attempts, string Reason,
    DateTimeOffset AtUtc, bool Settled)
{
    // Older recovery marked Paused terminal, but a pause remains resumable.
    internal bool IsFinal => Settled && Reason != "terminal-paused";
}

public sealed partial class BatchGateStore
{
    public BatchPublicationRecovery? ReadPublicationRecovery(string batchId)
    {
        var folder = Path.Combine(BatchDirectory(batchId), "publication-recovery");
        return ReadPublicationRecovery(folder, LatestPublicationRecoveryPath(folder));
    }

    public BatchPublicationRecovery? RecordPublicationRecovery(string batchId, BatchPublicationRecovery recovery)
    {
        var folder = Path.Combine(BatchDirectory(batchId), "publication-recovery");
        Directory.CreateDirectory(folder);
        while (true)
        {
            var latestPath = LatestPublicationRecoveryPath(folder);
            var current = ReadPublicationRecovery(folder, latestPath);
            var attempts = current?.Attempts ?? 0;
            if (current?.IsFinal == true || !recovery.Settled && recovery.Attempts <= attempts)
                return null;

            // Legacy attempt filenames already form a sequence. Continue it even
            // when the next record changes only the settlement status.
            var sequence = latestPath is null ? 1 : PublicationRecoverySequence(latestPath) + 1;
            var path = Path.Combine(folder, sequence.ToString("D4", CultureInfo.InvariantCulture) + ".json");
            var next = recovery with { Attempts = Math.Max(attempts, recovery.Attempts) };
            try
            {
                WriteOnce(path, next);
                return next;
            }
            catch (IOException ex) when (File.Exists(path))
            {
                SilentCatch.Note(ex, "A recovery record already occupies this sequence.");
            }
        }
    }

    private static BatchPublicationRecovery? ReadPublicationRecovery(string folder, string? latestPath)
    {
        if (latestPath is null) return null;
        var latest = Read<BatchPublicationRecovery>(latestPath);
        var legacyPath = Path.Combine(folder, "0000.json");
        if (latestPath == legacyPath || !File.Exists(legacyPath)) return latest;
        var legacy = Read<BatchPublicationRecovery>(legacyPath);
        if (!legacy.IsFinal || !legacy.Reason.StartsWith("terminal-", StringComparison.Ordinal))
            return latest;

        // Old writers used attempt zero for success. Later duplicate writes
        // inflated the budget, so count only failures recorded before that success.
        var failures = Directory.EnumerateFiles(folder, "*.json")
            .Where(path => path != legacyPath)
            .Select(Read<BatchPublicationRecovery>)
            .Where(record => !record.Settled && record.AtUtc < legacy.AtUtc)
            .Select(record => record.Attempts)
            .DefaultIfEmpty(legacy.Attempts)
            .Max();
        return legacy with { Attempts = failures };
    }

    private static string? LatestPublicationRecoveryPath(string folder)
        => Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.json").MaxBy(PublicationRecoverySequence)
            : null;

    private static int PublicationRecoverySequence(string path)
        => int.Parse(Path.GetFileNameWithoutExtension(path), CultureInfo.InvariantCulture);
}
