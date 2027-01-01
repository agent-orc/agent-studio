using AgentStudio.Cli;
using AgentStudio.Pipeline;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Runner;

/// <summary>Determines router inputs and the run detail from evidence collected by the coding host.</summary>
internal static class CodingRoutePolicy
{
    private static string CardKey(TaskInfo info)
        => info.Key ?? (string.IsNullOrEmpty(info.TaskKey) ? info.Id : info.TaskKey);

    internal static bool HasHardPin(TaskInfo info)
        => info.PinMode is "hard" or "strict" || info.PendingIntent?.UseCardRoute == true;

    internal static bool IsPinned(TaskInfo info)
        => HasHardPin(info) || info.ModelExplicit && !string.IsNullOrWhiteSpace(info.Model);

    internal static ModelFallbackInfo? PendingFallback(TaskInfo info)
        => IsPinned(info) ? null : info.PendingIntent?.ModelFallback;

    internal static bool HasActivePreference(TaskInfo info, DateTime nowUtc, bool awaitingSession)
        => !awaitingSession && !IsPinned(info) && PendingFallback(info) is null
            && info.PreferenceExpiresAt > nowUtc
            && (info.PreferenceModel is not null || info.PreferenceThinkingLevel is not null);

    internal static (string? Cli, string? Model, string? Thinking) RequestedRoute(
        string? cli, string? model, string? thinking, ModelFallbackInfo? pending)
        => (pending?.CliType ?? cli, pending?.To ?? model, pending?.ThinkingLevel ?? thinking);

    internal static SelectionRequest Request(TaskInfo info, string project, DateTime nowUtc,
        SelectionContinuation? lastSession, bool awaitingSession, bool startFresh, bool isFallback = false)
    {
        var pending = PendingFallback(info);
        var (cli, model, thinking) = RequestedRoute(info.CliType, info.Model, info.ThinkingLevel, pending);
        var hardPin = HasHardPin(info);
        var preference = HasActivePreference(info, nowUtc, awaitingSession);
        return new SelectionRequest
        {
            Consumer = SelectionConsumers.Coding,
            WorkClass = TaskModes.IsConcept(info.Mode) ? SelectionWorkClasses.Concept : SelectionWorkClasses.Coding,
            PipelineType = PipelineTypes.Resolve(info),
            TaskMode = info.Mode,
            Project = project,
            TaskKey = CardKey(info),
            Pins = new SelectionPins(
                cli,
                preference ? info.PreferenceModel ?? model : model,
                preference ? info.PreferenceThinkingLevel ?? thinking : thinking,
                hardPin ? SelectionPinMode.Hard : SelectionPinMode.Preference),
            IsExplicitPin = info.ModelExplicit || (awaitingSession && info.PinMode != "auto") || pending is not null,
            Continuation = Continuation(info, lastSession, awaitingSession, startFresh, isFallback),
            TaskType = info.TaskType,
        };
    }

    internal static SelectionContinuation? Continuation(TaskInfo card, SelectionContinuation? lastSession,
        bool awaitingSession, bool startFresh, bool isFallback = false)
        => HasHardPin(card) || card.PendingIntent?.ModelFallback is not null || awaitingSession || startFresh || isFallback
            ? null : lastSession;

    internal static bool CapturedOnRoute(TaskInfo card, DateTime at, string? id,
        string? cli, string? model, string? thinking) =>
        card.NextRoundRouteSetAt is { } chosenAt && at >= chosenAt
        && !string.IsNullOrWhiteSpace(id) && CliTypes.IsValid(cli)
        && !string.IsNullOrWhiteSpace(model) && MatchesCard(card, cli, model, thinking);

    internal static bool MatchesCard(TaskInfo card, string? cli, string? model, string? thinking) =>
        CliTypes.Normalize(cli) == CliTypes.Normalize(card.CliType)
        && (string.IsNullOrWhiteSpace(card.Model) || model == card.Model)
        && (string.IsNullOrWhiteSpace(card.ThinkingLevel) || thinking == card.ThinkingLevel);

    internal static SessionRouteOrigin Origin(TaskInfo card, QuotaAdmissionPlan? plan)
        => new(new SelectionRoute(CliTypes.Normalize(card.CliType), card.Model, card.ThinkingLevel),
            plan?.IsFallback == true || PendingFallback(card) is not null);

    internal const string CardRouteAvailable = "card-route-available";
    private const string CardRouteReturn = "Started a fresh session because the card route is available again.";

    private const string Quota = "The previous provider reached its quota.";
    private const string Capacity = "The previous model was at capacity.";
    private const string Refusal = "The provider refused the previous model.";
    private const string Continued = "Used the previous session route.";

    internal static bool IsCardRouteReturn(string? detail) =>
        detail?.EndsWith(". " + CardRouteReturn, StringComparison.Ordinal) == true;

    internal static bool TemporaryFallback(TaskInfo card, SelectionContinuation session,
        SessionEvent? started, IReadOnlyList<SessionEvent> events, string? fallbackReason = null)
    {
        if (MatchesCard(card, session.SessionCli, session.SessionModel, session.SessionThinkingLevel))
            return false;
        if (FallbackNote(fallbackReason) is not null) return true;
        if (started is null) return false;
        // Existing events store the switch in the route detail. A later round can have
        // resumed that very session while the card was still blocked.
        var prefix = RouteLabel(session.SessionCli, session.SessionModel, started.ThinkingLevel);
        var detail = started.RouteChange;
        if (detail == prefix + Continued && !string.IsNullOrWhiteSpace(started.CapturedSessionId)
            && started.InputSessionId == started.CapturedSessionId)
            detail = events.TakeWhile(row => !ReferenceEquals(row, started)).LastOrDefault(row =>
                row.CapturedSessionId == started.CapturedSessionId && row.RouteChange != prefix + Continued)?.RouteChange;
        if (detail is null || !detail.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var reason = detail[prefix.Length..];
        return reason is Quota or Capacity or Refusal or "short-step-reserve" or "provider-unavailable"
            || reason.StartsWith("model-capacity-", StringComparison.Ordinal)
            || reason.StartsWith("provider-unauthorized-", StringComparison.Ordinal)
            || reason.Contains(" is at capacity on this host; switched to ", StringComparison.Ordinal)
            || reason.Contains(" is unauthorized on this host; switched to ", StringComparison.Ordinal);
    }

    private static string RouteLabel(string? cli, string? model, string? thinking)
        => $"{cli} / {model ?? "default"} / {thinking ?? "default"}. ";

    private static string? FallbackNote(string? code) => code switch
    {
        "provider-rejection" => Refusal,
        "model-capacity" => Capacity,
        "quota" or "quota-cap" => Quota,
        _ => null,
    };

    internal static string? RouteChange(TaskInfo card, string? cli, string? model, string? thinking,
        QuotaAdmissionPlan? plan)
    {
        if (plan?.ReturnedToCardRoute == true)
            return RouteLabel(cli, model, thinking) + CardRouteReturn;
        if (MatchesCard(card, cli, model, thinking)) return null;

        var code = (PendingFallback(card) ?? plan?.ModelFallback)?.Reason;
        var reason = FallbackNote(code) ?? (code switch
        {
            _ when plan is { IsFallback: true } => plan.Reason,
            { Length: > 0 } refusal => refusal,
            _ when plan?.ContinuesSession == true => Continued,
            _ when card.PreferenceModel == model && model is not null => "Applied the temporary model preference.",
            _ when plan?.Selection?.Rule == SelectionRules.OperatorSwitch => plan.Reason,
            _ => "Applied the coding model policy.",
        });
        return RouteLabel(cli, model, thinking) + reason;
    }
}
