using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>
/// In-process compatibility broker for project-chat work claimed by an assigned
/// remote runner. The wire shape deliberately mirrors a fenced host work
/// permit: one runner claims an opaque work id, renews its claim while Codex is
/// active, and completes only with the matching claim token.
///
/// This is the migration seam to the durable host-orchestrator work-permit
/// contract. Studio never opens SSH or tries to address a runner filesystem.
/// </summary>
public sealed class RemoteChatWorkBroker
{
    private readonly ITokenPricing _pricing;
    private readonly ModelInvocationPublisher? _modelCalls;
    private static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(2);
    private readonly TimeSpan _unreachableBudget;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly List<PendingRemoteChatWork> _work = [];
    private readonly Dictionary<string, DateTime> _lastPollByRunner = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Host, string Project), CompletedChatUsage> _completedUsage = [];
    private readonly Dictionary<string, Dictionary<string, CachedChatExecutionContext>> _contexts =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<RemoteChatWorkBroker> _logger;

    public RemoteChatWorkBroker(ITokenPricing pricing,
        ILogger<RemoteChatWorkBroker> logger,
        TimeSpan? unreachableBudget = null, ModelInvocationPublisher? modelCalls = null, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _pricing = pricing;
        _modelCalls = modelCalls;
        _logger = logger;
        _unreachableBudget = unreachableBudget ?? TimeSpan.FromSeconds(10);
    }

    public async Task<RemoteChatWorkResult> EnqueueTurnAsync(
        RemoteChatWorkRoute route,
        string prompt,
        string model,
        string? thinkingLevel,
        CancellationToken ct,
        string cliType = CliTypes.Codex,
        string? configuredCliType = null,
        string? configuredModel = null,
        string? quotaFallbackReason = null, ModelInvocationContext? invocation = null,
        OrchestratorChatTurnStream? stream = null, RemoteChatSessionTurn? session = null, bool artifacts = false)
    {
        var pending = PendingRemoteChatWork.Create(
            RemoteChatWorkKinds.Turn,
            route,
            _clock.GetUtcNow().UtcDateTime,
            prompt,
            model,
            thinkingLevel,
            cliType,
            configuredCliType,
            configuredModel,
            quotaFallbackReason, invocation);
        pending.Stream = stream;
        pending.Session = session;
        pending.Artifacts = artifacts;
        lock (_gate)
        {
            _work.Add(pending);
        }
        _logger.LogInformation(
            "remote-chat-work-queued workId={WorkId} project={Project} runner={Runner} kind={Kind}",
            pending.Id, route.ProjectName, route.RunnerId, pending.Kind);
        try
        {
            while (true)
            {
                var completed = await Task.WhenAny(
                    pending.Completion.Task,
                    Task.Delay(_unreachableBudget, _clock, ct)).ConfigureAwait(false);
                if (completed == pending.Completion.Task)
                    return await pending.Completion.Task.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    // A lost Runner cannot poll to trigger claim expiry itself.
                    if (pending.State == PendingRemoteChatWorkState.Claimed
                        && pending.ClaimExpiresAt <= _clock.GetUtcNow().UtcDateTime)
                        RequeueExpiredClaimsLocked();
                    if (pending.State == PendingRemoteChatWorkState.Pending
                        && (!_lastPollByRunner.TryGetValue(route.RunnerId, out var lastPoll)
                            || _clock.GetUtcNow().UtcDateTime - lastPoll >= _unreachableBudget))
                    {
                        _work.Remove(pending);
                        throw new RemoteChatHostUnreachableException(route.RunnerId, pending.CreatedAt);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_gate)
            {
                // A request cancelled before pickup must not become surprise
                // work on the host later. Once claimed, completion fencing owns
                // cleanup; the next renew asks the host to interrupt the turn.
                if (pending.State == PendingRemoteChatWorkState.Pending)
                    _work.Remove(pending);
                pending.StopRequested = true;
                pending.Stream = null;
            }
            throw;
        }
    }

    public void RequestInspection(RemoteChatWorkRoute route)
    {
        lock (_gate)
        {
            var alreadyPending = _work.Any(item =>
                item.Kind == RemoteChatWorkKinds.Inspect
                && string.Equals(item.Route.ProjectId, route.ProjectId, StringComparison.OrdinalIgnoreCase)
                && item.State is PendingRemoteChatWorkState.Pending or PendingRemoteChatWorkState.Claimed);
            if (alreadyPending) return;
            _work.Add(PendingRemoteChatWork.Create(
                RemoteChatWorkKinds.Inspect, route, _clock.GetUtcNow().UtcDateTime, prompt: null, model: null, thinkingLevel: null,
                cliType: CliTypes.Codex, configuredCliType: null, configuredModel: null,
                quotaFallbackReason: null));
        }
    }

    public ChatExecutionContext? GetContext(RemoteChatWorkRoute route)
    {
        lock (_gate)
        {
            if (!_contexts.TryGetValue(route.ProjectName, out var projectContexts)
                || !projectContexts.TryGetValue(route.ContextKey ?? string.Empty, out var cached))
                return null;
            return cached.Route == route ? cached.Context : null;
        }
    }

    public bool IsRunnerReachable(string runnerId)
    {
        lock (_gate)
            return _lastPollByRunner.TryGetValue(runnerId, out var lastPoll)
                && _clock.GetUtcNow().UtcDateTime - lastPoll < _unreachableBudget;
    }

    public void RecordLocalFallback(RemoteChatWorkRoute route, ChatExecutionContext context)
    {
        lock (_gate)
            StoreContextLocked(route, context);
    }

    public RemoteChatWorkStatus? GetStatus(string projectName, string? contextKey)
    {
        lock (_gate)
        {
            var item = _work
                .Where(work => work.State is PendingRemoteChatWorkState.Pending or PendingRemoteChatWorkState.Claimed
                    && work.Kind == RemoteChatWorkKinds.Turn
                    && string.Equals(work.Route.ProjectName, projectName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(work.Route.ContextKey, contextKey, StringComparison.Ordinal))
                .OrderByDescending(work => work.CreatedAt)
                .FirstOrDefault();
            if (item is null) return null;
            return new RemoteChatWorkStatus(
                item.State == PendingRemoteChatWorkState.Claimed ? "running" : "queued",
                item.Route.RunnerId,
                item.ClaimedHost,
                item.CreatedAt,
                item.ClaimedAt,
                item.DeferredReason);
        }
    }

    public IReadOnlyList<RemoteChatUsage> GetUsage()
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            var active = _work
                .Where(work => work.Kind == RemoteChatWorkKinds.Turn
                    && work.State == PendingRemoteChatWorkState.Claimed)
                .GroupBy(work => (Host: work.ClaimedHost ?? work.Route.RunnerId,
                    Project: work.Route.ProjectName))
                .ToDictionary(group => group.Key, group => group.ToArray());
            return active.Keys.Union(_completedUsage.Keys)
                .Select(key =>
                {
                    var turns = active.GetValueOrDefault(key) ?? [];
                    var completed = _completedUsage.GetValueOrDefault(key);
                    var cpu = turns.Where(turn => turn.CpuPercent.HasValue)
                        .Select(turn => turn.CpuPercent!.Value).ToArray();
                    return new RemoteChatUsage(
                        key.Host, key.Project,
                        turns.Length,
                        turns.Count(turn => turn.Heavy
                            || turn.ClaimedAt is { } started
                            && now - started >= TimeSpan.FromSeconds(30)),
                        cpu.Length == 0 ? null : cpu.Sum(),
                        completed?.Tokens ?? 0,
                        completed?.CostUsd);
                })
                .OrderBy(row => row.HostName)
                .ThenBy(row => row.ProjectName)
                .ToArray();
        }
    }

    public RemoteChatWorkClaimResponse TryClaim(
        RemoteChatWorkClaimRequest request,
        Func<RemoteChatWorkCandidate, RemoteChatWorkClaimPreparation>? prepare = null)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            _lastPollByRunner[request.RunnerId] = now;
            _lastPollByRunner[request.RunnerName] = now;
            RequeueExpiredClaimsLocked();
            var candidates = _work
                .Where(candidate => candidate.State == PendingRemoteChatWorkState.Pending)
                .Where(candidate => RunnerMatches(candidate.Route.RunnerId, request.RunnerId, request.RunnerName))
                .OrderBy(candidate => candidate.Kind == RemoteChatWorkKinds.Turn ? 0 : 1)
                .ThenBy(candidate => candidate.CreatedAt)
                .ToArray();
            PendingRemoteChatWork? item = null;
            string? deferredMessage = null;
            foreach (var candidate in candidates)
            {
                var preparation = prepare?.Invoke(new RemoteChatWorkCandidate(
                    candidate.Id,
                    candidate.Kind,
                    candidate.Route.ProjectName,
                    candidate.CliType));
                if (preparation is { CanClaim: false })
                {
                    deferredMessage ??= preparation.Message;
                    candidate.DeferredReason = preparation.Message;
                    continue;
                }

                item = candidate;
                break;
            }
            if (item == null)
            {
                return new RemoteChatWorkClaimResponse(
                    RemoteChatWorkClaimStatuses.Empty,
                    Message: deferredMessage);
            }

            item.State = PendingRemoteChatWorkState.Claimed;
            item.ClaimedBy = request.RunnerId;
            item.ClaimedHost = request.Hostname;
            item.DeferredReason = null;
            item.ClaimToken = Guid.NewGuid().ToString("N");
            item.ClaimedAt = _clock.GetUtcNow().UtcDateTime;
            item.ClaimExpiresAt = item.ClaimedAt + ClaimTtl;
            return new RemoteChatWorkClaimResponse(
                RemoteChatWorkClaimStatuses.Claimed,
                new RemoteChatWorkItem(
                    item.Id,
                    item.ClaimToken,
                    item.Kind,
                    item.Route.ProjectId,
                    item.Route.ProjectName,
                    item.Route.RepositoryUrl,
                    item.Route.DefaultBranch,
                    item.Prompt,
                    item.Model,
                    item.ThinkingLevel,
                    item.CreatedAt,
                    item.ClaimExpiresAt.Value,
                    item.CliType,
                    item.ConfiguredCliType,
                    item.ConfiguredModel,
                    item.QuotaFallbackReason,
                    request.CaptureUsage && item.Kind == RemoteChatWorkKinds.Turn && item.Prompt is { } prompt
                        ? _modelCalls?.Grant(request.RunnerId, request.Hostname, item.CliType, item.Model,
                            item.ThinkingLevel, item.Invocation ?? new("project-chat", null, item.Route.ProjectId,
                                null, item.Id), prompt, assembledOnly: true)
                        : null,
                    item.Session,
                    item.Artifacts));
        }
    }

    /// <summary>
    /// Extend a claim. For a session turn the Runner reports its steer capability
    /// and follow-up deliveries, and the answer carries a requested stop and the
    /// messages to steer into the turn. Null when the claim is stale.
    /// </summary>
    public RemoteChatWorkRenewResponse? Renew(RemoteChatWorkRenewRequest request)
    {
        OrchestratorChatTurnStream? stream;
        RemoteChatWorkRenewResponse response;
        lock (_gate)
        {
            var item = FindClaimLocked(request.WorkId, request.ClaimToken, request.RunnerId);
            if (item == null) return null;
            item.ClaimExpiresAt = _clock.GetUtcNow().UtcDateTime + ClaimTtl;
            item.Heavy = request.Heavy;
            item.CpuPercent = request.CpuPercent;
            stream = item.Stream;
            if (request.Session is { } session && stream is not null && item.Control is null)
            {
                item.Control = new RemoteTurnControl(this, item, session.Steer);
                stream.AttachControl(item.Control);
            }
            var steers = item.Steers.ToArray();
            item.Steers.Clear();
            response = new RemoteChatWorkRenewResponse(true, item.StopRequested, steers.Length == 0 ? null : steers);
        }
        Report(stream, request.Session?.Deliveries);
        return response;
    }

    /// <summary>Queue a steered message for the Runner's next renew. Null when the turn no longer takes input.</summary>
    private ChatFollowUpReport? QueueSteer(PendingRemoteChatWork item, string id, string text)
    {
        lock (_gate)
        {
            if (item.State != PendingRemoteChatWorkState.Claimed || item.StopRequested || item.Stream is null)
                return null;
            item.Steers.Add(new RemoteChatFollowUpSignal(id, text));
            return new ChatFollowUpReport(id, ChatFollowUpDeliveryStates.InTurn, "sent-to-runner");
        }
    }

    private static void Report(OrchestratorChatTurnStream? stream, IEnumerable<ChatFollowUpReport>? reports)
    {
        if (stream is null || reports is null) return;
        foreach (var report in reports)
            stream.ReportFollowUp(report);
    }

    private sealed class RemoteTurnControl(RemoteChatWorkBroker owner, PendingRemoteChatWork item, bool steer)
        : IChatTurnControl
    {
        public bool CanSteer => steer;

        public Task<ChatFollowUpReport?> SteerAsync(string id, string text, CancellationToken ct)
            => Task.FromResult(steer ? owner.QueueSteer(item, id, text) : null);
    }

    internal static bool ValidProgress(RemoteChatWorkProgressRequest request)
        => request is { Batch: > 0, Events.Count: > 0 and <= 1024 }
           && request.Events.All(item => item is { Label.Length: > 0, At.Kind: DateTimeKind.Utc }
               && (item.Type switch
               {
                   OrchestratorChatTurnEventTypes.TextDelta or OrchestratorChatTurnEventTypes.TextCompleted
                       => !string.IsNullOrEmpty(item.Text),
                   OrchestratorChatTurnEventTypes.StepStarted or OrchestratorChatTurnEventTypes.StepCompleted
                       => !string.IsNullOrEmpty(item.StepId),
                   _ => false,
               }));

    public bool Progress(RemoteChatWorkProgressRequest request)
    {
        if (!ValidProgress(request)) return false;
        lock (_gate)
        {
            var item = FindClaimLocked(request.WorkId, request.ClaimToken, request.RunnerId);
            if (item is null || item.Kind != RemoteChatWorkKinds.Turn || item.ClaimExpiresAt <= _clock.GetUtcNow().UtcDateTime)
                return false;
            if (request.Batch <= item.LastProgressBatch) return true;
            // A replacement claim may complete normally. Keep the prior attempt's
            // live output as history rather than joining two answers in one draft.
            if (!item.ProgressFromExpiredClaim)
                foreach (var progress in request.Events)
                    item.Stream?.ObserveProgress(progress);
            item.LastProgressBatch = request.Batch;
            return true;
        }
    }

    public bool Complete(RemoteChatWorkCompletionRequest request)
    {
        PendingRemoteChatWork? item;
        RemoteChatFollowUpSignal[] unsent;
        lock (_gate)
        {
            item = FindClaimLocked(request.WorkId, request.ClaimToken, request.RunnerId);
            if (item == null) return false;
            item.State = PendingRemoteChatWorkState.Completed;
            unsent = item.Steers.ToArray();
            item.Steers.Clear();
            if (item.Kind == RemoteChatWorkKinds.Turn && request.TokenUsage is { } usage)
            {
                var key = (item.ClaimedHost ?? item.Route.RunnerId, item.Route.ProjectName);
                var previous = _completedUsage.GetValueOrDefault(key);
                var estimate = _pricing.Estimate(
                    request.Model ?? item.Model,
                    usage.InputTokens, usage.OutputTokens,
                    usage.CacheReadTokens, usage.CacheCreationTokens,
                    _clock.GetUtcNow().UtcDateTime);
                var tokens = (long)usage.InputTokens + usage.OutputTokens
                    + usage.CacheReadTokens + usage.CacheCreationTokens;
                _completedUsage[key] = new CompletedChatUsage(
                    (previous?.Tokens ?? 0) + tokens,
                    estimate.ModelKnown && (previous is null || previous.CostUsd.HasValue)
                        ? (previous?.CostUsd ?? 0) + estimate.Total
                        : null);
            }
            if (request.ExecutionContext != null)
                StoreContextLocked(item.Route, request.ExecutionContext);
            _work.Remove(item);
        }

        // Deliveries land before the answer, so the transcript keeps their order.
        // Messages the Runner never picked up wait for the next turn.
        Report(item.Stream, request.Session?.Deliveries);
        Report(item.Stream, unsent.Select(signal => new ChatFollowUpReport(signal.Id,
            ChatFollowUpDeliveryStates.Queued, "The turn ended before the Runner took the message.")));
        var result = new RemoteChatWorkResult(
            request.Success,
            request.ReplyText ?? "",
            request.Model ?? item.Model ?? "",
            request.TokenUsage,
            request.ErrorMessage,
            request.ExecutionContext,
            item.CliType,
            item.ConfiguredCliType,
            item.ConfiguredModel,
            item.QuotaFallbackReason)
        {
            QueuedAt = item.CreatedAt,
            StartedAt = item.ClaimedAt,
            FinishedAt = _clock.GetUtcNow().UtcDateTime,
            ProviderThreadId = request.ProviderThreadId,
            FirstEventAt = request.FirstEventAt,
            FirstTextAt = request.FirstTextAt,
            ThinkingLevel = item.ThinkingLevel,
            HostName = item.ClaimedHost ?? item.Route.RunnerId,
            // Only a turn that was offered a scratch folder, and that succeeded, may hand in artifacts.
            Artifacts = item.Artifacts && request.Success ? request.Artifacts : null,
        };
        item.Completion.TrySetResult(result);
        _logger.LogInformation(
            "remote-chat-work-completed workId={WorkId} project={Project} runner={Runner} kind={Kind} success={Success} path={Path}",
            item.Id, item.Route.ProjectName, request.RunnerId, item.Kind, request.Success,
            request.ExecutionContext?.RepoPath ?? "(unknown)");
        return true;
    }

    private PendingRemoteChatWork? FindClaimLocked(string workId, string claimToken, string runnerId)
        => _work.FirstOrDefault(item =>
            item.State == PendingRemoteChatWorkState.Claimed
            && string.Equals(item.Id, workId, StringComparison.Ordinal)
            && string.Equals(item.ClaimToken, claimToken, StringComparison.Ordinal)
            && string.Equals(item.ClaimedBy, runnerId, StringComparison.OrdinalIgnoreCase));

    private void StoreContextLocked(RemoteChatWorkRoute route, ChatExecutionContext context)
    {
        if (!_contexts.TryGetValue(route.ProjectName, out var projectContexts))
        {
            projectContexts = new Dictionary<string, CachedChatExecutionContext>(StringComparer.Ordinal);
            _contexts[route.ProjectName] = projectContexts;
        }
        projectContexts[route.ContextKey ?? string.Empty] = new CachedChatExecutionContext(route, context);
    }

    private void RequeueExpiredClaimsLocked()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        for (var index = _work.Count - 1; index >= 0; index--)
        {
            var item = _work[index];
            if (item.State != PendingRemoteChatWorkState.Claimed || item.ClaimExpiresAt > now) continue;
            _logger.LogWarning(
                "remote-chat-work-claim-expired workId={WorkId} project={Project} runner={Runner}",
                item.Id, item.Route.ProjectName, item.ClaimedBy);
            // A stopped turn has no waiting caller. Its Runner can no longer acknowledge the stop.
            if (item.StopRequested)
            {
                _work.RemoveAt(index);
                continue;
            }
            item.ProgressFromExpiredClaim |= item.LastProgressBatch > 0;
            item.LastProgressBatch = 0;
            item.State = PendingRemoteChatWorkState.Pending;
            item.ClaimedBy = null;
            item.ClaimToken = null;
            item.ClaimExpiresAt = null;
        }
    }

    private static bool RunnerMatches(string assigned, string runnerId, string runnerName)
        => string.Equals(assigned, runnerId, StringComparison.OrdinalIgnoreCase)
           || string.Equals(assigned, runnerName, StringComparison.OrdinalIgnoreCase);

    private enum PendingRemoteChatWorkState
    {
        Pending,
        Claimed,
        Completed,
    }

    private sealed class PendingRemoteChatWork
    {
        public required string Id { get; init; }
        public required string Kind { get; init; }
        public required RemoteChatWorkRoute Route { get; init; }
        public string? Prompt { get; init; }
        public string? Model { get; init; }
        public string? ThinkingLevel { get; init; }
        public string CliType { get; init; } = CliTypes.Codex;
        public string? ConfiguredCliType { get; init; }
        public string? ConfiguredModel { get; init; }
        public string? QuotaFallbackReason { get; init; }
        public ModelInvocationContext? Invocation { get; init; }
        public required DateTime CreatedAt { get; init; }
        public required TaskCompletionSource<RemoteChatWorkResult> Completion { get; init; }
        public PendingRemoteChatWorkState State { get; set; }
        public string? ClaimedBy { get; set; }
        public string? ClaimedHost { get; set; }
        public string? DeferredReason { get; set; }
        public string? ClaimToken { get; set; }
        public DateTime? ClaimExpiresAt { get; set; }
        public DateTime? ClaimedAt { get; set; }
        public OrchestratorChatTurnStream? Stream { get; set; }
        public RemoteChatSessionTurn? Session { get; set; }
        public IChatTurnControl? Control { get; set; }
        public List<RemoteChatFollowUpSignal> Steers { get; } = [];
        public bool StopRequested { get; set; }
        public long LastProgressBatch { get; set; }
        public bool ProgressFromExpiredClaim { get; set; }
        public bool Heavy { get; set; }
        public double? CpuPercent { get; set; }
        public bool Artifacts { get; set; }

        public static PendingRemoteChatWork Create(
            string kind,
            RemoteChatWorkRoute route,
            DateTime createdAt,
            string? prompt,
            string? model,
            string? thinkingLevel,
            string cliType,
            string? configuredCliType,
            string? configuredModel,
            string? quotaFallbackReason, ModelInvocationContext? invocation = null) =>
            new()
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = kind,
                Route = route,
                Prompt = prompt,
                Model = model,
                ThinkingLevel = thinkingLevel,
                CliType = cliType,
                ConfiguredCliType = configuredCliType,
                ConfiguredModel = configuredModel,
                QuotaFallbackReason = quotaFallbackReason,
                Invocation = invocation,
                CreatedAt = createdAt,
                Completion = new TaskCompletionSource<RemoteChatWorkResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously),
                State = PendingRemoteChatWorkState.Pending,
            };
    }

    private sealed record CachedChatExecutionContext(
        RemoteChatWorkRoute Route,
        ChatExecutionContext Context);

    private sealed record CompletedChatUsage(long Tokens, decimal? CostUsd);
}

public sealed record RemoteChatWorkRoute(
    string RunnerId,
    string ProjectId,
    string ProjectName,
    string RepositoryUrl,
    string DefaultBranch,
    string? ContextKey = null);

public sealed record RemoteChatWorkStatus(
    string State,
    string RunnerId,
    string? HostName,
    DateTime QueuedAt,
    DateTime? StartedAt,
    string? Reason,
    int? QueuePosition = null);

public sealed record RemoteChatUsage(
    string HostName,
    string ProjectName,
    int ActiveTurns,
    int HeavyTurns,
    double? CpuPercent,
    long Tokens,
    decimal? CostUsd);

public sealed class RemoteChatHostUnreachableException(string runnerId, DateTime queuedAt)
    : Exception($"Assigned runner '{runnerId}' did not poll for interactive chat work.")
{
    public DateTime QueuedAt { get; } = queuedAt;
}

public sealed record RemoteChatWorkCandidate(
    string WorkId,
    string Kind,
    string ProjectName,
    string CliType);

public sealed record RemoteChatWorkClaimPreparation(
    bool CanClaim,
    string? Message = null);

public sealed record RemoteChatWorkResult(
    bool Success,
    string ReplyText,
    string Model,
    OrchestratorTokenUsage? TokenUsage,
    string? ErrorMessage,
    ChatExecutionContext? ExecutionContext,
    string? CliType = null,
    string? ConfiguredCliType = null,
    string? ConfiguredModel = null,
    string? QuotaFallbackReason = null)
{
    public DateTime? QueuedAt { get; init; }
    public DateTime? StartedAt { get; init; }
    public DateTime? FinishedAt { get; init; }
    public DateTime? FirstEventAt { get; init; }
    public DateTime? FirstTextAt { get; init; }
    public string? ProviderThreadId { get; init; }
    public string? ThinkingLevel { get; init; }
    public string? HostName { get; init; }
    public IReadOnlyList<ChatArtifactUpload>? Artifacts { get; init; }
}
