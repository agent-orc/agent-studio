using System.Text.Json;
using System.Threading.Channels;

namespace AgentStudio.Tasks;

/// <summary>
/// AGT-5318: durable hand-off from the lane move to the work that may run
/// after the answer: the provenance anchor (Git reads and a <c>task.json</c>
/// write) and the branch reclaim of an archive move. Each follow-up is one
/// JSON file under <c>&lt;TaskRepository&gt;/.metadata/move-follow-ups/</c>, named by
/// its sequence. <see cref="TaskMoveFollowUpWorker"/> runs the files in name
/// order and deletes each one only after it succeeded, so a restart between
/// the answer and the work loses nothing: the next start runs what is left.
/// The file is published by an atomic rename without a disk flush: it must
/// survive a process restart, and a flush on a busy host cost the move answer
/// up to 1.5 s in the AGT-5318 measurement. A host power loss can drop a
/// pending anchor, which stays best-effort as before.
/// <para>Without a task repository, or when the file cannot be written,
/// <see cref="TryEnqueue"/> returns false and the caller runs the work in the
/// request, as before.</para>
/// </summary>
public sealed class TaskMoveFollowUpQueue
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ILogger<TaskMoveFollowUpQueue> _logger;
    private readonly TimeProvider _time;
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly object _sequenceGate = new();
    private long _lastSequence;

    public TaskMoveFollowUpQueue(IConfiguration configuration, ILogger<TaskMoveFollowUpQueue> logger,
        TimeProvider? time = null)
    {
        _logger = logger;
        _time = time ?? TimeProvider.System;
        var repository = configuration["TaskRepository"];
        Directory = string.IsNullOrWhiteSpace(repository)
            ? null
            : Path.Combine(repository, ".metadata", "move-follow-ups");
    }

    /// <summary>The pending follow-ups, or null when no task repository is configured.</summary>
    public string? Directory { get; }

    internal ChannelReader<bool> Wake => _wake.Reader;

    /// <summary>
    /// Writes the follow-up durably and wakes the worker. False when it is
    /// invalid or could not be written; the caller then runs the work itself.
    /// </summary>
    public bool TryEnqueue(TaskMoveFollowUp followUp)
    {
        if (Directory is null) return false;
        if (TaskMoveFollowUpPolicy.Invalid(followUp) is { } invalid)
        {
            _logger.LogWarning("move-follow-up-refused kind={Kind} job={JobId} reason={Reason}; running it in the request",
                followUp.Kind, followUp.JobId, invalid);
            return false;
        }
        try
        {
            TaskMoveFollowUp item;
            lock (_sequenceGate)
            {
                // A restart can leave pending files ahead of the current clock.
                if (_lastSequence == 0)
                {
                    foreach (var pending in Pending())
                    {
                        var name = Path.GetFileName(pending);
                        if (name.Length > 19 && name[19] == '-'
                            && long.TryParse(name.AsSpan(0, 19), out var previous)
                            && previous <= DateTime.MaxValue.Ticks)
                            _lastSequence = Math.Max(_lastSequence, previous);
                    }
                }
                var sequence = TaskMoveFollowUpPolicy.NextSequence(_lastSequence, _time.GetUtcNow().UtcTicks);
                _lastSequence = sequence;
                item = followUp with { Sequence = sequence };
                System.IO.Directory.CreateDirectory(Directory);
                var path = PathFor(item);
                var temporary = path + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(item, Json));
                File.Move(temporary, path);
            }
            _wake.Writer.TryWrite(true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "move-follow-up-enqueue-failed kind={Kind} job={JobId}; running it in the request",
                followUp.Kind, followUp.JobId);
            return false;
        }
    }

    /// <summary>Pending follow-up files in run order.</summary>
    internal IReadOnlyList<string> Pending()
    {
        if (Directory is null || !System.IO.Directory.Exists(Directory)) return [];
        return System.IO.Directory.EnumerateFiles(Directory, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Removes temporary files an interrupted enqueue left behind.</summary>
    internal void RemoveAbandonedTemporaryFiles(TimeSpan olderThan)
    {
        if (Directory is null || !System.IO.Directory.Exists(Directory)) return;
        foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "*.json.tmp", SearchOption.TopDirectoryOnly))
        {
            try
            {
                if (_time.GetUtcNow().UtcDateTime - File.GetLastWriteTimeUtc(path) > olderThan) File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "move-follow-up-temporary-cleanup-failed file={File}", Path.GetFileName(path));
            }
        }
    }

    /// <summary>Moves a follow-up that cannot run to <c>failed/</c>, kept for diagnosis.</summary>
    internal void Park(string path, string reason)
    {
        try
        {
            var failed = Path.Combine(Path.GetDirectoryName(path)!, "failed");
            System.IO.Directory.CreateDirectory(failed);
            File.Move(path, Path.Combine(failed, Path.GetFileName(path)), overwrite: true);
            _logger.LogError("move-follow-up-parked file={File} reason={Reason}", Path.GetFileName(path), reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "move-follow-up-park-failed file={File}", Path.GetFileName(path));
        }
    }

    private string PathFor(TaskMoveFollowUp item)
        => Path.Combine(Directory!, $"{item.Sequence:D19}-{item.Id}.json");
}
