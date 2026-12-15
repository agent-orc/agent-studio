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
    public const string TextDelta = "text.delta";
    public const string TextCompleted = "text.completed";
    public const string TurnFinished = "turn.finished";
    public const string TurnStopped = "turn.stopped";
    public const string TurnFailed = "turn.failed";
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
    IReadOnlyList<OrchestratorChatTurnEvent> Events);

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

    internal static OrchestratorChatTurnStream? Current => Ambient.Value;
    internal CancellationToken Token => _cancellation.Token;
    internal Task Finished => _finished.Task;
    internal bool StopRequested { get; private set; }
    internal bool RuntimeInterrupted { get; private set; }

    internal void MarkRuntimeInterrupted() => RuntimeInterrupted = true;

    /// <summary>True once the chat service stored the partial answer of a stopped turn.</summary>
    internal bool StoppedReplyStored { get; private set; }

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

    internal void ObserveCodexDelta(string itemId, string text)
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
            opening is null ? text : $"{opening}\n\n{text}");
    }

    internal void ObserveCodexItem(CodexItem item)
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
                Append(OrchestratorChatTurnEventTypes.TextCompleted, "Answer", item.Id, item.Kind, null, shown);
            }
            return;
        }

        switch (item.Phase)
        {
            case "started":
                Append(OrchestratorChatTurnEventTypes.StepStarted, item.StepLabel, item.Id, item.Kind,
                    OrchestratorChatTurnStatus.Running, null);
                break;
            case "completed":
                Append(OrchestratorChatTurnEventTypes.StepCompleted, item.StepLabel, item.Id, item.Kind,
                    item.Failed ? OrchestratorChatTurnStatus.Failed : OrchestratorChatTurnStatus.Completed,
                    !_memberTurn && item.Kind == CodexItemKinds.Reasoning ? item.Text : null);
                break;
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

    internal OrchestratorChatTurnEventPage Page(long after)
    {
        lock (_gate)
        {
            return new OrchestratorChatTurnEventPage(ContextKey, TurnId, Status, _seq, _dropped,
                _events.Where(item => item.Seq > after).ToArray());
        }
    }

    private void Append(string type, string label, string? stepId, string? kind, string? status, string? text)
    {
        lock (_gate)
        {
            if (Status != OrchestratorChatTurnStatus.Running) return;
            var keep = _events.Count < MaxEvents;
            if (!keep)
            {
                _dropped++;
                if (!_hasDeltas) return;
            }
            var item = new OrchestratorChatTurnEvent(type, ContextKey, TurnId, ++_seq, DateTime.UtcNow, label)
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
/// </summary>
public sealed class OrchestratorChatTurnService : IDisposable
{
    /// <summary>Finished turns kept for replay. Running turns are never evicted.</summary>
    public const int RetainedTurns = 200;

    private readonly OrchestratorChatService _chat;
    private readonly ILogger<OrchestratorChatTurnService> _logger;
    private readonly OrchestratorContextHubBroadcaster? _hub;
    private readonly object _gate = new();
    private readonly Dictionary<string, OrchestratorChatTurnStream> _turns = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly Channel<(string Project, OrchestratorChatTurnEvent Event)> _outbox =
        Channel.CreateUnbounded<(string, OrchestratorChatTurnEvent)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _publisher;

    public OrchestratorChatTurnService(
        OrchestratorChatService chat,
        ILogger<OrchestratorChatTurnService> logger,
        OrchestratorContextHubBroadcaster? hub = null)
    {
        _chat = chat;
        _logger = logger;
        _hub = hub;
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
            item => _outbox.Writer.TryWrite((projectName, item)));
        lock (_gate)
        {
            _turns[stream.TurnId] = stream;
            _order.Enqueue(stream.TurnId);
            EvictFinishedLocked();
        }
        _ = Task.Run(() => RunAsync(stream, projectName, watchPath, request, clientId, context, sender));
        return new OrchestratorChatTurnAccepted(context.Value, stream.TurnId, stream.Status);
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
