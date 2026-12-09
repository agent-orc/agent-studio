using AgentStudio.Pipeline;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4696: a gate stage without output or CPU progress is stopped after the
/// stall window and classified as a gate environment failure with reason
/// <c>stage-stalled</c>, never as a code verdict. A slow stage that keeps
/// burning CPU or keeps printing runs to its end.
/// </summary>
public sealed class GateStageStallTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gate-stage-stall-" + Guid.NewGuid().ToString("N"));

    public GateStageStallTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
    }

    [Fact]
    public async Task A_stage_without_progress_is_killed_and_classified_as_environment_stage_stalled()
    {
        var runner = Runner(() => new FlatResources());
        var result = await Run(runner, "echo 'Building application...'; sleep 60", TimeSpan.FromMinutes(10));

        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        Assert.Equal(BuildTestGateFailureKind.Environment, result.FailureKind);
        Assert.StartsWith(GateStageStallEvidence.Reason + ":", result.Reason);
        Assert.Contains("sleep 60", result.Reason);
        Assert.Contains("last output: Building application...", result.Reason);
        var process = Assert.Single(result.Processes);
        Assert.NotNull(process.StageStall);
        Assert.True(process.TimedOut);
        Assert.Equal(GateStageStallEvidence.Reason, process.ViolatedBudget!.Name);
        // The stall window, not the 10-minute run budget, ended the stage.
        Assert.Equal(1_000, process.ViolatedBudget.LimitMs);

        // The integration reads it as a gate environment failure, which the
        // gate-environment retry replays for the same reviewed delivery.
        var blocked = MergeIntoDevelopRunner.PreMainGateBlocked(result, result.Reason);
        Assert.Equal(MergeIntoIntegrationOutcome.GateEnvironmentFailure, blocked.Outcome);
        IntegrationGateReceipts.Record(_root, "pre-develop-build-gate", result);
        var log = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_root, "post-steps"), "*.log")));
        var triage = GateFailureTriagePolicy.Classify(log);
        Assert.Equal((GateFailureClasses.Environment, GateEnvironmentKinds.StageStalled), (triage.Class, triage.Kind));
    }

    [Fact]
    public async Task A_slow_silent_stage_whose_cpu_time_keeps_rising_is_not_killed()
    {
        var runner = Runner(() => new BusyResources());
        var result = await Run(runner, "sleep 3", TimeSpan.FromMinutes(10));

        Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict);
        Assert.Null(Assert.Single(result.Processes).StageStall);
    }

    [Fact]
    public void A_stage_that_keeps_printing_is_not_killed_while_its_cpu_is_flat()
    {
        long now = 0;
        var watch = new GateStageStallWatch("print progress", TimeSpan.FromSeconds(1), () => now);
        var flatCpu = Sample(250);
        Assert.Null(watch.Check(flatCpu));

        // The runner test above verifies that a real shell line reaches the watch.
        // Give each line a check near the deadline without relying on process scheduling.
        for (var step = 1; step <= 10; step++)
        {
            now += 900;
            watch.Observe($"step {step}");
            Assert.Null(watch.Check(flatCpu));
        }

        now += 999;
        Assert.Null(watch.Check(flatCpu));
        now++;
        var stall = Assert.IsType<GateStageStallEvidence>(watch.Check(flatCpu));
        Assert.Equal(1_000, stall.StalledMs);
        Assert.Equal(0d, stall.CpuMsInWindow);
        Assert.Equal("step 10", stall.LastOutputLine);
    }

    [Fact]
    public void A_stalled_stage_is_never_a_code_failure_even_after_red_tests()
    {
        var process = new BuildTestGateProcessEvidence
        {
            TimedOut = true,
            FailedTestsObserved = true,
            StandardOutput = "  Failed Product.Tests.Red [12 ms]",
            ViolatedBudget = new(GateStageStallEvidence.Reason, 600_000, 600_100, "verification"),
            StageStall = new GateStageStallEvidence("dotnet test", 600_100, 1200, "  Failed Product.Tests.Red [12 ms]"),
        };

        Assert.Equal(BuildTestGateFailureKind.Environment, BuildTestGateRunner.ClassifyFailure(process));
    }

    [Fact]
    public void The_watch_needs_a_full_window_without_output_or_cpu_share()
    {
        long now = 0;
        var watch = new GateStageStallWatch("ng build", TimeSpan.FromMinutes(10), () => now);
        Assert.Null(watch.Check(Sample(0)));

        // 0.6 % of one core, as on 2 December 2026, is no progress.
        now = 9 * 60_000;
        Assert.Null(watch.Check(Sample(3_240)));
        now = 10 * 60_000;
        var stall = watch.Check(Sample(3_600));
        Assert.NotNull(stall);
        Assert.Equal(600_000, stall!.StalledMs);

        // Unmeasurable CPU never proves a stall.
        var blind = new GateStageStallWatch("ng build", TimeSpan.FromMinutes(10), () => now);
        now += 20 * 60_000;
        Assert.Null(blind.Check(Sample(0, available: false)));

        // 30 s of CPU in the window (5 % of one core) is progress and restarts the window.
        now = 0;
        var busy = new GateStageStallWatch("ng build", TimeSpan.FromMinutes(10), () => now);
        busy.Check(Sample(0));
        now = 8 * 60_000;
        Assert.Null(busy.Check(Sample(30_000)));
        now = 17 * 60_000;
        Assert.Null(busy.Check(Sample(30_100)));
    }

    [Theory]
    [InlineData(new double[] { 496, 480, 510 }, 3600, 1488)]
    [InlineData(new double[] { 120, 130, 140 }, 3600, 1200)]
    [InlineData(new double[] { 1800, 1900, 2000 }, 3600, 3600)]
    [InlineData(new double[] { 496, 480 }, 3600, 3600)]
    public void The_run_budget_follows_the_class_median(double[] recentSeconds, int configuredSeconds, int expectedSeconds)
    {
        var estimate = GateSlotFairnessPolicy.Classify(recentSeconds.Select(TimeSpan.FromSeconds).ToArray());

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds),
            GateClassBudgetPolicy.RunTimeout(TimeSpan.FromSeconds(configuredSeconds), estimate));
    }

    private BuildTestGateRunner Runner(Func<IGateProcessResources> resources)
        => new(NullLogger<BuildTestGateRunner>.Instance, BuildTestMachineGateMode.BypassForHermeticTest,
            Path.Combine(_root, "cache"), _ => resources())
        {
            StageStallWindowForTesting = TimeSpan.FromSeconds(1),
        };

    private Task<BuildTestGateResult> Run(BuildTestGateRunner runner, string command, TimeSpan budget)
        => runner.RunAsync(new BuildTestGateRequest(_root, null, "test", RequireExactSubject: false), null,
            new BuildProfile { BuildCmds = [command] }, PostStepMode.Fail, budget, CancellationToken.None);

    private static GateResourceEvidence Sample(double cpuMs, bool available = true)
        => new(0, cpuMs, 10, 10, 0, 0, 0, 1, available);

    private sealed class FlatResources : IGateProcessResources
    {
        public GateResourceEvidence Sample() => GateStageStallTests.Sample(250);
        public void Dispose() { }
    }

    private sealed class BusyResources : IGateProcessResources
    {
        private double _cpu;
        public GateResourceEvidence Sample() => GateStageStallTests.Sample(_cpu += 1_000);
        public void Dispose() { }
    }
}
