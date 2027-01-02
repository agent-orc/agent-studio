using AgentStudio.Cli;
using AgentStudio.ModelRouting;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Runner;

/// <summary>
/// Shared coding route for local launches, remote claims and capacity forecasts.
/// A remote claim adds the host's acceptance and correctness checks.
/// </summary>
internal static class CodingSelectionCalls
{
    internal const string ExecutionPath = "local-coding-launch";

    internal static bool HasHardPin(TaskInfo info) => CodingRoutePolicy.HasHardPin(info);

    internal static bool IsPinned(TaskInfo info) => CodingRoutePolicy.IsPinned(info);

    internal static ModelFallbackInfo? PendingRoute(TaskInfo info)
        => CodingRoutePolicy.PendingFallback(info);

    internal static ModelSelectionCall For(TaskInfo info, string project, int occupiedSlots,
        DateTime nowUtc, ModelQualificationService? qualification, bool preview = false)
    {
        var history = ReadHistory(info);
        var pinned = IsPinned(info);
        var pending = PendingRoute(info);
        var request = CodingRoutePolicy.Request(info, project, nowUtc, history.Last, history.AwaitingSession,
            history.Fresh, history.Fallback == FallbackEvidence.Recorded);
        var continuation = request.Continuation;
        var prompt = new Lazy<string>(() => ProjectRunner.ReadPromptText(Path.Combine(info.FolderPath, "prompt.md")));
        // An automatic route edit fences off older sessions, but supplies no model of its own.
        var activePreference = CodingRoutePolicy.HasActivePreference(info, nowUtc, history.AwaitingSession);
        var preference = continuation is null && activePreference;
        var freshStart = pending is null && continuation is null && !pinned && !preference
            && (!history.AwaitingSession || info.PinMode == "auto");
        ModelQualificationDecision? decision = null;
        if (freshStart && qualification is not null)
        {
            decision = qualification.ForStart(info, prompt.Value);
            request = request with
            {
                Pins = request.Pins with
                {
                    Model = decision.SelectedModel,
                    ThinkingLevel = decision.SelectedThinkingLevel,
                },
            };
        }
        else if (qualification is not null)
        {
            var source = pending is not null ? "pending-switch"
                : !pinned && continuation is not null ? "continuation"
                : preference ? "temporary-preference"
                : "task-override";
            decision = ModelQualificationDecision.Retained(info, source,
                continuation?.SessionCli ?? CliTypes.Normalize(request.Pins.CliType),
                continuation?.SessionModel ?? request.Pins.Model,
                continuation?.SessionThinkingLevel ?? request.Pins.ThinkingLevel);
        }
        return new ModelSelectionCall(
            request,
            ExecutionPath,
            occupiedSlots,
            CorrectnessFloor: qualification is null ? null : () => qualification.CorrectnessFloor(info, prompt.Value),
            Preview: preview)
        {
            Qualification = decision,
            CheckCardRoute = continuation is not null && history.Fallback == FallbackEvidence.Legacy && !activePreference,
        };
    }

    internal static SelectionContinuation? ContinuationFor(TaskInfo info)
    {
        var history = ReadHistory(info);
        return CodingRoutePolicy.Continuation(info, history.Last, history.AwaitingSession, history.Fresh, history.Fallback == FallbackEvidence.Recorded);
    }

    // Recorded fallbacks are checked after admission. Older switches use the selector's card-route probe.
    private enum FallbackEvidence { None, Recorded, Legacy }

    private static (SelectionContinuation? Last, bool AwaitingSession, bool Fresh, FallbackEvidence Fallback) ReadHistory(TaskInfo info)
    {
        if (info.NextRoundRouteSetAt is null &&
            (CodingRoutePolicy.HasHardPin(info) || CodingRoutePolicy.PendingFallback(info) is not null))
            return (null, false, false, FallbackEvidence.None);

        var route = LastSessionRoute(info, out var awaitingSession, out var fallback);
        return (route, awaitingSession, SessionContinuationLedgerStore.PeekFreshReason(info.FolderPath) is not null, fallback);
    }

    /// <summary>The route of the card's last session, including one superseded by a route edit.</summary>
    internal static SelectionContinuation? LastSessionRoute(TaskInfo info) => LastSessionRoute(info, out _, out _);

    internal static bool AwaitingRoundSession(TaskInfo info)
    {
        if (info.NextRoundRouteSetAt is null) return false;
        LastSessionRoute(info, out var awaitingSession, out _);
        return awaitingSession;
    }

    internal static SessionContinuationLedgerEntry? PreviousSession(TaskInfo info, string folder, RunSpecDto? selected = null)
    {
        var entry = ReadLedger(info, folder, out var awaitingSession);
        if (awaitingSession || entry is null) return null;
        return entry.CanResumeOn(selected?.CliType, selected?.Model, selected?.ThinkingLevel) ? entry : null;
    }

    private static SessionContinuationLedgerEntry? ReadLedger(TaskInfo info, string folder, out bool awaitingSession)
    {
        // A claim, a failed capture and a session on a fallback route cannot fulfil the choice.
        // Once fulfilled, later rounds may continue their own sessions as usual.
        var session = SessionContinuationLedgerStore.Latest(folder,
            info.NextRoundRouteSetAt is null ? null : entry => entry.RouteOrigin?.IsFallback != true
                && CodingRoutePolicy.CapturedOnRoute(info, entry.RecordedAtUtc,
                    entry.CapturedSessionId, entry.Provider, entry.Model, entry.ThinkingLevel), out var fulfilled);
        awaitingSession = info.NextRoundRouteSetAt.HasValue && !fulfilled;
        return session;
    }

    private static SelectionContinuation? LastSessionRoute(TaskInfo info, out bool awaitingSession, out FallbackEvidence fallback)
    {
        fallback = FallbackEvidence.None;
        var session = ReadLedger(info, info.FolderPath, out awaitingSession);
        var captured = CapturedRoute(session);
        if (!awaitingSession && captured is null && string.IsNullOrWhiteSpace(info.SessionName)) return null;
        if (!awaitingSession && string.IsNullOrWhiteSpace(info.SessionName) && session?.RouteOrigin is { } origin)
        {
            fallback = origin.IsFallback ? FallbackEvidence.Recorded : FallbackEvidence.None;
            return captured;
        }
        if (!awaitingSession && captured is not null && string.IsNullOrWhiteSpace(info.SessionName)
            && CodingRoutePolicy.MatchesCard(info,
            captured.SessionCli, captured.SessionModel, captured.SessionThinkingLevel)) return captured;

        var events = TaskSessionLog.ReadSessionEventsInFolder(info.FolderPath);
        if (awaitingSession && events.Any(entry => entry.RouteOrigin?.IsFallback != true
                && CodingRoutePolicy.CapturedOnRoute(info, entry.Ts, entry.CapturedSessionId,
                    entry.Cli, entry.Model, entry.ThinkingLevel)))
            awaitingSession = false;
        var localSession = events.LastOrDefault(entry =>
            !string.IsNullOrWhiteSpace(entry.CapturedSessionId) && entry.CapturedSessionId == info.SessionName
            && !string.IsNullOrWhiteSpace(entry.Cli) && !string.IsNullOrWhiteSpace(entry.Model));
        if (localSession is not null && (session is null || localSession.Ts > session.RecordedAtUtc))
        {
            var local = new SelectionContinuation(localSession.Cli, localSession.Model, localSession.ThinkingLevel);
            fallback = Evidence(localSession.RouteOrigin, local, localSession);
            return local;
        }
        // A remote worker records the route in the ledger and the switch in the
        // start event of the same fenced attempt. Never borrow another run's reason.
        if (captured is not null && session is not null && !awaitingSession)
        {
            var started = string.IsNullOrWhiteSpace(session.AttemptId) ? null
                : events.LastOrDefault(entry => entry.RunAttemptId == session.AttemptId && entry.Kind == "start");
            fallback = Evidence(session.RouteOrigin ?? started?.RouteOrigin, captured, started, session.FallbackReason);
        }
        return captured ?? (string.IsNullOrWhiteSpace(info.SessionName)
            ? null : new(info.CliType, info.Model, info.ThinkingLevel));

        FallbackEvidence Evidence(SessionRouteOrigin? origin, SelectionContinuation route,
            SessionEvent? started, string? reason = null)
        {
            if (origin is not null) return origin.IsFallback ? FallbackEvidence.Recorded : FallbackEvidence.None;
            return CodingRoutePolicy.TemporaryFallback(info, route, started, events, reason)
                ? FallbackEvidence.Legacy : FallbackEvidence.None;
        }

        static SelectionContinuation? CapturedRoute(SessionContinuationLedgerEntry? entry)
            => entry is { CapturedSessionId.Length: > 0, Model.Length: > 0 }
                ? new(entry.Provider, entry.Model, entry.ThinkingLevel) : null;
    }
}
