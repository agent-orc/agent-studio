using System.Collections.Concurrent;
using AgentStudio.Diagnostics;
using AgentStudio.Integration;

namespace AgentStudio.Tasks;

/// <summary>
/// Publication blocker facts per card folder (AGT-5411). Every index pass asks
/// each accepted card for its blocker, and nearly every answer is "none". The
/// parsed pipeline logs of all accepted cards exceed the read cache of
/// <see cref="PipelineExecutionLog"/>, so the short answer is kept here and a
/// log is parsed again only after its stamp or the review subject's changed.
/// </summary>
public partial class TaskScannerService : IBoundedCacheOwner
{
    /// <summary>Estimated bytes of one entry beyond its text.</summary>
    private const long PublicationFactsEntryOverheadBytes = 256;

    private readonly ConcurrentDictionary<string, PublicationFactsEntry> _publicationFacts =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>Length is -1 while the file is absent.</summary>
    private readonly record struct SidecarStamp(long Length, DateTime WriteUtc);

    private sealed record PublicationFactsEntry(
        SidecarStamp Log, SidecarStamp Subject, RuntimePublicationBlockerFacts? Facts);

    public IEnumerable<BoundedCacheReading> BoundedCaches()
    {
        long entries = 0, bytes = 0;
        foreach (var (folder, entry) in _publicationFacts)
        {
            entries++;
            bytes += PublicationFactsEntryOverheadBytes
                + 2L * (folder.Length + (entry.Facts?.Status.Length ?? 0) + (entry.Facts?.Line?.Length ?? 0));
        }
        yield return new BoundedCacheReading(nameof(TaskScannerService), "publication-blockers", entries, bytes,
            null, null, "<job folder>/" + PipelineExecutionLog.FileName);
    }

    private ParkedBlockerStatus? ReadPublicationBlocker(PipelineExecutionLog pipeline, string folder, string lane)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        return ReadPublicationFacts(pipeline, folder, now) is { } facts
            ? MergeIntoDevelopRunner.BuildRuntimePublicationBlocker(facts, lane, now)
            : null;
    }

    private RuntimePublicationBlockerFacts? ReadPublicationFacts(
        PipelineExecutionLog pipeline, string folder, DateTime observedAt)
    {
        // Stamp before reading: a write during the read leaves an entry whose
        // stamp no longer matches, so the next pass reads the files again.
        var log = StampOf(Path.Combine(folder, PipelineExecutionLog.FileName));
        if (log.Length < 0)
        {
            _publicationFacts.TryRemove(folder, out _);
            return null;
        }
        var subject = StampOf(ReviewSubjectStore.PathFor(folder));
        if (_publicationFacts.TryGetValue(folder, out var known) && known.Log == log && known.Subject == subject)
            return known.Facts;

        var record = pipeline.Read(folder);
        var needsSubject = record is not null && MergeIntoDevelopRunner.NamesRuntimeCatalogWait(record);
        var resultSha = needsSubject ? ReviewSubjectStore.Read(folder)?.ResultSha : null;
        var subjectUnreadable = needsSubject && resultSha is null && subject.Length >= 0;
        var facts = record is null
            ? null
            : MergeIntoDevelopRunner.ReadRuntimePublicationBlockerFacts(record, resultSha);
        // A failed read is not an answer, and a stamp this recent cannot prove
        // that a later write will change it.
        if (record is not null && !subjectUnreadable && IsSettled(log) && IsSettled(subject))
            _publicationFacts[folder] = new PublicationFactsEntry(log, subject, facts);
        else
            _publicationFacts.TryRemove(folder, out _);
        return facts;

        bool IsSettled(SidecarStamp stamp) => stamp.Length < 0 || TaskFolderMemoPolicy.IsMemoizable(
            stamp.WriteUtc, observedAt, _folderMemoTimestampGranularity);

        static SidecarStamp StampOf(string path)
        {
            TaskIndexWork.Stat();
            var file = new FileInfo(path);
            return file.Exists ? new(file.Length, file.LastWriteTimeUtc) : new(-1L, default);
        }
    }

    /// <summary>Drops the facts of every folder that is no longer in the index.</summary>
    internal void RetainPublicationFacts(Func<string, bool> isIndexed)
    {
        foreach (var folder in _publicationFacts.Keys)
            if (!isIndexed(folder)) _publicationFacts.TryRemove(folder, out _);
    }
}
