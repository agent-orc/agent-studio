using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3423: the transport classifies a gate from its project's recent gate
/// history, sends the class to the worker, records the slot hold, and shows
/// which slot runs what and why a gate waits.
/// </summary>
public sealed class GateSlotFairnessTransportTests : IDisposable
{
    private static readonly string Sha = new('1', 40);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gate-fairness-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2026-11-02T08:00:00Z"));

    [Fact]
    public async Task Short_project_history_reaches_the_worker_and_the_slot_board()
    {
        var slots = new GateSlotUsageTracker(clock: _clock);
        var history = new GateDurationHistory(Path.Combine(_root, "history.json"));
        var sent = new List<GateDurationClass>();
        GateSlotBoard? waitingBoard = null;
        GateSlotBoard? runningBoard = null;
        Task Run(string fileName, IReadOnlyList<string> args, string cwd, TimeSpan timeout,
            CancellationToken ct, Action<string>? output)
        {
            if (fileName == "scp" && args[^2] == "request.json")
            {
                var invocation = JsonSerializer.Deserialize<RemoteGateInvocation>(
                    File.ReadAllText(Path.Combine(cwd, "request.json")), RemoteBuildTestGateRunner.Json)!;
                sent.Add(invocation.Request.DurationClass);
            }
            else if (fileName == "scp" && args[^1] == "response.json")
            {
                var runId = Path.GetFileName(cwd);
                File.WriteAllText(Path.Combine(cwd, "response.json"), JsonSerializer.Serialize(
                    new RemoteGateResponse(1, runId, new string('0', 64), Passed()), RemoteBuildTestGateRunner.Json));
            }
            else if (fileName == "ssh" && args[^1].Contains(RemoteGateWorker.SourceProbePrefix, StringComparison.Ordinal))
            {
                output?.Invoke("CACHE_WARM");
                output?.Invoke("CACHE_WAIT_MS 37");
                output?.Invoke("CACHE_VALIDATION_MS 13");
            }
            else if (fileName == "ssh" && args[^1].Contains("--remote-build-test-gate-worker", StringComparison.Ordinal))
            {
                var runId = Path.GetFileName(cwd);
                output?.Invoke($"REMOTE_GATE_WAITING {runId} 2/2");
                waitingBoard = slots.Board();
                output?.Invoke($"REMOTE_GATE_SLOT {runId} 1/2");
                runningBoard = slots.Board();
                _clock.Advance(TimeSpan.FromMinutes(2));
            }
            return Task.CompletedTask;
        }
        var transport = Transport(Run, slots, history);

        for (var gate = 0; gate < GateSlotFairnessPolicy.MinimumSamples + 1; gate++)
        {
            var result = await transport.RunAsync(new BuildTestGateRequest(_root, Sha, "integration-gate")
                { Project = "ai-patterns" }, [], null, PostStepMode.Fail, TimeSpan.FromMinutes(30), CancellationToken.None);
            Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict);
            Assert.Equal(37, result.StageDurationsMs["sourceLockWait"]);
            Assert.Equal(13, result.StageDurationsMs["sourceValidation"]);
        }

        Assert.Equal([GateDurationClass.Long, GateDurationClass.Long, GateDurationClass.Long, GateDurationClass.Short], sent);
        var waiter = Assert.Single(waitingBoard!.Waiting);
        Assert.Equal(("ai-patterns", GateDurationClass.Short, "All 2 slots are busy."),
            (waiter.Project, waiter.DurationClass, waiter.Reason));
        Assert.Equal(1, runningBoard!.ShortSlot);
        Assert.Empty(runningBoard.Waiting);
        var held = runningBoard.Slots[1];
        Assert.Equal(("ai-patterns", GateDurationClass.Short, true), (held.Project, held.DurationClass, held.ShortSlot));
        Assert.Null(runningBoard.Slots[0].Project);
        Assert.Empty(slots.Board().Waiting);
        Assert.All(slots.Board().Slots, slot => Assert.Null(slot.Project));
        var reopened = new GateDurationHistory(Path.Combine(_root, "history.json")).Estimate("ai-patterns");
        Assert.Equal((GateDurationClass.Short, TimeSpan.FromMinutes(2), 4), (reopened.Class, reopened.Median, reopened.Samples));
    }

    [Fact]
    public void Long_gate_on_the_board_explains_the_kept_short_slot()
    {
        var slots = new GateSlotUsageTracker(clock: _clock);
        slots.Configure(5);
        slots.Queued("run-long", "agent-studio", "build-test", GateDurationClass.Long);
        slots.RemoteWaiting("run-long", 4, 5);
        _clock.Advance(TimeSpan.FromMinutes(30));

        var waiter = Assert.Single(slots.Board().Waiting);

        Assert.Equal("All 4 shared slots are busy; slot 4 is kept for short gates and opens to this long gate in 15 min.",
            waiter.Reason);
    }

    [Fact]
    public async Task Run_budget_and_worker_deadline_follow_the_duration_class()
    {
        var slots = new GateSlotUsageTracker(clock: _clock);
        var history = new GateDurationHistory(Path.Combine(_root, "history.json"));
        var sent = new List<RemoteGateInvocation>();
        var commands = new List<string>();
        Task Run(string fileName, IReadOnlyList<string> args, string cwd, TimeSpan timeout,
            CancellationToken ct, Action<string>? output)
        {
            if (fileName == "scp" && args[^2] == "request.json")
                sent.Add(JsonSerializer.Deserialize<RemoteGateInvocation>(
                    File.ReadAllText(Path.Combine(cwd, "request.json")), RemoteBuildTestGateRunner.Json)!);
            else if (fileName == "scp" && args[^1] == "response.json")
                File.WriteAllText(Path.Combine(cwd, "response.json"), JsonSerializer.Serialize(
                    new RemoteGateResponse(1, Path.GetFileName(cwd), new string('0', 64), Passed()), RemoteBuildTestGateRunner.Json));
            else if (fileName == "ssh" && args[^1].Contains(RemoteGateWorker.SourceProbePrefix, StringComparison.Ordinal))
                output?.Invoke("CACHE_WARM");
            else if (fileName == "ssh" && args[^1].Contains("--remote-build-test-gate-worker", StringComparison.Ordinal))
                commands.Add(args[^1]);
            return Task.CompletedTask;
        }
        var transport = Transport(Run, slots, history);
        var request = new BuildTestGateRequest(_root, Sha, "merge-into-develop-train-compile")
            { Project = "ai-patterns", RequiredTestLevel = TestExecutionLevels.CompileOnly };

        // No class median yet: the configured budget applies.
        var unmeasured = await transport.RunAsync(request, [], null, PostStepMode.Fail,
            TimeSpan.FromHours(1), CancellationToken.None);
        foreach (var seconds in new[] { 496d, 480d, 510d })
            history.Record(GateClassBudgetPolicy.ClassKey("ai-patterns", request), TimeSpan.FromSeconds(seconds));
        var measured = await transport.RunAsync(request, [], null, PostStepMode.Fail,
            TimeSpan.FromHours(1), CancellationToken.None);

        Assert.Equal(BuildTestGateVerdict.Ok, unmeasured.Verdict);
        Assert.Equal(BuildTestGateVerdict.Ok, measured.Verdict);
        Assert.Equal([3600, 1488], sent.Select(invocation => invocation.TimeoutSeconds).ToArray());
        Assert.Null(sent[0].Request.EstimatedDurationSeconds);
        Assert.Equal(496, sent[1].Request.EstimatedDurationSeconds);
        // The worker deadline holds the queue wait and the run, both now from the class budget.
        Assert.Equal(2 * (3600 - 1488), sent[0].OverallTimeoutSeconds - sent[1].OverallTimeoutSeconds);
        // AGT-5317: the outer limit follows the worker deadline plus two minutes.
        Assert.Contains($" --kill-after=20s {sent[0].OverallTimeoutSeconds + 120}s ", commands[0]);
        Assert.Contains($" --kill-after=20s {sent[1].OverallTimeoutSeconds + 120}s ", commands[1]);
        Assert.True(sent[1].OverallTimeoutSeconds < 13647 / 2);
        // A full suite of the same project keeps its own class and budget.
        Assert.Null(history.Estimate(GateClassBudgetPolicy.ClassKey("ai-patterns",
            request with { Executor = "merge-into-develop-build-gate", RequiredTestLevel = null })).Median);
    }

    [Fact]
    public async Task A_gate_past_its_class_budget_shows_its_stage_on_the_integration_queue()
    {
        var slots = new GateSlotUsageTracker(clock: _clock);
        var history = new GateDurationHistory(Path.Combine(_root, "history.json"));
        var board = new DeliveryIntegrationQueueBoard(_clock, slots);
        board.Publish("ai-patterns", [
            new DeliveryIntegrationQueueRow("AGT-1", DeliveryIntegrationQueueBoard.CompilingTrain(23), _clock.GetUtcNow()),
            new DeliveryIntegrationQueueRow("AGT-2", DeliveryIntegrationQueueBoard.Waiting, _clock.GetUtcNow()),
        ]);
        var request = new BuildTestGateRequest(_root, Sha, "merge-into-develop-train-compile")
            { Project = "ai-patterns", RequiredTestLevel = TestExecutionLevels.CompileOnly };
        foreach (var seconds in new[] { 496d, 480d, 510d })
            history.Record(GateClassBudgetPolicy.ClassKey("ai-patterns", request), TimeSpan.FromSeconds(seconds));
        string? inside = null;
        string? past = null;
        string? waiting = null;
        Task Run(string fileName, IReadOnlyList<string> args, string cwd, TimeSpan timeout,
            CancellationToken ct, Action<string>? output)
        {
            if (fileName == "scp" && args[^1] == "response.json")
                File.WriteAllText(Path.Combine(cwd, "response.json"), JsonSerializer.Serialize(
                    new RemoteGateResponse(1, Path.GetFileName(cwd), new string('0', 64), Passed()), RemoteBuildTestGateRunner.Json));
            else if (fileName == "ssh" && args[^1].Contains(RemoteGateWorker.SourceProbePrefix, StringComparison.Ordinal))
                output?.Invoke("CACHE_WARM");
            else if (fileName == "ssh" && args[^1].Contains("--remote-build-test-gate-worker", StringComparison.Ordinal))
            {
                var runId = Path.GetFileName(cwd);
                output?.Invoke($"REMOTE_GATE_SLOT {runId} 0/2");
                output?.Invoke($"REMOTE_GATE_STAGE {runId} bash scripts/npm-frontend.sh run build");
                _clock.Advance(TimeSpan.FromMinutes(20));
                inside = board.Read()["ai-patterns"][0].Activity;
                _clock.Advance(TimeSpan.FromMinutes(41));
                past = board.Read()["ai-patterns"][0].Activity;
                waiting = board.PositionOf("ai-patterns", "AGT-2")!.Describe();
            }
            return Task.CompletedTask;
        }

        var result = await Transport(Run, slots, history).RunAsync(request, [], null, PostStepMode.Fail,
            TimeSpan.FromHours(1), CancellationToken.None);

        Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict);
        Assert.Equal("compiling the combined tree of 23 cards", inside);
        Assert.Equal("compiling the combined tree of 23 cards; gate running longer than usual "
            + "(bash scripts/npm-frontend.sh run build, 61 min)", past);
        Assert.Contains("gate running longer than usual (bash scripts/npm-frontend.sh run build, 61 min)", waiting);
        // The run ended: the lane reads as before.
        Assert.Equal("compiling the combined tree of 23 cards", board.Read()["ai-patterns"][0].Activity);
    }

    private RemoteGateTransport Transport(
        Func<string, IReadOnlyList<string>, string, TimeSpan, CancellationToken, Action<string>?, Task> run,
        GateSlotUsageTracker slots, GateDurationHistory history)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RemoteGate:SshHost"] = "gate-a",
            ["RemoteGate:WorkerPath"] = "/opt/gate/worker.dll",
            ["RemoteGate:Root"] = "/srv/gates",
            ["RemoteGate:GateSlots"] = "2",
        }).Build();
        var registry = new RemoteGateRunRegistry(Path.Combine(_root, "runs"), _clock, new string('a', 32), new string('b', 32));
        return new RemoteGateTransport(configuration, NullLogger<RemoteGateTransport>.Instance,
            _clock, Path.Combine(_root, "local"), _ => { }, slots, runProcess: run, runRegistry: registry,
            ownerIsAlive: _ => true, durations: history);
    }

    private static BuildTestGateResult Passed() => new(BuildTestGateVerdict.Ok, 0, 1, "", "passed", true, false)
    {
        ExpectedSha = Sha, TestedSha = Sha, GateId = PipelineCatalogue.BuildTestGateStepId,
    };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
