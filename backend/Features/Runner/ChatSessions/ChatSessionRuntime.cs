using AgentStudio.ChatSessions;
using AgentStudio.Cli;
using AgentStudio.CliHosting;
using AgentStudio.Gates;
using AgentStudio.Orchestrator;
using AgentStudio.Security;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Delegation;

namespace AgentStudio.Runner;

/// <summary>
/// Runs workstation chat turns in open CLI sessions (E1): one session per
/// conversation (context and team member) through CodingAgentRunner, for
/// Claude Code, Codex and agy. A second turn of the conversation reuses the
/// open process and sends only the new message, or the context evidence again
/// when it changed. Sessions close after 15 idle minutes; the host keeps at
/// most <c>Orchestrator:ChatMaxOpenSessions</c> open. A turn that cannot get or
/// start a session runs one-shot, and the reason is logged.
/// </summary>
public sealed class ChatSessionRuntime : IAsyncDisposable, IDisposable
{
    internal static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan InterruptLimit = TimeSpan.FromSeconds(5);
    private readonly IConfiguration _config;
    private readonly ILogger _logger;
    private readonly IChatSessionAdmission? _admission;
    private readonly IChatCliSessionFactory _factory;
    private readonly ModelInvocationPublisher? _modelCalls;
    private readonly ChatSessionPool _pool;
    private readonly TimeSpan _turnLimit;
    private int _disposed;

    public ChatSessionRuntime(IConfiguration config, ILogger<ChatSessionRuntime> logger,
        IChatSessionAdmission? admission = null, ModelInvocationPublisher? modelCalls = null)
        : this(config, logger, admission, CarFactory(config, logger), TimeProvider.System, IdleLimit,
            OrchestratorRunner.DefaultTimeout, modelCalls)
    {
    }

    internal ChatSessionRuntime(IConfiguration config, ILogger logger, IChatSessionAdmission? admission,
        IChatCliSessionFactory factory, TimeProvider clock, TimeSpan idleLimit, TimeSpan turnLimit,
        ModelInvocationPublisher? modelCalls = null)
    {
        _config = config;
        _logger = logger;
        _admission = admission;
        _factory = factory;
        _modelCalls = modelCalls;
        _turnLimit = turnLimit;
        _pool = new ChatSessionPool(config.GetValue("Orchestrator:ChatMaxOpenSessions", 8), idleLimit, clock, logger);
    }

    /// <summary>The production session factory with the configured CLI paths.</summary>
    internal static IChatCliSessionFactory CarFactory(IConfiguration config, ILogger logger, IUserHomeProvider? home = null)
        => new CarChatCliSessionFactory(() => CarOptions(config), logger, home);

    private static CliOptions CarOptions(IConfiguration config) => new()
    {
        ClaudePath = config["ClaudeCli:Path"],
        CodexPath = config["CodexCli:Path"],
        AntigravityPath = config["AntigravityCli:Path"],
        AllowAgentGitMutation = false,
        Delegation = new DelegationOptions { Enabled = false },
        Spawner = new DecoratingCliProcessSpawner(
            launch => CarChatCliSessionFactory.StreamClaudeText(launch.ArgumentList),
            networked: !SecurityProfiles.IsLocal(config)),
    };

    /// <summary>The session runtime for an admitted conversation turn, otherwise <paramref name="oneShot"/>.</summary>
    internal IChatTurnRuntime Select(IChatTurnRuntime oneShot, string cli, string model,
        ChatSessionSender? sender, OrchestratorChatTurnStream? stream)
    {
        var configured = _config["Orchestrator:ChatSessionRuntime"];
        var signIn = cli == CliTypes.Codex && sender is not null && stream is not null
                     && ChatSessionPolicy.Enabled(configured)
            ? _admission?.Resolve(new ChatSessionAdmission(cli, ChatSessionPolicy.SessionRuntime, model,
                SecurityProfiles.Local, sender.ClientId, sender.AuthenticatedUserId))
            : null;
        var decision = ChatSessionPolicy.Decide(new ChatSessionFacts(configured, SecurityProfiles.IsLocal(_config),
            stream is not null, sender, cli, signIn));
        if (stream?.Lookup is { } lookup)
        {
            // AGT-5519: a lookup never joins the member's open session. It keeps the sign-in of the decision.
            lookup.CodexHome = decision.SignIn?.CodexHome;
            return oneShot;
        }
        if (decision.UseSession) return new BoundRuntime(this, decision.SignIn, oneShot);
        _logger.LogDebug("Chat turn runs one-shot: {Reason}", decision.Reason);
        return oneShot;
    }

    private sealed class BoundRuntime(ChatSessionRuntime owner, ChatSessionSignIn? signIn, IChatTurnRuntime oneShot)
        : IChatTurnRuntime
    {
        public Task<OrchestratorDecisionResult> RunAsync(ChatRuntimeTurn turn, CancellationToken ct)
            => owner.RunAsync(signIn, oneShot, turn, ct);
    }

    private async Task<OrchestratorDecisionResult> RunAsync(ChatSessionSignIn? signIn, IChatTurnRuntime oneShot,
        ChatRuntimeTurn turn, CancellationToken ct)
    {
        var key = $"{turn.ContextKey}\n{turn.Member?.InstanceId}\n{signIn?.BindingId}";
        var spec = new ChatSessionSpec(turn.CliType, turn.Model, turn.ThinkingLevel,
            $"{turn.WorkingDirectory}\n{signIn?.CodexHome}");
        PooledChatSession? session;
        try
        {
            session = await _pool.AcquireAsync(key, spec, async token =>
                (await _factory.OpenAsync(new ChatCliSessionRequest(turn.CliType, turn.Model, turn.WorkingDirectory,
                    _pool.IdleLimit + TimeSpan.FromMinutes(1), signIn?.CodexHome), token).ConfigureAwait(false),
                 (IDisposable?)null), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Chat session for {Cli} could not open; the turn runs one-shot", turn.CliType);
            return await oneShot.RunAsync(turn, ct).ConfigureAwait(false);
        }
        if (session is null)
        {
            _logger.LogInformation("No chat session is free for {Cli}; the turn runs one-shot", turn.CliType);
            return await oneShot.RunAsync(turn, ct).ConfigureAwait(false);
        }

        var stream = turn.Stream;
        var observer = new ChatSessionTurn(session.Session, turn.CliType, turn.Model, turn.ThinkingLevel,
            stream is null ? null : stream.ObserveProgress, stream is null ? null : stream.ReportFollowUp, _logger);
        var contextHash = ChatSessionPrompts.ContextHash(turn.Grounds, turn.Member?.Instructions);
        var retire = false;
        ModelInvocationCapture? capture = null;
        try
        {
            session.Active = observer;
            var prompt = session.PromptFor(contextHash, turn.Prompt,
                ChatSessionPrompts.Refresh(turn.Grounds, turn.Member?.Instructions, turn.UserText), turn.UserText,
                turn.ArtifactNotes);
            if (!await observer.StartAsync(prompt).ConfigureAwait(false))
            {
                retire = true;
                _logger.LogWarning("Chat session refused the turn; the turn runs one-shot");
                return await oneShot.RunAsync(turn, ct).ConfigureAwait(false);
            }
            // The session reports usage per turn, not as raw frames: the record keeps timing and outcome.
            capture = ModelInvocationPublisher.Current is { } invocation
                ? _modelCalls?.Start(turn.CliType, turn.Model, turn.ThinkingLevel, invocation, prompt, "turn")
                : null;
            capture?.Started();
            stream?.AttachControl(new LocalTurnControl(observer));

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _pool.ShuttingDown);
            var outcome = await observer.WaitAsync(stop.Token, _turnLimit, InterruptLimit).ConfigureAwait(false);
            retire = !outcome.Settled;
            if (outcome.StartFailed)
            {
                retire = true;
                stream?.AttachControl(null);
                capture?.Finish("failed");
                _logger.LogWarning("Chat session could not start {Cli}; the turn runs one-shot", turn.CliType);
                return await oneShot.RunAsync(turn, ct).ConfigureAwait(false);
            }
            session.Received(contextHash, turn.ArtifactNotes);
            if (outcome.Stopped) stream?.MarkRuntimeInterrupted();
            var result = observer.Result();
            capture?.Finish(outcome.Stopped ? "cancelled" : result.Success && !outcome.TimedOut ? "completed" : "failed");
            return new OrchestratorDecisionResult(result.Success && !outcome.TimedOut, result.Reply, turn.Model,
                result.Usage, null, outcome.TimedOut ? "The chat turn did not finish in time." : result.Error)
            {
                CliType = turn.CliType,
                ProviderThreadId = result.ProviderThreadId ?? session.ProviderThreadId,
            };
        }
        finally
        {
            capture?.Dispose();
            stream?.AttachControl(null);
            await _pool.ReleaseAsync(session, retire).ConfigureAwait(false);
        }
    }

    private sealed class LocalTurnControl(ChatSessionTurn turn) : IChatTurnControl
    {
        public bool CanSteer => turn.CanSteer;

        public Task<ChatFollowUpReport?> SteerAsync(string id, string text, CancellationToken ct)
            => turn.SteerAsync(id, text, ct);
    }

    internal async Task<ChatSessionDiagnostics> DiagnosticsAsync(CancellationToken ct)
    {
        var (open, pids) = await _pool.SnapshotAsync(ct).ConfigureAwait(false);
        var alive = pids.Where(IsAlive).ToArray();
        return new ChatSessionDiagnostics(open, alive.Length, GateProcessResources.ReadTreeWorkingSet(alive));
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            SilentCatch.Note(ex, "Chat session process already exited");
            return false;
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _pool.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Live chat session counts for the memory footprint diagnostics. The process
/// fields keep their app-server names for existing readers; they count the CLI
/// processes of all open sessions.
/// </summary>
public sealed record ChatSessionDiagnostics(int OpenSessions, int AppServerProcesses, long? AppServerTreeRssBytes);
