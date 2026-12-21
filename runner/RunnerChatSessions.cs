using AgentStudio.ChatSessions;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Delegation;
using CodingAgentRunner.Execution;
using Microsoft.Extensions.Logging;

namespace AgentRunner;

/// <summary>
/// The Runner's chat sessions (E1, AGT-5167): one open CLI session per
/// conversation the server names in a claimed turn, for Claude Code and Codex.
/// Each session keeps its own read-only project checkout until it closes after
/// 15 idle minutes; at most <see cref="RunnerOptions.ChatMaxOpenSessions"/> stay
/// open on this host. A turn that gets no session runs one-shot.
/// </summary>
internal sealed class RunnerChatSessions : IAsyncDisposable
{
    internal static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(15);

    public RunnerChatSessions(RunnerOptions options, Action<string> log)
        : this(new CarChatCliSessionFactory(() => CarOptions(options), new LogLines(log)),
            new ChatSessionPool(options.ChatMaxOpenSessions, IdleLimit, TimeProvider.System, new LogLines(log)),
            new LogLines(log))
    {
    }

    internal RunnerChatSessions(IChatCliSessionFactory factory, ChatSessionPool pool, ILogger logger)
    {
        Factory = factory;
        Pool = pool;
        Logger = logger;
    }

    internal IChatCliSessionFactory Factory { get; }
    internal ChatSessionPool Pool { get; }
    internal ILogger Logger { get; }

    /// <summary>The server refuses agy for remote chat, so Runner sessions cover Claude Code and Codex.</summary>
    internal static bool Supports(string cliType) => cliType is "claude" or "codex";

    // Same posture as the one-shot ReadOnlyCarTurn: read-only turns, no delegation.
    internal static CliOptions CarOptions(RunnerOptions options) => new()
    {
        CodexPath = options.CodexCliBin,
        ClaudePath = options.ClaudeCliBin,
        AntigravityPath = options.AgyCliBin,
        AllowAgentGitMutation = true,
        Delegation = new DelegationOptions { Enabled = false },
        Spawner = CliProcessSpawner.Decorate(launch => CarChatCliSessionFactory.StreamClaudeText(launch.ArgumentList)),
    };

    public ValueTask DisposeAsync() => Pool.DisposeAsync();

    /// <summary>Library warnings go to the Runner log.</summary>
    private sealed class LogLines(Action<string> log) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            log($"chat-session [{logLevel}] {formatter(state, exception)}"
                + (exception is null ? "" : $" :: {exception.GetType().Name}: {exception.Message}"));
        }
    }
}

/// <summary>A conversation's checkout, held for the life of its session.</summary>
internal sealed class SessionCheckout(ProjectChatWorkspace workspace) : IDisposable
{
    internal ProjectChatWorkspace Workspace { get; } = workspace;
    /// <summary>The revision the CLI last worked on; a new one is announced with the next message.</summary>
    internal string? Head { get; set; }

    public void Dispose() => Workspace.Release();
}
