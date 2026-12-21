using System.Text;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.TaskServer.Contracts.RunnerWire;
using CodingAgentRunner.Events;
using CodingAgentRunner.Metrics;
using CodingAgentRunner.Sessions;
using Microsoft.Extensions.Logging;
using CarPermissionModes = CodingAgentRunner.Model.CliPermissionModes;
using CarRunOutcome = CodingAgentRunner.Model.RunOutcome;

namespace AgentStudio.ChatSessions;

/// <summary>How a session turn ended, for the host's fallback and stop handling.</summary>
internal sealed record ChatSessionTurnOutcome(bool StartFailed, bool Stopped, bool TimedOut, bool Settled);

/// <summary>The answer of a session turn in the shape both hosts report.</summary>
internal sealed record ChatSessionTurnResult(
    bool Success, string Reply, string? Error, OrchestratorTokenUsage? Usage, string? ProviderThreadId);

/// <summary>
/// One Studio chat turn in an open CLI session, on the workstation or on a
/// Runner. It maps the session's events to the runtime-neutral progress events
/// of the turn stream, hands steered follow-ups to the session and ends once the
/// CLI turn ended and every follow-up it accepted was delivered or dropped. A
/// follow-up that reaches the CLI after its turn ended starts a CLI turn of its
/// own; that turn still belongs to this Studio turn.
/// </summary>
internal sealed class ChatSessionTurn(
    ICliSession session,
    string cliType,
    string? model,
    string? thinkingLevel,
    Action<RemoteChatProgressEvent>? progress,
    Action<ChatFollowUpReport>? report,
    ILogger logger,
    IReadOnlyDictionary<string, string>? environment = null)
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _endedRuns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<string>> _openTools = new(StringComparer.Ordinal);
    private readonly StringBuilder _reply = new();
    private readonly StringBuilder _runText = new();
    private ChatAnswerFilter _filter = new();
    private CliRunEvent.RunEnded? _lastEnd;
    private string? _runId;
    private string? _error;
    private bool _processStarted;
    private bool _partial;
    private bool _boundary;
    private bool _displayed;
    private bool _displayGap;
    private bool _stopping;
    private int _runs;
    private int _tools;
    private long _input, _output, _cached, _reasoning;
    private bool _usage;

    /// <summary>True when the session can feed a message into its running turn.</summary>
    public bool CanSteer => session.Capabilities.Steer;

    internal Task Completed => _completed.Task;
    internal string? ProviderThreadId { get; private set; }
    internal DateTime? FirstEventAt { get; private set; }
    internal DateTime? FirstTextAt { get; private set; }

    /// <summary>
    /// Start the turn. False when the session refused it; the session is then
    /// untouched and the host can run the turn one-shot.
    /// </summary>
    internal async Task<bool> StartAsync(string prompt)
    {
        try
        {
            await session.StartTurnAsync(new CliTurnInput(prompt)
            {
                ThinkingLevel = thinkingLevel,
                PermissionMode = CarPermissionModes.ReadOnly,
                ExtraEnvironment = environment,
            }, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException
                                       or ArgumentException or IOException or NotSupportedException)
        {
            logger.LogWarning(ex, "Chat session refused the turn");
            return false;
        }
    }

    /// <summary>
    /// Wait until the started turn ends, <paramref name="stop"/> fires or
    /// <paramref name="limit"/> passes; then interrupt it.
    /// </summary>
    internal async Task<ChatSessionTurnOutcome> WaitAsync(CancellationToken stop, TimeSpan limit, TimeSpan interruptLimit)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(limit);
        try
        {
            await _completed.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            return new ChatSessionTurnOutcome(StartFailed, false, false, true);
        }
        catch (OperationCanceledException)
        {
            var settled = await InterruptAsync(interruptLimit).ConfigureAwait(false);
            return new ChatSessionTurnOutcome(false, stop.IsCancellationRequested, !stop.IsCancellationRequested,
                settled);
        }
    }

    /// <summary>
    /// Hand a follow-up to the running turn. Null when the turn no longer takes
    /// input or the session refused it, so the host queues it for the next turn.
    /// </summary>
    internal async Task<ChatFollowUpReport?> SteerAsync(string id, string text, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_completed.Task.IsCompleted || _stopping || !CanSteer) return null;
            _pending.Add(id);
        }
        FollowUpReceipt receipt;
        try
        {
            receipt = await session.SendFollowUpAsync(new CliFollowUp(id, text, FollowUpMode.Steer), ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException
                                       or OperationCanceledException or IOException)
        {
            // Refused before the session accepted it, so it was not sent.
            logger.LogInformation(ex, "Chat session refused a steered follow-up");
            Forget(id);
            return null;
        }
        if (receipt.DeliveredAs == FollowUpDelivery.Dropped)
        {
            Forget(id);
            return new ChatFollowUpReport(id, ChatFollowUpDeliveryStates.NotDelivered, receipt.Reason);
        }
        return new ChatFollowUpReport(id, ChatFollowUpDeliveryStates.InTurn,
            receipt.Reason ?? (receipt.DeliveredAs == FollowUpDelivery.Steered ? "steered" : "next-turn"));
    }

    private void Forget(string id)
    {
        lock (_gate)
        {
            _pending.Remove(id);
            CompleteIfSettledLocked();
        }
    }

    /// <summary>Apply one session event. Called by the session's single event reader.</summary>
    internal void Observe(CliRunEvent evt)
    {
        ChatFollowUpReport? delivery = null;
        lock (_gate)
        {
            if (_completed.Task.IsCompleted) return;
            switch (evt)
            {
                case CliRunEvent.FollowUpAccepted:
                    return;
                case CliRunEvent.FollowUpDelivered delivered:
                    if (_pending.Remove(delivered.Id))
                        delivery = new(delivered.Id, ChatFollowUpDeliveryStates.Delivered);
                    break;
                case CliRunEvent.FollowUpDropped dropped:
                    if (_pending.Remove(dropped.Id))
                        delivery = new(dropped.Id, ChatFollowUpDeliveryStates.NotDelivered, dropped.Reason);
                    CompleteIfSettledLocked();
                    break;
                default:
                    ObserveRunLocked(evt);
                    break;
            }
        }
        if (delivery is not null) report?.Invoke(delivery);
    }

    /// <summary>The session closed (idle limit, crash or disposal) while this turn was open.</summary>
    internal void SessionClosed()
    {
        string[] lost;
        lock (_gate)
        {
            if (_completed.Task.IsCompleted) return;
            _error ??= "The CLI session closed during the chat turn.";
            _lastEnd ??= new CliRunEvent.RunEnded(CarRunOutcome.Failed, "session-closed", null, 0);
            lost = _pending.ToArray();
            _pending.Clear();
            _completed.TrySetResult();
        }
        foreach (var id in lost)
            report?.Invoke(new ChatFollowUpReport(id, ChatFollowUpDeliveryStates.NotDelivered, "session-closed"));
    }

    /// <summary>Stop the turn and drop waiting follow-ups. False when it did not settle in time.</summary>
    internal async Task<bool> InterruptAsync(TimeSpan limit)
    {
        lock (_gate) _stopping = true;
        using var deadline = new CancellationTokenSource(limit);
        try
        {
            await session.InterruptAsync(new CliInterruptOptions(DropQueued: true, Reason: "stopped"), deadline.Token)
                .ConfigureAwait(false);
            await _completed.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException
                                       or InvalidOperationException or NotSupportedException)
        {
            logger.LogWarning(ex, "Chat session interrupt did not settle");
            return _completed.Task.IsCompleted;
        }
    }

    /// <summary>True when the turn ended before any CLI process started: the session cannot run turns.</summary>
    internal bool StartFailed
    {
        get { lock (_gate) return _completed.Task.IsCompleted && !_processStarted && _lastEnd?.Outcome == CarRunOutcome.Failed; }
    }

    internal ChatSessionTurnResult Result()
    {
        lock (_gate)
        {
            var success = _lastEnd?.Outcome == CarRunOutcome.Completed && !_stopping;
            var usage = _usage
                ? new OrchestratorTokenUsage
                {
                    Model = model,
                    ThinkingLevel = thinkingLevel,
                    CliType = cliType,
                    InputTokens = (int)Math.Min(int.MaxValue, _input),
                    OutputTokens = (int)Math.Min(int.MaxValue, _output),
                    CacheReadTokens = (int)Math.Min(int.MaxValue, _cached),
                    ReasoningTokens = (int)Math.Min(int.MaxValue, _reasoning),
                    // Codex reports cached reads inside its input count; Claude and agy separately.
                    InputIncludesCached = cliType == "codex",
                }
                : null;
            return new ChatSessionTurnResult(success, _reply.ToString().Trim(),
                success ? null : _error ?? _lastEnd?.Reason ?? "The CLI session turn did not complete.",
                usage, ProviderThreadId);
        }
    }

    private void ObserveRunLocked(CliRunEvent evt)
    {
        if (string.IsNullOrEmpty(evt.RunId) || _endedRuns.Contains(evt.RunId)) return;
        if (evt.RunId != _runId)
        {
            // The session started a CLI turn: the first one, or one for a follow-up.
            _runId = evt.RunId;
            _runs++;
            _lastEnd = null;
            _filter = new ChatAnswerFilter();
            _runText.Clear();
            _partial = false;
            _boundary = _reply.Length > 0;
            _displayGap = false;
            _displayed = false;
        }

        var at = DateTime.UtcNow;
        if (evt is not (CliRunEvent.RunStarted or CliRunEvent.RunEnded)) FirstEventAt ??= at;
        switch (evt)
        {
            case CliRunEvent.RunStarted:
                _processStarted = true;
                break;
            case CliRunEvent.SessionStarted started when !string.IsNullOrWhiteSpace(started.SessionId):
                ProviderThreadId = started.SessionId;
                break;
            case CliRunEvent.Unknown unknown when ClaudeTextDelta(unknown.RawDetail) is { Length: > 0 } partial:
                // Claude streams tokens as raw frames; the whole message follows as output.
                _processStarted = true;
                _partial = true;
                Display(partial, at);
                break;
            case CliRunEvent.OutputDelta { Text.Length: > 0 } output:
                _processStarted = true;
                if (_boundary)
                {
                    _reply.Append("\n\n");
                    _runText.Append("\n\n");
                    _boundary = false;
                }
                _reply.Append(output.Text);
                _runText.Append(output.Text);
                if (!_partial) Display(output.Text, at);
                _partial = false;
                break;
            case CliRunEvent.ToolStarted tool:
                _processStarted = true;
                var stepId = $"tool-{++_tools}";
                if (!_openTools.TryGetValue(tool.ToolName, out var open))
                    _openTools[tool.ToolName] = open = new Queue<string>();
                open.Enqueue(stepId);
                _boundary = _reply.Length > 0;
                _displayGap = _displayed;
                Progress(new("step.started", at, StepLabel(tool.ToolName, tool.Argument), stepId,
                    CodexItemKinds.ToolCall));
                break;
            case CliRunEvent.ToolCompleted tool:
                var completedId = _openTools.TryGetValue(tool.ToolName, out var queue) && queue.Count > 0
                    ? queue.Dequeue() : $"tool-{++_tools}";
                Progress(new("step.completed", at, StepLabel(tool.ToolName, null), completedId,
                    CodexItemKinds.ToolCall, Failed: tool.IsError));
                break;
            case CliRunEvent.TurnCompleted completed when !string.IsNullOrWhiteSpace(completed.UsageSummary):
                var tokens = UsageSummaryParser.Parse(completed.UsageSummary);
                _input += tokens.Input;
                _output += tokens.Output;
                _cached += tokens.Cached;
                _reasoning += tokens.Reasoning;
                _usage = true;
                break;
            case CliRunEvent.TurnFailed failed:
                _error = failed.Reason;
                break;
            case CliRunEvent.RunEnded ended:
                _endedRuns.Add(evt.RunId);
                _lastEnd = ended;
                if (ended.Outcome == CarRunOutcome.Failed) _error ??= ended.Reason;
                if (_runText.Length > 0)
                    Progress(new("text.completed", at, "Answer", AnswerId, Text: _runText.ToString()));
                CompleteIfSettledLocked();
                break;
        }
    }

    private string AnswerId => $"answer-{_runs}";

    // A follow-up accepted for this turn keeps it open after a completed CLI
    // turn: the session sends it as the next CLI turn. A stop, a failure or a
    // closed session ends the turn at once; the session drops what waits.
    private void CompleteIfSettledLocked()
    {
        if (_lastEnd is null || _completed.Task.IsCompleted) return;
        if (_pending.Count > 0 && !_stopping && _lastEnd.Outcome == CarRunOutcome.Completed) return;
        _completed.TrySetResult();
    }

    private void Display(string text, DateTime at)
    {
        if (_displayGap)
        {
            text = "\n\n" + text;
            _displayGap = false;
        }
        var visible = _filter.Append(text);
        if (visible.Length == 0) return;
        _displayed = true;
        if (!string.IsNullOrWhiteSpace(visible)) FirstTextAt ??= at;
        Progress(new("text.delta", at, "Answer", AnswerId, Text: visible));
    }

    private void Progress(RemoteChatProgressEvent item) => progress?.Invoke(item);

    private static string StepLabel(string tool, string? argument)
    {
        var detail = argument?.ReplaceLineEndings(" ").Trim();
        if (string.IsNullOrEmpty(detail)) return tool;
        return detail.Length > 80 ? $"{tool} {detail[..77]}..." : $"{tool} {detail}";
    }

    /// <summary>The text of a Claude <c>stream_event</c> text delta frame, or null for any other frame.</summary>
    internal static string? ClaudeTextDelta(string? frame)
    {
        if (string.IsNullOrEmpty(frame) || !frame.Contains("\"stream_event\"", StringComparison.Ordinal)) return null;
        try
        {
            using var document = JsonDocument.Parse(frame);
            var root = document.RootElement;
            return root.TryGetProperty("type", out var type) && type.ValueEquals("stream_event")
                   && root.TryGetProperty("event", out var inner)
                   && inner.TryGetProperty("type", out var kind) && kind.ValueEquals("content_block_delta")
                   && inner.TryGetProperty("delta", out var delta)
                   && delta.TryGetProperty("type", out var deltaType) && deltaType.ValueEquals("text_delta")
                   && delta.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                ? text.GetString()
                : null;
        }
        catch (JsonException)
        {
            // A raw frame that is not JSON carries no text.
            return null;
        }
    }
}
