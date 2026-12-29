using CodingAgentRunner;
using CodingAgentRunner.Abstractions;
using CodingAgentRunner.Execution;
using CodingAgentRunner.Sessions;
using Microsoft.Extensions.Logging;
using CarCliTypes = CodingAgentRunner.Model.CliTypes;

namespace AgentStudio.ChatSessions;

/// <summary>
/// Launch settings of one chat session: Studio CLI id (<c>claude</c>, <c>codex</c>,
/// or <c>gemini</c>/<c>agy</c> for agy), model, the conversation's checkout, the idle
/// limit, and the sign-in home a Codex session links its credential from.
/// </summary>
internal sealed record ChatCliSessionRequest(
    string CliType, string? Model, string WorkingDirectory, TimeSpan IdleTimeout, string? CodexHome = null);

/// <summary>An open CLI session with the resources it owns until it closes.</summary>
internal sealed class ChatCliSession(ICliSession session, Action? release = null) : IAsyncDisposable
{
    private int _disposed;

    public ICliSession Session { get; } = session;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await Session.DisposeAsync().ConfigureAwait(false); }
        finally { release?.Invoke(); }
    }
}

/// <summary>Opens CLI sessions for chat conversations. Tests substitute fake CLIs here.</summary>
internal interface IChatCliSessionFactory
{
    Task<ChatCliSession> OpenAsync(ChatCliSessionRequest request, CancellationToken ct);
}

/// <summary>
/// Opens chat sessions through CodingAgentRunner 0.9.0: Claude Code over
/// stream-json, Codex over app-server and agy over ACP. Every Codex session
/// gets its own clean home with a linked credential (CAR-37), so no two
/// concurrent Codex processes share one auth.json. The host supplies its
/// executable paths and process spawner in <paramref name="options"/>; tests
/// also supply the user home the default Codex sign-in is linked from.
/// </summary>
internal sealed class CarChatCliSessionFactory(Func<CliOptions> options, ILogger logger, IUserHomeProvider? home = null)
    : IChatCliSessionFactory
{
    public async Task<ChatCliSession> OpenAsync(ChatCliSessionRequest request, CancellationToken ct)
    {
        var cliType = CarCliType(request.CliType)
            ?? throw new NotSupportedException($"{request.CliType} has no chat session runtime.");
        var logDirectory = Directory.CreateTempSubdirectory("agent-studio-chat-session-").FullName;
        CliCleanContextLease? lease = null;
        try
        {
            var runner = new CliRunner(options(), logger, new SessionLogPaths(logDirectory), home);
            if (cliType == CarCliTypes.Codex)
            {
                var driver = runner.Get(CarCliTypes.Codex);
                var source = request.CodexHome ?? AgentStudio.CliHosting.ProviderProcessAdmission.ForHost().EntryOne;
                lease = driver.AcquireCleanContext(source);
                AgentStudio.CliHosting.TaskCleanContextStore.BindCodexCredential(source, lease.TempHome);
            }
            var session = await runner.OpenSessionAsync(new CliSessionRequest
            {
                CliType = cliType,
                WorkingDirectory = request.WorkingDirectory,
                Model = request.Model,
                IdleTimeout = request.IdleTimeout,
                CleanContextLease = lease,
            }, ct).ConfigureAwait(false);
            // CodingAgentRunner 0.9.0 runs a Codex without app-server (before 0.99.0)
            // or with an unknown version one process per turn behind the session API.
            // Studio's own one-shot runtime runs those turns instead.
            if (session.GetType().Name == "OneShotCliSession")
            {
                await session.DisposeAsync().ConfigureAwait(false);
                throw new NotSupportedException($"This {request.CliType} version has no session protocol.");
            }
            return new ChatCliSession(session, () => Release(lease, logDirectory));
        }
        catch
        {
            Release(lease, logDirectory);
            throw;
        }
    }

    /// <summary>The library descriptor of a Studio CLI id, or null when it has no session.</summary>
    internal static string? CarCliType(string cliType) => cliType switch
    {
        "claude" => CarCliTypes.Claude,
        "codex" => CarCliTypes.Codex,
        "gemini" or "agy" => CarCliTypes.Antigravity,
        _ => null,
    };

    /// <summary>
    /// Claude Code streams answer tokens only with partial messages; the session
    /// reports those frames next to each whole assistant message. Hosts call this
    /// from their process spawner decoration.
    /// </summary>
    internal static void StreamClaudeText(IList<string> arguments)
    {
        if (arguments.Contains("--input-format") && arguments.Contains("stream-json")
            && !arguments.Contains("--include-partial-messages"))
            arguments.Add("--include-partial-messages");
    }

    private void Release(CliCleanContextLease? lease, string logDirectory)
    {
        lease?.Dispose();
        try { Directory.Delete(logDirectory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Chat session log folder {Path} was not removed", logDirectory);
        }
    }

    private sealed class SessionLogPaths(string directory) : IRunLogPathProvider
    {
        public string GetRunLogDirectory(string runId) => directory;
        public string GetActiveJobsFile() => Path.Combine(directory, "active-runs.json");
    }
}
