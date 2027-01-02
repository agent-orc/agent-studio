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
    /// <summary>A follow-up handed to the running turn changed its delivery state (TM-12).</summary>
    public const string FollowUpUpdated = "follow-up.updated";
    /// <summary>
    /// The turn runs in a CLI session. <see cref="OrchestratorChatTurnEvent.Status"/> is
    /// <c>steer</c> when Enter can feed a message into it, otherwise <c>queue</c>.
    /// </summary>
    public const string TurnSession = "turn.session";
    /// <summary>AGT-5165: the turn stored an artifact version, labelled "wrote &lt;name&gt;/v&lt;N&gt;".</summary>
    public const string ArtifactVersion = "artifact.version";
    /// <summary>
    /// AGT-5103: a second-opinion exchange changed; read the transcript again. The event is not
    /// part of a turn, so its turn id is the exchange's decision id and it is not replayed.
    /// </summary>
    public const string OpinionUpdated = "opinion.updated";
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
    /// <summary>AGT-5519: the checked result on the <c>turn.finished</c> event of a lookup.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ChatLookupResult? Lookup { get; init; }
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

    /// <summary>The sender that started the turn. Only this sender may steer its session (AGT-5106).</summary>
    internal ChatSessionSender? Sender { get; init; }

    /// <summary>The second-opinion exchange the turn runs for (AGT-5103).</summary>
    internal ChatTeamQuestion? TeamQuestion { get; init; }

    internal ChatOpinionTurn? Opinion { get; init; }

    /// <summary>Set when the turn is a lookup beside the conversation (AGT-5519).</summary>
    internal ChatLookupTurn? Lookup { get; init; }

    /// <summary>A second opinion or a lookup runs beside the conversation: it holds up no message and sends none.</summary>
    internal bool BesideConversation => Opinion is { Independent: true } || Lookup is not null;

    /// <summary>The stored reply, set before <see cref="Finished"/> completes.</summary>
    internal OrchestratorChatTurn? Reply { get; set; }
    internal string? Failure { get; private set; }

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
    internal bool FollowUpsClaimed { get; private set; }

    internal void ClaimFollowUps() => FollowUpsClaimed = true;

    /// <summary>
    /// Live input of the turn while it runs in a CLI session, locally or on a
    /// Runner. Null for one-shot turns, which only take queued follow-ups.
    /// </summary>
    internal IChatTurnControl? Control { get; private set; }

    internal void AttachControl(IChatTurnControl? control)
    {
        Control = control;
        if (control is not null)
            Append(OrchestratorChatTurnEventTypes.TurnSession, control.CanSteer ? "Steer available" : "Queue only",
                null, "session", control.CanSteer ? "steer" : "queue", null, output: false);
    }

    /// <summary>Receives the delivery reports of follow-ups handed to this turn.</summary>
    internal Action<ChatFollowUpReport>? FollowUpReported { get; set; }

    internal void ReportFollowUp(ChatFollowUpReport delivery)
    {
        FollowUpReported?.Invoke(delivery);
        Append(OrchestratorChatTurnEventTypes.FollowUpUpdated, "Follow-up " + delivery.State, delivery.Id,
            "follow-up", delivery.State, delivery.Reason, output: false);
    }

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
        if (_memberTurn || TeamQuestion is not null) return;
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
            var shown = ChatActionParser.StripForDisplay(TeamQuestion is null ? item.Text : ChatTeamChoice.Strip(item.Text ?? ""), _memberTurn || TeamQuestion is not null);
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

    /// <summary>Apply a runtime-neutral progress event from a CLI session or a Runner.</summary>
    internal void ObserveProgress(RemoteChatProgressEvent progress)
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

    /// <summary>A step of Studio's own work, for CLIs that report nothing before their answer.</summary>
    internal void ReportStep(string id, string label, string status)
        => Append(status == OrchestratorChatTurnStatus.Running ? OrchestratorChatTurnEventTypes.StepStarted
            : OrchestratorChatTurnEventTypes.StepCompleted, label, id, "studio", status, null, output: false);

    /// <summary>Record the terminal state once. Later calls are ignored.</summary>
    internal void Finish(string status, string? replyTurnId, string? error, OrchestratorChatTurn? memberReply = null,
        ChatLookupResult? lookup = null)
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
            Failure = error;
            FinishedAt = DateTime.UtcNow;
            terminal = new OrchestratorChatTurnEvent(type, ContextKey, TurnId, ++_seq, FinishedAt.Value, label)
            {
                Status = status,
                ReplyTurnId = replyTurnId,
                Error = error,
                Proposals = memberReply?.Proposals,
                Decisions = memberReply?.Decisions,
                Lookup = lookup,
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
        DateTime? observedAt = null, bool output = true)
    {
        lock (_gate)
        {
            if (Status != OrchestratorChatTurnStatus.Running) return;
            var at = observedAt ?? DateTime.UtcNow;
            if (output) FirstEventAt ??= at;
            if (type is OrchestratorChatTurnEventTypes.TextDelta or OrchestratorChatTurnEventTypes.TextCompleted
                && !string.IsNullOrWhiteSpace(text))
                FirstTextAt ??= at;
            // AGT-5519: the answer of a lookup leaves the server only after its check.
            if (Lookup is not null && type is OrchestratorChatTurnEventTypes.TextDelta or OrchestratorChatTurnEventTypes.TextCompleted)
                return;
            var keep = _events.Count < MaxEvents;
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
/// When the running turn's CLI session can steer (TM-12), Send now hands the
/// chosen message alone to that turn; when the turn no longer takes input it
/// falls back to the stop and continue path.
/// </para>
/// </summary>
public sealed partial class OrchestratorChatTurnService : IDisposable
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
        => Start(projectName, watchPath, request, clientId, context, sender, opinion: null);

    /// <summary>Starts a turn of a second-opinion exchange, a lookup, or a plain turn without either.</summary>
    internal OrchestratorChatTurnAccepted Start(string projectName, string watchPath, SendOrchestratorChatRequest request,
        string? clientId, OrchestratorContextKey context, ChatSessionSender? sender, ChatOpinionTurn? opinion,
        ChatLookupTurn? lookup = null, ChatTeamQuestion? teamQuestion = null)
    {
        _chat.ValidateSend(projectName, request, context, DateTime.UtcNow);
        var stream = new OrchestratorChatTurnStream(context.Value, Guid.NewGuid().ToString("N"), projectName,
            item => _outbox.Writer.TryWrite((projectName, item))) { Sender = sender, Opinion = opinion, Lookup = lookup, TeamQuestion = teamQuestion };
        stream.FollowUpReported = delivery => RecordDelivery(projectName, watchPath, context, delivery);
        lock (_gate)
        {
            _turns[stream.TurnId] = stream;
            _order.Enqueue(stream.TurnId);
            EvictFinishedLocked();
            teamQuestion?.Started(stream);
        }
        _ = Task.Run(() => RunAsync(stream, projectName, watchPath, request, clientId, context, sender));
        return new OrchestratorChatTurnAccepted(context.Value, stream.TurnId, stream.Status);
    }

    /// <summary>Waits for a started turn and returns the reply it stored, or null when it stored none.</summary>
    internal async Task<OrchestratorChatTurn?> ReplyAsync(string contextKey, string turnId)
    {
        if (Find(contextKey, turnId) is not { } stream) return null;
        await stream.Finished.ConfigureAwait(false);
        return stream.Reply;
    }

    internal void PublishOpinion(string projectName, string contextKey, string decisionId) =>
        _outbox.Writer.TryWrite((projectName, new(OrchestratorChatTurnEventTypes.OpinionUpdated, contextKey,
            decisionId, 0, DateTime.UtcNow, "Second opinion updated")));

    /// <summary>Queued follow-up messages of a context, oldest first.</summary>
    public IReadOnlyList<OrchestratorChatFollowUp> FollowUps(string watchPath, OrchestratorContextKey context)
    {
        var store = RequireFollowUps();
        lock (_followUpGate)
        {
            var items = store.List(watchPath, context);
            // After a restart the queue survives, but the turn that took the message is gone.
            if (items.Any(item => item.Delivery == ChatFollowUpDeliveryStates.InTurn)
                && RunningTurn(context.Value) is null)
            {
                SettleHandedFollowUps(watchPath, context);
                return store.List(watchPath, context);
            }
            return items;
        }
    }

    /// <summary>Id of the context's running turn, or null when none runs.</summary>
    public string? RunningTurnId(OrchestratorContextKey context) => RunningTurn(context.Value)?.TurnId;

    /// <summary>True while the context's running turn runs in a CLI session that takes steered messages.</summary>
    public bool CanSteer(OrchestratorContextKey context) => RunningTurn(context.Value)?.Control?.CanSteer == true;

    /// <summary>
    /// Enter on a running turn (TM-12): hand the message to the turn's CLI
    /// session when it can steer, so the running turn answers it. Otherwise,
    /// or when the turn ends before the session takes it, the message waits
    /// in the queue like <see cref="QueueFollowUp"/>. The returned item carries
    /// the delivery state; later states arrive as <c>follow-up.updated</c>.
    /// </summary>
    public async Task<OrchestratorChatFollowUpQueued> SteerFollowUpAsync(
        string projectName,
        string watchPath,
        SendOrchestratorChatRequest request,
        string? clientId,
        OrchestratorContextKey context,
        CancellationToken ct,
        ChatSessionSender? sender = null)
    {
        var store = RequireFollowUps();
        _chat.ValidateSend(projectName, request, context, DateTime.UtcNow);
        OrchestratorChatFollowUp item;
        IChatTurnControl control;
        lock (_followUpGate)
        {
            // AGT-5106: a message from another sender waits in the queue instead of steering.
            // AGT-5437: so does an artifact request, because a session cannot write its files.
            if (request.Artifact || RunningTurn(context.Value) is not { Control: { CanSteer: true } steerable } running
                || running.Sender != sender)
                return QueueLocked(store, projectName, watchPath, request, clientId, context, sender);
            control = steerable;
            item = store.Add(watchPath, context, request, ChatFollowUpDeliveryStates.InTurn, sender);
        }
        var delivery = await HandToTurnAsync(store, watchPath, context, control, item, ct).ConfigureAwait(false);
        if (delivery is not null) return new OrchestratorChatFollowUpQueued(context.Value, delivery, null);
        lock (_followUpGate)
        {
            var queued = store.List(watchPath, context).FirstOrDefault(current => current.Id == item.Id) ?? item;
            var started = RunningTurn(context.Value) is null
                ? StartQueuedLocked(store, projectName, watchPath, clientId, context)
                : null;
            return new OrchestratorChatFollowUpQueued(context.Value, queued, started?.TurnId);
        }
    }

    /// <summary>
    /// Give a listed message to the running turn's session. Returns the item
    /// with its delivery state, or null after putting it back in the queue
    /// because the turn no longer takes input.
    /// </summary>
    private async Task<OrchestratorChatFollowUp?> HandToTurnAsync(OrchestratorChatFollowUpStore store, string watchPath,
        OrchestratorContextKey context, IChatTurnControl control, OrchestratorChatFollowUp item, CancellationToken ct)
    {
        ChatFollowUpReport? delivery = null;
        try
        {
            delivery = await control.SteerAsync(item.Id, OrchestratorChatFollowUpPrompt.SteerText(item.Request,
                _chat.FocusText(context, watchPath, item.Request)), ct).ConfigureAwait(false);
        }
        catch (OrchestratorContextEnvelopeException exception)
        {
            // The card changed since the check, so the message waits for its own turn, which reports the refusal.
            _logger.LogInformation(exception, "orchestrator-chat follow-up focus no longer valid contextKey={ContextKey}", context.Value);
        }
        lock (_followUpGate)
        {
            if (delivery is null)
            {
                store.SetDelivery(watchPath, context, item.Id, ChatFollowUpDeliveryStates.Queued, null);
                return null;
            }
            // A delivery report may already have moved the message into the transcript.
            return store.SetDelivery(watchPath, context, item.Id, delivery.State, delivery.Reason)
                   ?? item with { Delivery = ChatFollowUpDeliveryStates.Delivered };
        }
    }

    /// <summary>Apply a session's delivery report. A delivered message becomes a user turn.</summary>
    private void RecordDelivery(string projectName, string watchPath, OrchestratorContextKey context,
        ChatFollowUpReport delivery)
    {
        if (_followUps is null) return;
        try
        {
            OrchestratorChatFollowUp? item;
            // A late state never revives a delivered message: it already left the list.
            // A queued report puts the message back for the next turn.
            lock (_followUpGate)
                item = _followUps.SetDelivery(watchPath, context, delivery.Id, delivery.State, delivery.Reason);
            if (item is not null && delivery.State == ChatFollowUpDeliveryStates.Delivered)
                _chat.AppendDeliveredFollowUpAsync(projectName, watchPath, context, item.Request, CancellationToken.None)
                    .GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception,
                "orchestrator-chat follow-up delivery could not be recorded contextKey={ContextKey} followUpId={FollowUpId}",
                context.Value, delivery.Id);
        }
    }

    /// <summary>Messages still handed to a turn that ended were never read by its CLI.</summary>
    private void SettleHandedFollowUps(string watchPath, OrchestratorContextKey context)
    {
        if (_followUps is null) return;
        try
        {
            lock (_followUpGate)
                _followUps.SettleInTurn(watchPath, context, "The turn ended before the CLI read the message.");
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception,
                "orchestrator-chat follow-ups could not be settled contextKey={ContextKey}", context.Value);
        }
    }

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
        OrchestratorContextKey context,
        ChatSessionSender? sender = null)
    {
        var store = RequireFollowUps();
        _chat.ValidateSend(projectName, request, context, DateTime.UtcNow);
        lock (_followUpGate) return QueueLocked(store, projectName, watchPath, request, clientId, context, sender);
    }

    private OrchestratorChatFollowUpQueued QueueLocked(OrchestratorChatFollowUpStore store, string projectName,
        string watchPath, SendOrchestratorChatRequest request, string? clientId, OrchestratorContextKey context,
        ChatSessionSender? sender)
    {
        var item = store.Add(watchPath, context, request, sender: sender);
        var started = RunningTurn(context.Value) is null
            ? StartQueuedLocked(store, projectName, watchPath, clientId, context)
            : null;
        return new OrchestratorChatFollowUpQueued(context.Value, item, started?.TurnId);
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
        TimeSpan wait,
        ChatSessionSender? sender = null)
    {
        var store = RequireFollowUps();
        OrchestratorChatTurnStream? running;
        OrchestratorChatFollowUp? steered = null;
        lock (_followUpGate)
        {
            var listed = store.List(watchPath, context).FirstOrDefault(item => item.Id == id);
            if (listed is null || listed.Delivery == ChatFollowUpDeliveryStates.InTurn) return null;
            running = RunningTurn(context.Value);
            // AGT-5106: only the sender that started a session turn may steer it.
            if (running?.Control is { CanSteer: true } && running.Sender != sender)
                throw new OrchestratorContextEnvelopeException("sender-mismatch", "Only the sender can steer this turn.");
            // Send again: an undelivered message goes out like a queued one.
            if (!listed.IsQueued)
                listed = store.SetDelivery(watchPath, context, id, ChatFollowUpDeliveryStates.Queued, null)!;
            // TM-12: a session that steers takes the message into the running turn without a stop.
            // AGT-5437: an artifact request stops that turn instead and runs in its own process.
            if (running?.Control is { CanSteer: true } && listed.IsQueued && !listed.Request.Artifact)
                steered = store.SetDelivery(watchPath, context, id, ChatFollowUpDeliveryStates.InTurn, null);
            else
                running?.ClaimFollowUps();
        }
        if (steered is not null && running?.Control is { } control
            && await HandToTurnAsync(store, watchPath, context, control, steered, CancellationToken.None)
                .ConfigureAwait(false) is not null)
            return new OrchestratorChatSendNowAccepted(context.Value, running.TurnId, running.Status, null, SessionSend: true);
        if (steered is not null)
        {
            // The turn ended before its session took the message: Send now as before.
            lock (_followUpGate)
            {
                running = RunningTurn(context.Value);
                running?.ClaimFollowUps();
            }
        }
        if (running is not null)
            await StopAsync(running.ContextKey, running.TurnId, wait).ConfigureAwait(false);

        lock (_followUpGate)
        {
            var taken = store.TakeTurn(watchPath, context, id);
            var chosen = taken.FirstOrDefault(item => item.Id == id);
            if (chosen is null)
            {
                // Removed while the turn stopped. The stopped turn skipped its
                // own follow-up start, so the rest of the queue goes out as
                // it would have after a plain stop.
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
                // The person who sends now runs the turn when every message in it is theirs.
                var accepted = Start(projectName, watchPath, request, clientId, context,
                    others.Append(chosen).All(item => item.Sender == sender) ? sender : null);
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

    /// <summary>
    /// Events after <paramref name="after"/>, or null for an unknown turn. A lookup is found only as
    /// a <paramref name="lookup"/> and a turn only as a turn, because their routes check different rights.
    /// </summary>
    public OrchestratorChatTurnEventPage? Events(string contextKey, string turnId, long after, bool lookup = false)
        => Find(contextKey, turnId, lookup)?.Page(Math.Max(0, after));

    /// <summary>
    /// Stop a running turn and wait up to <paramref name="wait"/> for it to
    /// end. Stopping an ended turn changes nothing and returns its state.
    /// Returns null for an unknown turn.
    /// </summary>
    public async Task<OrchestratorChatTurnAccepted?> StopAsync(string contextKey, string turnId, TimeSpan wait,
        bool lookup = false)
    {
        var stream = Find(contextKey, turnId, lookup);
        if (stream is null) return null;
        if (stream.RequestStop())
            await Task.WhenAny(stream.Finished, Task.Delay(wait)).ConfigureAwait(false);
        return new OrchestratorChatTurnAccepted(stream.ContextKey, stream.TurnId, stream.Status);
    }

    private OrchestratorChatFollowUpStore RequireFollowUps() =>
        _followUps ?? throw new InvalidOperationException("The chat follow-up queue is not configured.");

    private OrchestratorChatTurnStream? RunningTurn(string contextKey)
    {
        lock (_gate)
        {
            return _turns.Values.FirstOrDefault(stream =>
                stream.Status == OrchestratorChatTurnStatus.Running
                && !stream.BesideConversation
                && string.Equals(stream.ContextKey, contextKey, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// Take the context's queued messages of the next turn and start it. Caller holds
    /// <see cref="_followUpGate"/>. A refused start puts the messages back.
    /// </summary>
    private OrchestratorChatTurnAccepted? StartQueuedLocked(
        OrchestratorChatFollowUpStore store,
        string projectName,
        string watchPath,
        string? clientId,
        OrchestratorContextKey context)
    {
        var taken = store.TakeTurn(watchPath, context);
        if (taken.Count == 0) return null;
        // One sender's messages may run on that sender's sign-in; a mixed batch runs one-shot.
        var senders = taken.Select(item => item.Sender).Distinct().ToArray();
        try
        {
            return Start(projectName, watchPath, OrchestratorChatFollowUpPrompt.Combine(taken), clientId, context,
                senders.Length == 1 ? senders[0] : null);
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
        if (_followUps is null || _disposed || stream.FollowUpsClaimed || stream.BesideConversation) return;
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

    private OrchestratorChatTurnStream? Find(string contextKey, string turnId, bool lookup = false)
    {
        lock (_gate)
        {
            return _turns.TryGetValue(turnId, out var stream)
                   && stream.Lookup is not null == lookup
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
            if (stream.Lookup is { } lookup)
            {
                await lookup.Run(stream).ConfigureAwait(false);
                return;
            }
            OrchestratorChatTurn reply;
            try
            {
                reply = await _chat.SendAsync(projectName, watchPath, request, clientId, context, stream, stream.Token, sender)
                    .ConfigureAwait(false);
            }
            finally
            {
                // A giver or dispute decider runs beside the conversation's own turn.
                if (!stream.BesideConversation) SettleHandedFollowUps(watchPath, context);
            }
            stream.Reply = reply;
            if (stream.StoppedReplyStored)
                stream.Finish(OrchestratorChatTurnStatus.Stopped, reply.Id, null);
            else if (string.IsNullOrEmpty(reply.ErrorMessage))
                stream.Finish(OrchestratorChatTurnStatus.Completed, reply.Id, null, reply.RunId is null ? null : _chat.PresentForViewer(reply, owner: false, _chat.Portraits(projectName, watchPath)));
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
        if (stream.TeamQuestion is { } team)
        {
            lock (_followUpGate)
            {
                team.Finish(stream.Status, stream.Reply, stream.Failure);
                if (stream.StopRequested) team.Stop();
                if (StartNextAnswer(team, projectName, watchPath, context, clientId, sender)) return;
            }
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
