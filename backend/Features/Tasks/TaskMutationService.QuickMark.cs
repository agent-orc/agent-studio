using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>AGT-5565: what setting or removing the quick mark did; the endpoint maps it to the HTTP answer.</summary>
internal enum QuickMarkStatus { Done, Unchanged, NotFound, Busy, Delivered, WriteFailed }

internal sealed record QuickMarkOutcome(QuickMarkStatus Status, TaskInfo? Card = null,
    TaskJsonWriteStatus Write = TaskJsonWriteStatus.Persisted, string? Message = null, QuickMark? Mark = null);

public partial class TaskMutationService
{
    /// <summary>
    /// AGT-5565: marks a card as a quick change for <paramref name="target"/>,
    /// or removes the mark (null). Runs under the card's lane mutex and
    /// admission mark like the exclusive mark, so no run is admitted or moved
    /// in between. After the coding run has delivered the mark is fixed,
    /// because the quick commit is made from that delivery. Only the mark of a
    /// change that still waits for a place can be removed later (AGT-5568):
    /// <paramref name="cancelWaiting"/> ends that change first.
    /// </summary>
    internal QuickMarkOutcome SetQuickMark(string jobId, string? watchPath, string? target, string actor,
        Func<TaskInfo, bool> runDelivered, Func<TaskInfo, bool> cancelWaiting)
    {
        var found = _scanner.FindJob(jobId, watchPath);
        if (found is null) return new(QuickMarkStatus.NotFound);
        using var lane = _laneMutex.Acquire(found.WatchPath);
        lock (TaskJsonFile.SyncRoot(found.FolderPath))
        {
            using var admission = LeaseEndpoints.TryEnterCardAdmission(found, "quick mark", out var admittedBy);
            if (admission is null)
                return new(QuickMarkStatus.Busy, Message: $"Run admission of this card is in progress ({admittedBy}). Retry the change.");
            var info = _scanner.FindJob(jobId, watchPath);
            if (info is null) return new(QuickMarkStatus.NotFound);
            if ((HasDelivery(info) || runDelivered(info)) && !(target is null && cancelWaiting(info)))
                return new(QuickMarkStatus.Delivered, info,
                    Message: "The coding run of this card has delivered; the quick mark cannot change any more.");
            if (info.Quick?.Target == target) return new(QuickMarkStatus.Unchanged, info, Mark: info.Quick);
            var mark = target is null ? null : new QuickMark { Target = target, At = DateTime.UtcNow, By = actor };
            var written = WriteQuickMark(info, mark, actor);
            return written == TaskJsonWriteStatus.Persisted
                ? new(QuickMarkStatus.Done, info, Mark: mark) : new(QuickMarkStatus.WriteFailed, info, written);
        }
    }

    /// <summary>A later round moves the recorded delivery aside, so the earlier one still counts.</summary>
    private static bool HasDelivery(TaskInfo card)
    {
        var subject = AgentStudio.Review.ReviewSubjectStore.PathFor(card.FolderPath);
        return card.State is TaskStates.AutoReview or TaskStates.HumanReview or TaskStates.Completed or TaskStates.Archive
            || File.Exists(subject) || File.Exists(subject + ".invalidated");
    }

    private TaskJsonWriteStatus WriteQuickMark(TaskInfo info, QuickMark? mark, string actor)
    {
        var status = mark is null
            ? TaskJsonFile.ClearField(info.FolderPath, QuickMark.FieldName, _logger, _keyFileWriter)
            : TaskJsonFile.UpdateFieldWithStatus(info.FolderPath, QuickMark.FieldName, mark, _logger, _keyFileWriter);
        if (status != TaskJsonWriteStatus.Persisted)
        {
            InvalidateUnconfirmedWrite(info, status);
            return status;
        }
        _timeline?.Append(
            info.FolderPath,
            TimelineEventKinds.QuickMarkChanged,
            actor,
            summary: mark is null
                ? "No longer a quick change: the card goes the normal way only"
                : $"Marked as a quick change for {(mark.Target == QuickMarkTargets.Master ? "Master" : "Beta")}",
            details: new()
            {
                ["target"] = mark?.Target ?? "",
                ["previousTarget"] = info.Quick?.Target ?? "",
                ["lane"] = info.State,
            });
        _logger.LogInformation("quick-mark job={JobId} target={Target} lane={Lane} actor={Actor}",
            info.Id, mark?.Target, info.State, actor);
        Updated(info);
        return status;
    }
}
