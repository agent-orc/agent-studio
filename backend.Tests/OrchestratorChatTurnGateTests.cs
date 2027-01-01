using AgentStudio.Orchestrator;
using AgentStudio.Runner;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// CH-4 (decision CH-D5 option A): local chat turns are serial per context and
/// run in parallel across contexts up to <c>Orchestrator:ChatMaxConcurrentTurns</c>.
/// The service tests drive <see cref="OrchestratorChatService.SendAsync(string, string, SendOrchestratorChatRequest, string?, OrchestratorContextKey?, CancellationToken)"/>
/// through the real runner and <see cref="CodexOneShot"/> with a fake
/// <c>codex</c> executable that logs when it starts and ends.
/// </summary>
public sealed class OrchestratorChatTurnGateTests : IDisposable
{
    private const string ProjectA = "project-a";
    private const string ProjectB = "project-b";
    private static readonly DateTime QueuedAt = new(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc);
    private static readonly string FixturePath = Path.Combine(
        AppContext.BaseDirectory, "Fixtures", "cli", "codex", "0.166.0", "orchestrator-chat-turn.jsonl");

    private readonly string _root;

    public OrchestratorChatTurnGateTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "atp-chat-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(WatchPath(ProjectA));
        Directory.CreateDirectory(WatchPath(ProjectB));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception exception) { SilentCatch.Note(exception, "test cleanup"); }
    }

    [SkippableFact]
    public async Task Turns_of_different_contexts_run_at_the_same_time()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake codex is a POSIX shell script.");
        var (service, log) = CreateService();

        await Task.WhenAll(
            Send(service, ProjectA, "First question for project a"),
            Send(service, ProjectB, "First question for project b"));

        // Both one-shots started before either ended.
        Assert.Equal(["start", "start", "end", "end"], File.ReadAllLines(log));
    }

    [SkippableFact]
    public async Task Turns_of_one_context_run_one_after_another()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake codex is a POSIX shell script.");
        var (service, log) = CreateService();

        await Task.WhenAll(
            Send(service, ProjectA, "First question"),
            Send(service, ProjectA, "Second question"));

        Assert.Equal(["start", "end", "start", "end"], File.ReadAllLines(log));
    }

    [SkippableFact]
    public async Task Configured_limit_of_one_serializes_different_contexts()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake codex is a POSIX shell script.");
        var (service, log) = CreateService(maxConcurrentTurns: "1");

        await Task.WhenAll(
            Send(service, ProjectA, "Question for project a"),
            Send(service, ProjectB, "Question for project b"));

        Assert.Equal(["start", "end", "start", "end"], File.ReadAllLines(log));
    }

    [Fact]
    public async Task Gate_admits_other_contexts_past_a_busy_one_and_reports_queue_positions()
    {
        var gate = new OrchestratorChatTurnGate(2);
        var a1 = await gate.EnterAsync("project:a", QueuedAt, CancellationToken.None);
        var a2 = gate.EnterAsync("project:a", QueuedAt.AddSeconds(1), CancellationToken.None);
        Assert.False(a2.IsCompleted);

        // The waiting turn of context a does not hold back context b.
        var b1 = await gate.EnterAsync("task:a/A-1", QueuedAt.AddSeconds(2), CancellationToken.None);
        var c1 = gate.EnterAsync("workbench:a/W-1", QueuedAt.AddSeconds(3), CancellationToken.None);
        Assert.False(c1.IsCompleted);
        Assert.Equal(2, gate.RunningCount);

        var queuedA = gate.GetStatus("a", "project:a")!;
        Assert.Equal("queued", queuedA.State);
        Assert.Equal(OrchestratorChatTurnGate.LocalRunnerId, queuedA.RunnerId);
        Assert.Equal(1, queuedA.QueuePosition);
        Assert.Equal(QueuedAt.AddSeconds(1), queuedA.QueuedAt);
        Assert.Contains("running turn of this chat", queuedA.Reason);
        var queuedC = gate.GetStatus("a", "workbench:a/W-1")!;
        Assert.Equal(2, queuedC.QueuePosition);
        Assert.Contains("All 2 chat slots", queuedC.Reason);
        var runningB = gate.GetStatus("a", "task:a/A-1")!;
        Assert.Equal("running", runningB.State);
        Assert.Null(runningB.QueuePosition);
        Assert.Null(gate.GetStatus("a", "task:a/A-2"));

        // Releasing context a admits its own next turn, not the later context.
        a1.Dispose();
        var a2Lease = await a2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(c1.IsCompleted);
        Assert.Equal(1, gate.GetStatus("a", "workbench:a/W-1")!.QueuePosition);

        // A double release does not free a second slot.
        a1.Dispose();
        Assert.False(c1.IsCompleted);

        b1.Dispose();
        using var c1Lease = await c1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, gate.WaitingCount);
        a2Lease.Dispose();
        Assert.Equal(1, gate.RunningCount);
    }

    [Fact]
    public async Task Cancelled_wait_leaves_the_queue_without_taking_a_slot()
    {
        var gate = new OrchestratorChatTurnGate(1);
        var first = await gate.EnterAsync("project:a", QueuedAt, CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var waiting = gate.EnterAsync("project:b", QueuedAt, cancel.Token);
        var next = gate.EnterAsync("project:c", QueuedAt, CancellationToken.None);
        Assert.Equal(2, gate.GetStatus("c", "project:c")!.QueuePosition);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(1, gate.GetStatus("c", "project:c")!.QueuePosition);

        first.Dispose();
        using var nextLease = await next.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, gate.RunningCount);
        Assert.Equal(0, gate.WaitingCount);
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData("3", 3)]
    [InlineData("0", 2)]
    [InlineData("-1", 2)]
    public void Limit_reads_Orchestrator_ChatMaxConcurrentTurns_with_default_two(string? configured, int expected)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [OrchestratorChatTurnGate.MaxConcurrentTurnsKey] = configured,
            })
            .AddInMemoryCollection(ChatModelTestSettings.GptOnly).Build();

        Assert.Equal(expected, new OrchestratorChatTurnGate(config).MaxConcurrentTurns);
    }

    [Fact]
    public void A_send_without_context_uses_the_canonical_project_context()
    {
        Assert.Equal("project:demo", OrchestratorChatTurnGate.ContextKeyFor("demo", null));
        Assert.Equal("task:demo/D-1", OrchestratorChatTurnGate.ContextKeyFor("demo", "task:demo/D-1"));
    }

    private Task<OrchestratorChatTurn> Send(OrchestratorChatService service, string project, string text)
    {
        Assert.True(OrchestratorContextKey.TryParse("project:" + project, out var context));
        return service.SendAsync(project, WatchPath(project),
            new SendOrchestratorChatRequest(text, null), null, context, CancellationToken.None);
    }

    private string WatchPath(string project) => Path.Combine(_root, "projects", project);

    private (OrchestratorChatService Service, string Log) CreateService(string? maxConcurrentTurns = null)
    {
        var log = Path.Combine(_root, "one-shot.log");
        var codex = Path.Combine(_root, "fake-codex.sh");
        File.WriteAllText(codex, $"""
            #!/usr/bin/env bash
            cat > /dev/null
            echo start >> '{log}'
            sleep 1.5
            echo end >> '{log}'
            cat '{FixturePath}'

            """.Replace("\r\n", "\n"));
        File.SetUnixFileMode(codex, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["CodexCli:Path"] = codex,
                ["WatchPaths:0:Name"] = ProjectA,
                ["WatchPaths:0:Path"] = WatchPath(ProjectA),
                ["WatchPaths:0:RootPath"] = WatchPath(ProjectA),
                ["WatchPaths:1:Name"] = ProjectB,
                ["WatchPaths:1:Path"] = WatchPath(ProjectB),
                ["WatchPaths:1:RootPath"] = WatchPath(ProjectB),
                [OrchestratorChatTurnGate.MaxConcurrentTurnsKey] = maxConcurrentTurns,
            })
            .AddInMemoryCollection(ChatModelTestSettings.GptOnly).Build();
        var sessionStore = new GlobalOrchestratorSessionStore(config, NullLogger<GlobalOrchestratorSessionStore>.Instance);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new AgentStudio.Review.SummaryGenerationService(
                NullLogger<AgentStudio.Review.SummaryGenerationService>.Instance, config));
        var parsers = new CliUsageParserRegistry([new CodexUsageParser()]);
        var models = new CliModelRegistry();
        var runner = new OrchestratorRunner(NullLogger<OrchestratorRunner>.Instance, parsers, models,
            new CliOneShotRegistry([new CodexOneShot(config, NullLogger<CodexOneShot>.Instance, parsers, models)]));
        var bootstrap = new GlobalOrchestratorBootstrap(NullLogger<GlobalOrchestratorBootstrap>.Instance,
            sessionStore, runner, scanner, config);
        var chat = new OrchestratorChat(NullLogger<OrchestratorChat>.Instance);
        var service = new OrchestratorChatService(TokenTestServices.Pricing(), chat, runner, sessionStore,
            bootstrap, scanner, config, NullLogger<OrchestratorChatService>.Instance,
            turnGate: new OrchestratorChatTurnGate(config));
        return (service, log);
    }
}
