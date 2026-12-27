using AgentStudio.TaskServer.Contracts.RunnerWire;
using CodingAgentRunner.Events;
using CodingAgentRunner.Sessions;
using Microsoft.Extensions.Logging;

namespace AgentStudio.ChatSessions;

/// <summary>
/// Launch options a conversation's session was opened with. CodingAgentRunner
/// refuses other options while the CLI process is open, so a conversation that
/// changes any of them gets a new session. <see cref="Variant"/> carries host
/// facts that also bind the process, such as its checkout or sign-in.
/// </summary>
internal sealed record ChatSessionSpec(string CliType, string? Model, string? ThinkingLevel, string? Variant = null);

/// <summary>One open session of a conversation.</summary>
internal sealed class PooledChatSession(string key, ChatSessionSpec spec, ChatCliSession cli, IDisposable? resource)
{
    private ChatSessionTurn? _active;
    private int _processId;
    private int _closed;
    private string? _providerThreadId;
    private readonly HashSet<string> _toldArtifactTurns = new(StringComparer.Ordinal);

    internal string Key { get; } = key;
    internal ChatSessionSpec Spec { get; } = spec;
    internal ChatCliSession Cli { get; } = cli;
    internal ICliSession Session => Cli.Session;
    /// <summary>A host resource that lives as long as the session, such as a Runner checkout.</summary>
    internal IDisposable? Resource { get; } = resource;
    /// <summary>True until a turn ran: the first turn sends the complete prompt.</summary>
    internal bool Fresh { get; private set; } = true;
    /// <summary>Hash of the context evidence and member instructions the CLI last saw.</summary>
    private string? _contextHash;
    internal bool Busy { get; set; } = true;
    internal DateTimeOffset LastUsed { get; set; }
    internal Task? Reader { get; set; }

    /// <summary>The Studio turn that receives the session's events.</summary>
    internal ChatSessionTurn? Active
    {
        get => Volatile.Read(ref _active);
        set => Volatile.Write(ref _active, value);
    }

    /// <summary>Process id of the session's CLI, once a turn started it.</summary>
    internal int? ProcessId => Volatile.Read(ref _processId) is var pid and > 0 ? pid : null;
    internal bool Closed => Volatile.Read(ref _closed) != 0;
    /// <summary>The CLI's own id of this session. Codex names it once, with the first turn.</summary>
    internal string? ProviderThreadId
    {
        get => Volatile.Read(ref _providerThreadId);
        set => Volatile.Write(ref _providerThreadId, value);
    }

    /// <summary>
    /// The prompt of the conversation's next turn. The complete prompt carries the transcript; a
    /// later one starts with a note about each artifact turn this session was not told about yet.
    /// </summary>
    internal string PromptFor(string contextHash, string fullPrompt, string refreshPrompt, string userText,
        IReadOnlyList<ChatArtifactNote>? artifactNotes)
    {
        var prompt = ChatSessionPrompts.Select(Fresh, _contextHash, contextHash, fullPrompt, refreshPrompt, userText);
        return Fresh ? prompt : ChatSessionPrompts.WithArtifactNotes(prompt,
            (artifactNotes ?? []).Where(note => !_toldArtifactTurns.Contains(note.TurnId)).ToArray(), userText);
    }

    /// <summary>Record that the CLI received the prompt of <see cref="PromptFor"/>.</summary>
    internal void Received(string contextHash, IReadOnlyList<ChatArtifactNote>? artifactNotes)
    {
        Fresh = false;
        _contextHash = contextHash;
        foreach (var note in artifactNotes ?? []) _toldArtifactTurns.Add(note.TurnId);
    }

    internal void Started(int processId) => Volatile.Write(ref _processId, processId);
    internal void MarkClosed() => Volatile.Write(ref _closed, 1);
}

/// <summary>
/// Keeps one CLI session per conversation on this host. A conversation reuses
/// its idle session while the launch options match; a session closes after
/// the idle limit without a turn; at most <c>maxOpen</c> sessions stay open,
/// and the least recently used idle one closes to make room. When every slot
/// runs a turn, or the conversation's own session does, the host runs the turn
/// one-shot instead of waiting.
/// </summary>
internal sealed class ChatSessionPool : IAsyncDisposable
{
    private readonly int _maxOpen;
    private readonly TimeSpan _idleLimit;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<string, PooledChatSession> _sessions = new(StringComparer.Ordinal);
    private readonly ITimer _idleTimer;
    private int _disposed;

    internal ChatSessionPool(int maxOpen, TimeSpan idleLimit, TimeProvider clock, ILogger logger)
    {
        _maxOpen = Math.Max(1, maxOpen);
        _idleLimit = idleLimit;
        _clock = clock;
        _logger = logger;
        _idleTimer = _clock.CreateTimer(_ => _ = CloseIdleAsync(), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal TimeSpan IdleLimit => _idleLimit;
    internal CancellationToken ShuttingDown => _shutdown.Token;

    /// <summary>
    /// The conversation's idle session, or a new one from <paramref name="open"/>.
    /// Null when the conversation's session runs a turn or every slot is busy.
    /// </summary>
    internal async Task<PooledChatSession?> AcquireAsync(string key, ChatSessionSpec spec,
        Func<CancellationToken, Task<(ChatCliSession Cli, IDisposable? Resource)>> open, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        await _gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            RemoveClosed();
            if (_sessions.TryGetValue(key, out var existing))
            {
                if (existing.Busy) return null;
                if (existing.Spec == spec && _clock.GetUtcNow() - existing.LastUsed < _idleLimit)
                {
                    existing.Busy = true;
                    ScheduleIdleClose();
                    return existing;
                }
                await CloseAsync(existing).ConfigureAwait(false);
            }
            if (_sessions.Count >= _maxOpen
                && _sessions.Values.Where(item => !item.Busy).MinBy(item => item.LastUsed) is { } oldest)
                await CloseAsync(oldest).ConfigureAwait(false);
            if (_sessions.Count >= _maxOpen) return null;

            var (cli, resource) = await open(lifetime.Token).ConfigureAwait(false);
            var session = new PooledChatSession(key, spec, cli, resource);
            session.Reader = Task.Run(() => ReadAsync(session));
            _sessions.Add(key, session);
            return session;
        }
        finally { _gate.Release(); }
    }

    // The session's event stream has one reader for its whole life.
    private async Task ReadAsync(PooledChatSession session)
    {
        try
        {
            await foreach (var evt in session.Session.Events.ConfigureAwait(false))
            {
                if (evt is CliRunEvent.RunStarted started) session.Started(started.ProcessId);
                if (evt is CliRunEvent.SessionStarted { SessionId.Length: > 0 } named) session.ProviderThreadId = named.SessionId;
                session.Active?.Observe(evt);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Chat session event stream failed");
        }
        finally
        {
            session.MarkClosed();
            session.Active?.SessionClosed();
        }
    }

    /// <summary>Return a session after its turn. A retired or closed session is closed for good.</summary>
    internal async Task ReleaseAsync(PooledChatSession session, bool retire)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            session.Active = null;
            session.Busy = false;
            session.LastUsed = _clock.GetUtcNow();
            if ((retire || session.Closed) && _sessions.TryGetValue(session.Key, out var current)
                && ReferenceEquals(current, session))
                await CloseAsync(session).ConfigureAwait(false);
            else if (retire || session.Closed)
                await DisposeSessionAsync(session).ConfigureAwait(false);
            ScheduleIdleClose();
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Chat session release failed"); }
        finally { _gate.Release(); }
    }

    /// <summary>Open sessions and the process ids of their CLIs.</summary>
    internal async Task<(int Open, int[] ProcessIds)> SnapshotAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RemoveClosed();
            return (_sessions.Count, _sessions.Values.Select(item => item.ProcessId).OfType<int>().ToArray());
        }
        finally { _gate.Release(); }
    }

    private async Task CloseAsync(PooledChatSession session)
    {
        _sessions.Remove(session.Key);
        await DisposeSessionAsync(session).ConfigureAwait(false);
    }

    private async Task DisposeSessionAsync(PooledChatSession session)
    {
        try { await session.Cli.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogWarning(ex, "Chat session did not close cleanly"); }
        finally { session.Resource?.Dispose(); }
    }

    private async Task CloseIdleAsync()
    {
        try { await _gate.WaitAsync(_shutdown.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        try
        {
            RemoveClosed();
            var cutoff = _clock.GetUtcNow() - _idleLimit;
            foreach (var session in _sessions.Values.Where(item => !item.Busy && item.LastUsed <= cutoff).ToArray())
            {
                _logger.LogInformation("Chat session closed after {Minutes} idle minutes", _idleLimit.TotalMinutes);
                await CloseAsync(session).ConfigureAwait(false);
            }
            ScheduleIdleClose();
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Chat session idle close failed"); }
        finally { _gate.Release(); }
    }

    private void ScheduleIdleClose()
    {
        if (_shutdown.IsCancellationRequested) return;
        var oldest = _sessions.Values.Where(item => !item.Busy).MinBy(item => item.LastUsed);
        var delay = oldest is null ? Timeout.InfiniteTimeSpan : oldest.LastUsed + _idleLimit - _clock.GetUtcNow();
        _idleTimer.Change(oldest is not null && delay < TimeSpan.Zero ? TimeSpan.Zero : delay, Timeout.InfiniteTimeSpan);
    }

    private void RemoveClosed()
    {
        foreach (var session in _sessions.Values.Where(item => item.Closed && !item.Busy).ToArray())
        {
            _sessions.Remove(session.Key);
            _ = DisposeSessionAsync(session);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _shutdown.CancelAsync().ConfigureAwait(false);
        await _idleTimer.DisposeAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var session in _sessions.Values.ToArray())
                await CloseAsync(session).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
