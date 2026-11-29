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
        var path = LatestPublicationRecoveryPath(folder);
        return path is null ? null : Read<BatchPublicationRecovery>(path);
    }

    public BatchPublicationRecovery? RecordPublicationRecovery(string batchId, BatchPublicationRecovery recovery)
    {
        var folder = Path.Combine(BatchDirectory(batchId), "publication-recovery");
        Directory.CreateDirectory(folder);
        while (true)
        {
            var latestPath = LatestPublicationRecoveryPath(folder);
            var current = latestPath is null ? null : Read<BatchPublicationRecovery>(latestPath);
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

    private static string? LatestPublicationRecoveryPath(string folder)
        => Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.json").MaxBy(PublicationRecoverySequence)
            : null;

    private static int PublicationRecoverySequence(string path)
        => int.Parse(Path.GetFileNameWithoutExtension(path), CultureInfo.InvariantCulture);
}
