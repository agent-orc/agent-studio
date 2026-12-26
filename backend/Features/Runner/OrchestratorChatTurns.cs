using System.Text.Json;
using System.Threading.Channels;
using AgentStudio.Host;
using AgentStudio.Orchestrator;

namespace AgentStudio.Runner;

/// <summary>Turn states of a streamed chat turn (CH-1). Kept in memory only.</summary>
public static class OrchestratorChatTurnStatus
{
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Stopped = "stopped";
    public const string Failed = "failed";
}

/// <summary>Event types of a streamed chat turn (CH-1).</summary>
public static class OrchestratorChatTurnEventTypes
{
    public const string StepStarted = "step.started";
    public const string StepCompleted = "step.completed";
    public const string SteeringMessage = "steering.message";
    public const string TextDelta = "text.delta";
    public const string TextCompleted = "text.completed";
    public const string TurnFinished = "turn.finished";
    public const string TurnStopped = "turn.stopped";
    public const string TurnFailed = "turn.failed";
    /// <summary>AGT-5165: the turn stored an artifact version, labelled "wrote &lt;name&gt;/v&lt;N&gt;".</summary>
    public const string ArtifactVersion = "artifact.version";
}

/// <summary>
/// One event of a streamed chat turn. <see cref="Seq"/> starts at 1 and grows
/// by one per event of the turn. Step events carry the CLI item id in
/// <see cref="StepId"/>; text events carry the message in <see cref="Text"/>;
/// terminal events carry the persisted reply turn id when one was stored.
/// </summary>
public sealed record OrchestratorChatTurnEvent(
    string Type,
    string ContextKey,
    string TurnId,
    long Seq,
    DateTime At,
    string Label)
{
    public string? StepId { get; init; }
    public string? Kind { get; init; }
    public string? Status { get; init; }
    public string? Text { get; init; }
    public string? ReplyTurnId { get; init; }
    public string? Error { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ChatActionProposal>? Proposals { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ChatDecisionResponse>? Decisions { get; init; }
}

public sealed record OrchestratorChatTurnAccepted(string ContextKey, string TurnId, string Status);

public sealed record OrchestratorChatTurnEventPage(
    string ContextKey,
    string TurnId,
    string Status,
    long LastSeq,
    int DroppedEvents,
    IReadOnlyList<OrchestratorChatTurnEvent> Events,
    DateTime? FirstEventAt = null,
    DateTime? FirstTextAt = null);

/// <summary>
/// The live state of one streamed chat turn: its cancellation, its bounded
/// event log and the answer text seen so far. The Codex one-shot reaches the
/// current turn through <see cref="Current"/>, so the runner's existing
/// signatures stay unchanged.
/// </summary>
public sealed class OrchestratorChatTurnStream
{
    /// <summary>Step and text events kept per turn. The terminal event is always kept.</summary>
    public const int MaxEvents = 500;

    private static readonly AsyncLocal<OrchestratorChatTurnStream?> Ambient = new();

    private readonly object _gate = new();
    private readonly List<OrchestratorChatTurnEvent> _events = [];
    private readonly List<string> _messages = [];
    private readonly Dictionary<string, System.Text.StringBuilder> _drafts = new(StringComparer.Ordinal);
    private bool _hasDeltas;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action<OrchestratorChatTurnEvent>? _publish;
    private long _seq;
    private int _dropped;
    private string? _replyOpening;
    private bool _memberTurn;
    private readonly List<OrchestratorChatSteeringMessage> _steering = [];
    internal SemaphoreSlim SendNowGate { get; } = new(1);
    internal SemaphoreSlim SteeringGate { get; } = new(1);
    private volatile Func<SendOrchestratorChatRequest, Task<bool>>? _steerAsync;
    internal Func<SendOrchestratorChatRequest, Task<bool>>? SteerAsync
    {
        get => _steerAsync;
        set => _steerAsync = value;
    }
    internal ChatSessionSender? Sender { get; init; }
    internal IReadOnlyList<OrchestratorChatSteeringMessage>? SteeringMessages
    {
        get
        {
            lock (_gate) return _steering.Count == 0 ? null : _steering.ToArray();
        }
    }

    internal void RecordSteering(OrchestratorChatFollowUp item)
    {
        var message = new OrchestratorChatSteeringMessage(item.Id, DateTime.UtcNow, item.Request.Text);
        lock (_gate)
        {
            _steering.Add(message);
            Append(OrchestratorChatTurnEventTypes.SteeringMessage, "Steering message", message.Id, null, null, message.Text, message.At);
        }
    }

    internal OrchestratorChatTurnStream(string contextKey, string turnId, string projectName,
        Action<OrchestratorChatTurnEvent>? publish = null)
    {
        ContextKey = contextKey;
        TurnId = turnId;
        ProjectName = projectName;
        _publish = publish;
    }

    public string ContextKey { get; }
    public string TurnId { get; }
    public string ProjectName { get; }
    public string Status { get; private set; } = OrchestratorChatTurnStatus.Running;
    public DateTime? FinishedAt { get; private set; }
    public DateTime? FirstEventAt { get; private set; }
    public DateTime? FirstTextAt { get; private set; }

    internal void RecordOutputTimes(DateTime? firstEventAt, DateTime? firstTextAt, bool authoritative = false)
    {
        lock (_gate)
        {
            FirstEventAt = authoritative ? firstEventAt ?? FirstEventAt : FirstEventAt ?? firstEventAt;
            FirstTextAt = authoritative ? firstTextAt ?? FirstTextAt : FirstTextAt ?? firstTextAt;
        }
    }

    internal static OrchestratorChatTurnStream? Current => Ambient.Value;
    internal CancellationToken Token => _cancellation.Token;
    internal Task Finished => _finished.Task;
    internal bool StopRequested { get; private set; }
    internal bool RuntimeInterrupted { get; private set; }

    internal void MarkRuntimeInterrupted() => RuntimeInterrupted = true;

    /// <summary>True once the chat service stored the partial answer of a stopped turn.</summary>
    internal bool StoppedReplyStored { get; private set; }

    /// <summary>
    /// True once Send now took over the context's queued messages: the end of
    /// this turn then starts no follow-up turn of its own (CH-6).
    /// </summary>
    private volatile bool _followUpsClaimed;
    internal bool FollowUpsClaimed => _followUpsClaimed;

    internal void ClaimFollowUps() => _followUpsClaimed = true;
    internal void ReleaseFollowUps() => _followUpsClaimed = false;

    /// <summary>Agent messages seen so far, joined the way the one-shot result joins them.</summary>
    internal string PartialText
    {
        get
        {
            lock (_gate)
                return string.Join("\n", _messages.Concat(_drafts.Values.Select(draft => draft.ToString())));
        }
    }

    internal static IDisposable Attach(OrchestratorChatTurnStream stream)
    {
        var previous = Ambient.Value;
        Ambient.Value = stream;
        return new Restore(previous);
    }

    private sealed class Restore(OrchestratorChatTurnStream? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }

    internal void SetReplyOpening(string? opening, bool memberTurn = false)
    {
        _replyOpening = opening;
        _memberTurn = memberTurn;
    }

    /// <summary>
    /// Map one <c>codex exec --experimental-json</c> stdout line to step and
    /// text events through the shared <see cref="CodexOutputRenderer.ReadItem"/>
    /// mapping. Non-item frames and non-JSON lines are ignored.
    /// </summary>
    internal void ObserveCodexLine(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed[0] != '{') return;
        CodexItem? item;
        try
        {
            using var document = JsonDocument.Parse(trimmed);
            item = CodexOutputRenderer.ReadItem(document.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            SilentCatch.Note(exception, "OrchestratorChatTurnStream: non-protocol stdout line");
            return;
        }
        if (item is not null) ObserveCodexItem(item);
    }

    internal void ObserveCodexDelta(string itemId, string text, DateTime? at = null)
    {
        string? opening;
        lock (_gate)
        {
            opening = _hasDeltas ? null : _replyOpening;
            _hasDeltas = true;
            if (!_drafts.TryGetValue(itemId, out var draft))
                _drafts[itemId] = draft = new System.Text.StringBuilder();
            draft.Append(text);
        }
        // A delta can split the opening fence from its payload. Member text is
        // published after the complete message can be stripped.
        if (_memberTurn) return;
        Append(OrchestratorChatTurnEventTypes.TextDelta, "Answer", itemId, CodexItemKinds.AgentMessage, null,
            opening is null ? text : $"{opening}\n\n{text}", at);
    }

    internal void ObserveCodexItem(CodexItem item, DateTime? at = null)
    {
        if (item.Kind == CodexItemKinds.AgentMessage)
        {
            if (item.Phase != "completed") return;
            lock (_gate)
            {
                if (item.Id is { } id) _drafts.Remove(id);
                if (!string.IsNullOrWhiteSpace(item.Text)) _messages.Add(item.Text);
            }
            // CH-7: studio-action blocks become proposals on the stored reply.
            var shown = ChatActionParser.StripForDisplay(item.Text, _memberTurn);
            if (!string.IsNullOrWhiteSpace(shown))
            {
                if (Interlocked.Exchange(ref _replyOpening, null) is { } opening)
                    shown = $"{opening}\n\n{shown}";
                Append(OrchestratorChatTurnEventTypes.TextCompleted, "Answer", item.Id, item.Kind, null, shown, at);
            }
            return;
        }

        switch (item.Phase)
        {
            case "started":
                Append(OrchestratorChatTurnEventTypes.StepStarted, item.StepLabel, item.Id, item.Kind,
                    OrchestratorChatTurnStatus.Running, null, at);
                break;
            case "completed":
                Append(OrchestratorChatTurnEventTypes.StepCompleted, item.StepLabel, item.Id, item.Kind,
                    item.Failed ? OrchestratorChatTurnStatus.Failed : OrchestratorChatTurnStatus.Completed,
                    !_memberTurn && item.Kind == CodexItemKinds.Reasoning ? item.Text : null, at);
                break;
        }
    }

    internal void ObserveRemoteProgress(RemoteChatProgressEvent progress)
    {
        lock (_gate)
        {
            if (Status != OrchestratorChatTurnStatus.Running || StopRequested) return;
            var id = progress.StepId ?? "answer";
            switch (progress.Type)
            {
                case OrchestratorChatTurnEventTypes.TextDelta:
                    ObserveCodexDelta(id, progress.Text!, progress.At);
                    break;
                case OrchestratorChatTurnEventTypes.TextCompleted:
                    ObserveCodexItem(new CodexItem("completed", id, null, CodexItemKinds.AgentMessage,
                        "Answer", "Answer", progress.Text, false), progress.At);
                    break;
                case OrchestratorChatTurnEventTypes.StepStarted:
                case OrchestratorChatTurnEventTypes.StepCompleted:
                    Append(progress.Type, progress.Label, id, progress.Kind,
                        progress.Type == OrchestratorChatTurnEventTypes.StepStarted ? OrchestratorChatTurnStatus.Running
                            : progress.Failed ? OrchestratorChatTurnStatus.Failed : OrchestratorChatTurnStatus.Completed,
                        !_memberTurn && progress.Kind == CodexItemKinds.Reasoning ? progress.Text : null, progress.At);
                    break;
            }
        }
    }

    /// <summary>Ask the running turn to stop. Returns false when it already ended.</summary>
    internal bool RequestStop()
    {
        lock (_gate)
        {
            if (Status != OrchestratorChatTurnStatus.Running) return false;
            if (StopRequested) return true;
            StopRequested = true;
        }
        _cancellation.Cancel();
        return true;
    }

    internal void MarkStoppedReplyStored() => StoppedReplyStored = true;

    /// <summary>AGT-5165: one stored artifact version, after its data commit succeeded.</summary>
    internal void RecordArtifactVersion(string name, int version)
        => Append(OrchestratorChatTurnEventTypes.ArtifactVersion, $"wrote {name}/v{version}", $"artifact:{name}/v{version}",
            "artifact", OrchestratorChatTurnStatus.Completed, null);

    /// <summary>Record the terminal state once. Later calls are ignored.</summary>
    internal void Finish(string status, string? replyTurnId, string? error, OrchestratorChatTurn? memberReply = null)
    {
        var type = status switch
        {
            OrchestratorChatTurnStatus.Completed => OrchestratorChatTurnEventTypes.TurnFinished,
            OrchestratorChatTurnStatus.Stopped => OrchestratorChatTurnEventTypes.TurnStopped,
            _ => OrchestratorChatTurnEventTypes.TurnFailed,
        };
        var label = status switch
        {
            OrchestratorChatTurnStatus.Completed => "Answer ready",
            OrchestratorChatTurnStatus.Stopped => "Stopped",
            _ => "Turn failed",
        };
        OrchestratorChatTurnEvent terminal;
        lock (_gate)
        {
            if (Status != OrchestratorChatTurnStatus.Running) return;
            Status = status;
            FinishedAt = DateTime.UtcNow;
            terminal = new OrchestratorChatTurnEvent(type, ContextKey, TurnId, ++_seq, FinishedAt.Value, label)
            {
                Status = status,
                ReplyTurnId = replyTurnId,
                Error = error,
                Proposals = memberReply?.Proposals,
                Decisions = memberReply?.Decisions,
            };
            _events.Add(terminal);
            _publish?.Invoke(terminal);
        }
        _finished.TrySetResult();
    }

    /// <summary>Completed or failed steps seen so far, in order.</summary>
    internal IReadOnlyList<OrchestratorChatTurnEvent> FinishedSteps()
    {
        lock (_gate)
            return _events.Where(item => item.Type == OrchestratorChatTurnEventTypes.StepCompleted).ToArray();
    }

    internal OrchestratorChatTurnEventPage Page(long after)
    {
        lock (_gate)
        {
            return new OrchestratorChatTurnEventPage(ContextKey, TurnId, Status, _seq, _dropped,
                _events.Where(item => item.Seq > after).ToArray(), FirstEventAt, FirstTextAt);
        }
    }

    private void Append(string type, string label, string? stepId, string? kind, string? status, string? text,
        DateTime? observedAt = null)
    {
        lock (_gate)
        {
            if (Status != OrchestratorChatTurnStatus.Running) return;
            var at = observedAt ?? DateTime.UtcNow;
            FirstEventAt ??= at;
            if (type is OrchestratorChatTurnEventTypes.TextDelta or OrchestratorChatTurnEventTypes.TextCompleted
                && !string.IsNullOrWhiteSpace(text))
                FirstTextAt ??= at;
            var keep = _events.Count < MaxEvents || type == OrchestratorChatTurnEventTypes.SteeringMessage;
            if (!keep)
            {
                _dropped++;
                if (!_hasDeltas) return;
            }
            var item = new OrchestratorChatTurnEvent(type, ContextKey, TurnId, ++_seq, at, label)
            {
                StepId = stepId,
                Kind = kind,
                Status = status,
                Text = text,
            };
            if (keep) _events.Add(item);
            // Publishing only enqueues, so the hub receives events in seq order
            // without blocking the CLI's stdout reader.
            _publish?.Invoke(item);
        }
    }
}

/// <summary>
/// Runs Studio chat turns asynchronously (CH-1, decision CH-D1 option A): the
/// same <see cref="OrchestratorChatService.SendAsync(string, string, SendOrchestratorChatRequest, string?, OrchestratorContextKey?, OrchestratorChatTurnStream?, CancellationToken, ChatSessionSender?)"/>
/// path as the synchronous route, with runtime output published as step
/// and text events over the orchestrator context hub, a
/// bounded in-memory event log for replay, and a stop control. Turn state
/// lives in memory only: after a restart no earlier turn is known, so none
/// can be reported as running.
/// <para>
/// CH-6 (decision CH-D6 option A): a message sent while a turn of the same
/// context runs waits in <see cref="OrchestratorChatFollowUpStore"/>. When the
/// turn ends with <c>turn.finished</c> or <c>turn.stopped</c>, every queued
/// message of the context goes out as one next turn. Send now stops the
/// one-shot turn and starts one turn with its partial answer, its finished
/// steps, the other queued messages and the chosen message; that stopped
/// turn starts no follow-up turn of its own. A failed turn leaves the queue
/// as it is, so the user can remove the messages or send one now.
/// Session Send now steers the active provider turn and consumes the chosen
/// message alone; a provider that already ended starts a next turn.
/// </para>
/// </summary>
public sealed class OrchestratorChatTurnService : IDisposable
{
    /// <summary>Finished turns kept for replay. Running turns are never evicted.</summary>
    public const int RetainedTurns = 200;

    private readonly OrchestratorChatService _chat;
    private readonly ILogger<OrchestratorChatTurnService> _logger;
    private readonly OrchestratorContextHubBroadcaster? _hub;
    private readonly OrchestratorChatFollowUpStore? _followUps;
    private readonly object _gate = new();
    // Serialises "is a turn running, take the queue, start the turn" so a
    // queued message is sent exactly once.
    private readonly object _followUpGate = new();
    private volatile bool _disposed;
    private readonly Dictionary<string, OrchestratorChatTurnStream> _turns = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly Channel<(string Project, OrchestratorChatTurnEvent Event)> _outbox =
        Channel.CreateUnbounded<(string, OrchestratorChatTurnEvent)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _publisher;

    public OrchestratorChatTurnService(
        OrchestratorChatService chat,
        ILogger<OrchestratorChatTurnService> logger,
        OrchestratorContextHubBroadcaster? hub = null,
        OrchestratorChatFollowUpStore? followUps = null)
    {
        _chat = chat;
        _logger = logger;
        _hub = hub;
        _followUps = followUps;
        _publisher = Task.Run(PublishAsync);
    }

    /// <summary>
    /// Validate the send like the synchronous route, register the turn and
    /// start it in the background. Envelope and admission failures throw
    /// before a turn exists.
    /// </summary>
    public OrchestratorChatTurnAccepted Start(
        string projectName,
        string watchPath,
        SendOrchestratorChatRequest request,
        string? clientId,
        OrchestratorContextKey context,
        ChatSessionSender? sender = null)
    {
        _chat.ValidateSend(projectName, request, context, DateTime.UtcNow);
        var stream = new OrchestratorChatTurnStream(context.Value, Guid.NewGuid().ToString("N"), projectName,
            item => _outbox.Writer.TryWrite((projectName, item))) { Sender = sender };
        lock (_gate)
        {
            _turns[stream.TurnId] = stream;
            _order.Enqueue(stream.TurnId);
            EvictFinishedLocked();
        }
        _ = Task.Run(() => RunAsync(stream, projectName, watchPath, request, clientId, context, sender));
        return new OrchestratorChatTurnAccepted(context.Value, stream.TurnId, stream.Status);
    }

    /// <summary>Queued follow-up messages of a context, oldest first.</summary>
    public IReadOnlyList<OrchestratorChatFollowUp> FollowUps(string watchPath, OrchestratorContextKey context)
        => RequireFollowUps().List(watchPath, context);

    /// <summary>Id of the context's running turn, or null when none runs.</summary>
    public string? RunningTurnId(OrchestratorContextKey context) => RunningTurn(context.Value)?.TurnId;

    /// <summary>
    /// Queue a message for the context. The send is validated like a turn
    /// first. When no turn of the context runs, the queue goes out at once,
    /// so a message is never left waiting for a turn that already ended.
    /// </summary>
    public OrchestratorChatFollowUpQueued QueueFollowUp(
        string projectName,
        string watchPath,
        SendOrchestratorChatRequest request,
        string? clientId,
        OrchestratorContextKey context)
    {
        var store = RequireFollowUps();
        _chat.ValidateSend(projectName, request, context, DateTime.UtcNow);
        lock (_followUpGate)
        {
            var item = store.Add(watchPath, context, request);
            var started = RunningTurn(context.Value) is null && PendingSteer(context.Value) is null
                ? StartQueuedLocked(store, projectName, watchPath, clientId, context)
                : null;
            return new OrchestratorChatFollowUpQueued(context.Value, item, started?.TurnId);
        }
    }

    /// <summary>Replace the text of a queued message. Null when it was sent or removed.</summary>
    public OrchestratorChatFollowUp? EditFollowUp(string watchPath, OrchestratorContextKey context, string id, string text)
    {
        var store = RequireFollowUps();
        lock (_followUpGate) return store.Edit(watchPath, context, id, text);
    }

    /// <summary>Remove a queued message before it is sent. False when it was sent or removed.</summary>
    public bool RemoveFollowUp(string watchPath, OrchestratorContextKey context, string id)
    {
        var store = RequireFollowUps();
        lock (_followUpGate) return store.Remove(watchPath, context, id);
    }

    /// <summary>
    /// Send now: steer a session turn or stop the running one-shot turn (waiting up to
    /// <paramref name="wait"/>) and start one turn with the stopped turn's
    /// partial answer and finished steps, the other queued messages and the
    /// chosen message. Without a running turn the queue goes out with the
    /// chosen message last. Null when the message is no longer queued.
    /// </summary>
    public async Task<OrchestratorChatSendNowAccepted?> SendFollowUpNowAsync(
        string projectName,
        string watchPath,
        string? clientId,
        OrchestratorContextKey context,
        string id,
        TimeSpan wait, ChatSessionSender? sender = null)
    {
        var store = RequireFollowUps();
        OrchestratorChatTurnStream? running;
        bool sessionSend;
        lock (_followUpGate)
        {
            if (store.List(watchPath, context).All(item => item.Id != id)) return null;
            running = RunningTurn(context.Value) ?? PendingSteer(context.Value);
            sessionSend = running?.SteerAsync is not null;
            if (sessionSend && running!.Sender != sender)
                throw new OrchestratorContextEnvelopeException("sender-mismatch", "Only the sender can steer this turn.");
            running?.ClaimFollowUps();
        }
        if (sessionSend)
            return await SteerFollowUpAsync(running!, store, projectName, watchPath, clientId, context, id, sender);
        if (running is not null)
            await StopAsync(running.ContextKey, running.TurnId, wait).ConfigureAwait(false);

        lock (_followUpGate)
        {
            var taken = store.TakeAll(watchPath, context);
            var chosen = taken.FirstOrDefault(item => item.Id == id);
            if (chosen is null)
            {
                // Removed while the turn stopped. The stopped turn skipped its
                // own follow-up start, so the rest of the queue goes out as
                // it would have after a plain stop.
                store.Restore(watchPath, context, taken);
                if (RunningTurn(context.Value) is null)
                    StartQueuedLocked(store, projectName, watchPath, clientId, context);
                return null;
            }
            var others = taken.Where(item => item.Id != id).ToList();
            var request = running is null
                ? OrchestratorChatFollowUpPrompt.Combine(others.Append(chosen).ToList())
                : OrchestratorChatFollowUpPrompt.SendNow(chosen, others, running.PartialText, running.FinishedSteps());
            try
            {
                var accepted = Start(projectName, watchPath, request, clientId, context);
                return new OrchestratorChatSendNowAccepted(accepted.ContextKey, accepted.TurnId, accepted.Status,
                    running?.TurnId);
            }
            catch
            {
                store.Restore(watchPath, context, taken);
                throw;
            }
        }
    }

    private async Task<OrchestratorChatSendNowAccepted?> SteerFollowUpAsync(
        OrchestratorChatTurnStream running, OrchestratorChatFollowUpStore store,
        string projectName, string watchPath, string? clientId, OrchestratorContextKey context,
        string id, ChatSessionSender? sender)
    {
        await running.SendNowGate.WaitAsync();
        try
        {
            OrchestratorChatTurnStream? current;
            lock (_followUpGate)
            {
                current = RunningTurn(context.Value);
                if (current is null || current == running)
                    running.ClaimFollowUps();
                else
                    running.ReleaseFollowUps();
            }
            if (current is not null && current != running)
                return await SendFollowUpNowAsync(projectName, watchPath, clientId, context, id,
                    TimeSpan.FromSeconds(5), sender);

            return await SendSessionFollowUpAsync(running, store, projectName, watchPath, clientId, context, id, sender);
        }
        finally { running.SendNowGate.Release(); }
    }

    private async Task<OrchestratorChatSendNowAccepted?> SendSessionFollowUpAsync(
        OrchestratorChatTurnStream running, OrchestratorChatFollowUpStore store,
        string projectName, string watchPath, string? clientId, OrchestratorContextKey context,
        string id, ChatSessionSender? sender)
    {
        await running.SteeringGate.WaitAsync();
        OrchestratorChatFollowUp? chosen = null;
        var acceptedSteer = false;
        try
        {
            lock (_followUpGate)
            {
                chosen = store.List(watchPath, context).FirstOrDefault(item => item.Id == id);
                if (chosen is null) return null;
                store.Remove(watchPath, context, id);
            }
            if (await running.SteerAsync!(chosen.Request))
            {
                running.RecordSteering(chosen);
                acceptedSteer = true;
                return new(context.Value, running.TurnId, running.Status, null, true);
            }
        }
        catch (Exception exception)
        {
            lock (_followUpGate)
            {
                try
                {
                    if (chosen is not null) store.RestoreSteering(watchPath, context, chosen);
                }
                finally { running.ReleaseFollowUps(); }
            }
            _logger.LogWarning(exception, "orchestrator-chat steering could not be delivered contextKey={ContextKey} turnId={TurnId}",
                context.Value, running.TurnId);
            throw;
        }
        finally
        {
            try
            {
                if (chosen is null || acceptedSteer)
                {
                    lock (_followUpGate)
                    {
                        running.ReleaseFollowUps();
                        if (chosen is null && !_disposed && RunningTurn(context.Value) is null
                            && running.Status is OrchestratorChatTurnStatus.Completed or OrchestratorChatTurnStatus.Stopped)
                            StartQueuedLocked(store, projectName, watchPath, clientId, context);
                    }
                }
            }
            finally { running.SteeringGate.Release(); }
        }

        // The provider ended before accepting the input. Wait for the reply
        // to be persisted before starting the next turn.
        await running.Finished;
        lock (_followUpGate)
        {
            try
            {
                var accepted = Start(projectName, watchPath, chosen!.Request, clientId, context, sender);
                return new(context.Value, accepted.TurnId, accepted.Status, null, true);
            }
            catch
            {
                store.RestoreSteering(watchPath, context, chosen!);
                throw;
            }
            finally { running.ReleaseFollowUps(); }
        }
    }

    /// <summary>Events after <paramref name="after"/>, or null for an unknown turn.</summary>
    public OrchestratorChatTurnEventPage? Events(string contextKey, string turnId, long after)
        => Find(contextKey, turnId)?.Page(Math.Max(0, after));

    /// <summary>
    /// Stop a running turn and wait up to <paramref name="wait"/> for it to
    /// end. Stopping an ended turn changes nothing and returns its state.
    /// Returns null for an unknown turn.
    /// </summary>
    public async Task<OrchestratorChatTurnAccepted?> StopAsync(string contextKey, string turnId, TimeSpan wait)
    {
        var stream = Find(contextKey, turnId);
        if (stream is null) return null;
        if (stream.RequestStop())
            await Task.WhenAny(stream.Finished, Task.Delay(wait)).ConfigureAwait(false);
        return new OrchestratorChatTurnAccepted(stream.ContextKey, stream.TurnId, stream.Status);
    }

    private OrchestratorChatFollowUpStore RequireFollowUps() =>
        _followUps ?? throw new InvalidOperationException("The chat follow-up queue is not configured.");

    private OrchestratorChatTurnStream? PendingSteer(string contextKey)
    {
        lock (_gate)
            return _turns.Values.FirstOrDefault(stream => stream.ContextKey == contextKey && stream.SteerAsync is not null
                && stream.FollowUpsClaimed);
    }

    private OrchestratorChatTurnStream? RunningTurn(string contextKey)
    {
        lock (_gate)
        {
            return _turns.Values.FirstOrDefault(stream =>
                stream.Status == OrchestratorChatTurnStatus.Running
                && string.Equals(stream.ContextKey, contextKey, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// Take the context's queue and start it as one turn. Caller holds
    /// <see cref="_followUpGate"/>. A refused start puts the messages back.
    /// </summary>
    private OrchestratorChatTurnAccepted? StartQueuedLocked(
        OrchestratorChatFollowUpStore store,
        string projectName,
        string watchPath,
        string? clientId,
        OrchestratorContextKey context)
    {
        var taken = store.TakeAll(watchPath, context);
        if (taken.Count == 0) return null;
        try
        {
            return Start(projectName, watchPath, OrchestratorChatFollowUpPrompt.Combine(taken), clientId, context);
        }
        catch
        {
            store.Restore(watchPath, context, taken);
            throw;
        }
    }

    /// <summary>
    /// After <c>turn.finished</c> or <c>turn.stopped</c>, send the context's
    /// queued messages as the next turn unless Send now claimed them.
    /// </summary>
    private void StartFollowUpsAfter(
        OrchestratorChatTurnStream stream, string projectName, string watchPath, string? clientId,
        OrchestratorContextKey context)
    {
        // Host shutdown stops every turn; the queue waits for the next start.
        if (_followUps is null || _disposed || stream.FollowUpsClaimed) return;
        if (stream.Status is not (OrchestratorChatTurnStatus.Completed or OrchestratorChatTurnStatus.Stopped)) return;
        try
        {
            lock (_followUpGate)
            {
                if (stream.FollowUpsClaimed || RunningTurn(context.Value) is not null) return;
                StartQueuedLocked(_followUps, projectName, watchPath, clientId, context);
            }
        }
        catch (Exception exception)
        {
            // The messages stay queued; the next turn end or Send now retries.
            _logger.LogWarning(exception,
                "orchestrator-chat follow-up turn could not start contextKey={ContextKey}", stream.ContextKey);
        }
    }

    private OrchestratorChatTurnStream? Find(string contextKey, string turnId)
    {
        lock (_gate)
        {
            return _turns.TryGetValue(turnId, out var stream)
                   && string.Equals(stream.ContextKey, contextKey, StringComparison.Ordinal)
                ? stream
                : null;
        }
    }

    private async Task RunAsync(
        OrchestratorChatTurnStream stream,
        string projectName,
        string watchPath,
        SendOrchestratorChatRequest request,
        string? clientId,
        OrchestratorContextKey context,
        ChatSessionSender? sender)
    {
        try
        {
            var reply = await _chat.SendAsync(projectName, watchPath, request, clientId, context, stream, stream.Token, sender)
                .ConfigureAwait(false);
            if (stream.StoppedReplyStored)
                stream.Finish(OrchestratorChatTurnStatus.Stopped, reply.Id, null);
            else if (string.IsNullOrEmpty(reply.ErrorMessage))
                stream.Finish(OrchestratorChatTurnStatus.Completed, reply.Id, null, reply.RunId is null ? null : _chat.PresentForViewer(reply, owner: false));
            else
                stream.Finish(OrchestratorChatTurnStatus.Failed, reply.Id, reply.ErrorMessage);
        }
        catch (OperationCanceledException) when (stream.StopRequested)
        {
            // Stopped before the turn reached the model, for example while
            // waiting for the session gate: nothing was answered or stored.
            stream.Finish(OrchestratorChatTurnStatus.Stopped, null, null);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception,
                "orchestrator-chat-turn failed contextKey={ContextKey} turnId={TurnId}",
                stream.ContextKey, stream.TurnId);
            stream.Finish(OrchestratorChatTurnStatus.Failed, null,
                exception is OrchestratorContextEnvelopeException ? exception.Message : "The chat turn failed.");
        }
        StartFollowUpsAfter(stream, projectName, watchPath, clientId, context);
    }

    private void EvictFinishedLocked()
    {
        var finished = _turns.Count(pair => pair.Value.Status != OrchestratorChatTurnStatus.Running);
        var scanned = _order.Count;
        while (finished > RetainedTurns && scanned-- > 0 && _order.TryDequeue(out var turnId))
        {
            if (_turns.TryGetValue(turnId, out var stream) && stream.Status == OrchestratorChatTurnStatus.Running)
            {
                _order.Enqueue(turnId);
                continue;
            }
            if (_turns.Remove(turnId)) finished--;
        }
    }

    private async Task PublishAsync()
    {
        await foreach (var (project, item) in _outbox.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (_hub is null) continue;
            await _hub.ChatTurnEventAsync(project, item, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Host shutdown stops every running turn, so no Codex process outlives
    /// the backend. The stop path stores partial answers best-effort.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        OrchestratorChatTurnStream[] running;
        lock (_gate)
            running = _turns.Values.Where(stream => stream.Status == OrchestratorChatTurnStatus.Running).ToArray();
        foreach (var stream in running)
            stream.RequestStop();
        Task.WaitAll(running.Select(stream => stream.Finished).ToArray(), TimeSpan.FromSeconds(2));
        _outbox.Writer.TryComplete();
        // Let the terminal events of the stopped turns reach the hub.
        _publisher.Wait(TimeSpan.FromSeconds(1));
    }
}
