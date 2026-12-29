using AgentStudio.Cli;
using AgentStudio.ModelRouting;
using AgentStudio.Pipeline;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Runner;

/// <summary>
/// The selection call a local coding launch asks for one card. The launch and
/// the capacity forecast (<c>GET /api/operator/capacity</c>) build it here so
/// the forecast asks exactly the question the next pickup will ask.
/// </summary>
internal static class CodingSelectionCalls
{
    internal const string ExecutionPath = "local-coding-launch";

    internal static bool HasHardPin(TaskInfo info)
        => info.PinMode is "hard" or "strict" || info.PendingIntent?.UseCardRoute == true;

    internal static bool IsPinned(TaskInfo info)
        => HasHardPin(info) || info.ModelExplicit && !string.IsNullOrWhiteSpace(info.Model);

    internal static ModelFallbackInfo? PendingRoute(TaskInfo info)
        => IsPinned(info) ? null : info.PendingIntent?.ModelFallback;

    internal static ModelSelectionCall For(TaskInfo info, string project, int occupiedSlots,
        DateTime nowUtc, ModelQualificationService? qualification, bool preview = false)
    {
        var pinned = IsPinned(info);
        var pending = PendingRoute(info);
        var continuation = ContinuationFor(info);
        var prompt = new Lazy<string>(() => ProjectRunner.ReadPromptText(Path.Combine(info.FolderPath, "prompt.md")));
        var decision = pending is null && continuation is null && !pinned
            ? qualification?.ForStart(info, prompt.Value) : null;
        var (cli, model, thinking) = ProjectRunner.RequestedRoute(info.CliType,
            decision?.SelectedModel ?? info.Model, decision?.SelectedThinkingLevel ?? info.ThinkingLevel, pending);
        if (qualification is not null && (pinned || pending is not null || continuation is not null))
        {
            var source = pinned ? "task-override" : pending is not null ? "pending-switch" : "continuation";
            decision = ModelQualificationDecision.Retained(info, source,
                continuation?.SessionCli ?? CliTypes.Normalize(cli), continuation?.SessionModel ?? model,
                continuation?.SessionThinkingLevel ?? thinking);
        }
        var pins = new SelectionPins(cli, model, thinking,
            HasHardPin(info) ? SelectionPinMode.Hard : SelectionPinMode.Preference);
        if (!pinned && pending is null && continuation is null && info.PreferenceExpiresAt > nowUtc)
            pins = pins with
            {
                Model = info.PreferenceModel ?? pins.Model,
                ThinkingLevel = info.PreferenceThinkingLevel ?? pins.ThinkingLevel,
            };
        return new ModelSelectionCall(
            new SelectionRequest
            {
                Consumer = SelectionConsumers.Coding,
                WorkClass = TaskModes.IsConcept(info.Mode) ? SelectionWorkClasses.Concept : SelectionWorkClasses.Coding,
                PipelineType = PipelineTypes.Resolve(info),
                TaskMode = info.Mode,
                Project = project,
                TaskKey = CardKey(info),
                Pins = pins,
                IsExplicitPin = pinned || pending is not null,
                Continuation = continuation,
                TaskType = info.TaskType,
            },
            ExecutionPath,
            occupiedSlots,
            CorrectnessFloor: qualification is null ? null : () => qualification.CorrectnessFloor(info, prompt.Value),
            Preview: preview)
        {
            Qualification = decision,
        };
    }

    internal static SelectionContinuation? ContinuationFor(TaskInfo info)
    {
        if (IsPinned(info) || info.PendingIntent?.ModelFallback is not null
            || SessionContinuationLedgerStore.PeekFreshReason(info.FolderPath) is not null)
            return null;
        return LastSessionRoute(info);
    }

    /// <summary>The route of the card's last session, whether or not its next run may continue it.</summary>
    internal static SelectionContinuation? LastSessionRoute(TaskInfo info)
    {
        var session = SessionContinuationLedgerStore.Latest(info.FolderPath);
        if (session is { CapturedSessionId.Length: > 0, Model.Length: > 0 })
            return new(session.Provider, session.Model, session.ThinkingLevel);
        if (string.IsNullOrWhiteSpace(info.SessionName)) return null;
        var localSession = TaskSessionLog.ReadSessionEventsInFolder(info.FolderPath).LastOrDefault(entry =>
            entry.CapturedSessionId == info.SessionName && !string.IsNullOrWhiteSpace(entry.Cli)
            && !string.IsNullOrWhiteSpace(entry.Model));
        return localSession is not null
            ? new(localSession.Cli, localSession.Model, localSession.ThinkingLevel)
            : new(info.CliType, info.Model, info.ThinkingLevel);
    }

    internal static string CardKey(TaskInfo info)
        => info.Key ?? (string.IsNullOrEmpty(info.TaskKey) ? info.Id : info.TaskKey);
}
