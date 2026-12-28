using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.Improvements;

internal enum ImprovementLessonStatus
{
    Saved,
    /// <summary>A rule of the lesson refused the request; <see cref="ImprovementLessonOutcome.Error"/> says why.</summary>
    Refused,
    /// <summary>The check of the card is not closed, or the card has none.</summary>
    NotClosed,
    /// <summary>The card already has another lesson and the caller may not replace it.</summary>
    Exists,
    /// <summary>The card could not be written; <see cref="ImprovementLessonOutcome.Write"/> says why.</summary>
    NotWritten,
}

internal sealed record ImprovementLessonOutcome(ImprovementLessonStatus Status, TaskImprovementLesson? Lesson = null,
    string? Error = null, TaskJsonWriteStatus Write = TaskJsonWriteStatus.Persisted);

/// <summary>
/// Stores what the team decided about a measured improvement (AGT-5598). A lesson
/// that is replaced or removed goes to the audit log before the card changes.
/// </summary>
public sealed class ImprovementLessonService(
    TaskMutationService mutations,
    TaskScannerService scanner,
    ProjectRegistry projects,
    AccessSecurityStore security,
    TimeProvider clock)
{
    internal const string ReplaceAction = "improvement.lesson.replace";
    internal const string RemoveAction = "improvement.lesson.remove";

    /// <summary>What <see cref="Save"/> would answer; <see cref="ImprovementLessonStatus.Saved"/> means that it can be stored.</summary>
    internal ImprovementLessonOutcome Check(TaskInfo card, SetImprovementLessonRequest? request, bool replace)
        => Check(card.Improvement, Decide(card, request), replace);

    /// <summary>
    /// Stores the lesson of a closed check. Without <paramref name="replace"/> another lesson stays and
    /// the same one counts as stored, so that an interrupted decision can be repeated.
    /// </summary>
    internal ImprovementLessonOutcome Save(TaskInfo card, SetImprovementLessonRequest? request, string actor, bool replace)
    {
        var decided = Decide(card, request);
        lock (TaskJsonFile.SyncRoot(card.FolderPath))
        {
            if (!TryRead(card, out var stored)) return new(ImprovementLessonStatus.NotWritten, Write: TaskJsonWriteStatus.Missing);
            var outcome = Check(stored, decided, replace);
            if (outcome.Status != ImprovementLessonStatus.Saved) return outcome;
            var previous = stored!.Lesson;
            var next = outcome.Lesson!;
            if (previous is not null && ImprovementLessonPolicy.SameDecision(previous, next)
                && (!replace || previous.FollowUpCard == next.FollowUpCard))
                return new(ImprovementLessonStatus.Saved, previous);
            next = next with { Author = actor, AtUtc = clock.GetUtcNow().UtcDateTime };
            if (previous is not null) Audit(card, ReplaceAction, actor, previous);
            return Write(card, stored with { Lesson = next });
        }
    }

    /// <summary>Removes the lesson an undone decision wrote. False when the card has another lesson by now.</summary>
    internal bool Remove(TaskInfo card, SetImprovementLessonRequest request, string actor)
    {
        if (ImprovementLessonPolicy.Decide(request).Lesson is not { } expected) return false;
        lock (TaskJsonFile.SyncRoot(card.FolderPath))
        {
            if (!TryRead(card, out var stored)) return false;
            if (stored?.Lesson is not { } current) return true;
            if (!ImprovementLessonPolicy.SameDecision(current, expected)) return false;
            Audit(card, RemoveAction, actor, current);
            return Write(card, stored with { Lesson = null }).Status == ImprovementLessonStatus.Saved;
        }
    }

    internal TaskInfo? FindCard(string? project, string key)
        => project is not null && projects.FindByIdOrDisplayName(project)?.StorageLocation is { Length: > 0 } storage
            ? scanner.FindJob(key, storage) : null;

    private static ImprovementLessonOutcome Check(TaskImprovement? improvement, ImprovementLessonDecision decided, bool replace)
    {
        if (decided.Error is { } error) return new(ImprovementLessonStatus.Refused, Error: error);
        if (improvement?.Effect is null) return new(ImprovementLessonStatus.NotClosed);
        return !replace && improvement.Lesson is { } other && !ImprovementLessonPolicy.SameDecision(other, decided.Lesson!)
            ? new(ImprovementLessonStatus.Exists, other) : new(ImprovementLessonStatus.Saved, decided.Lesson);
    }

    private ImprovementLessonDecision Decide(TaskInfo card, SetImprovementLessonRequest? request)
    {
        var decided = ImprovementLessonPolicy.Decide(request);
        if (decided.Lesson is not { } lesson) return decided;
        if (lesson.DocumentPath is { } path && projects.FindByStorageLocation(card.WatchPath)?.RepositoryPath is { Length: > 0 } repository
            && !File.Exists(Path.Combine(repository, path)))
            return new(null, $"The repository has no file '{path}'.");
        if (lesson.FollowUpCard is not { } key) return decided;
        return scanner.FindJob(key, card.WatchPath) is { } followUp
            ? new(lesson with { FollowUpCard = followUp.Key ?? followUp.Id }, null)
            : new(null, $"The project has no card '{key}'.");
    }

    /// <summary>False when the card was removed since the caller read it.</summary>
    private bool TryRead(TaskInfo card, out TaskImprovement? stored)
    {
        stored = null;
        try
        {
            stored = mutations.ReadImprovement(card);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            SilentCatch.Note(ex, "ImprovementLessonService: the card was removed before the write.");
            return false;
        }
    }

    private ImprovementLessonOutcome Write(TaskInfo card, TaskImprovement improvement)
    {
        var written = mutations.WriteImprovement(card, improvement);
        return written == TaskJsonWriteStatus.Persisted
            ? new(ImprovementLessonStatus.Saved, improvement.Lesson) : new(ImprovementLessonStatus.NotWritten, Write: written);
    }

    private void Audit(TaskInfo card, string action, string actor, TaskImprovementLesson previous)
        => security.AppendCardAudit(actor, action, card.Key ?? card.Id, new { project = card.ProjectName, previous });
}
