using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>AGT-4654: concurrent review tool steps inside one attempt's envelope.</summary>
public sealed class ReviewToolStepSchedulerTests
{
    private const int PortBase = 24800;

    private static ReviewToolStepLanes Lanes(int parallelism, int cores)
        => new(parallelism, cores, PortBase, index => $"/tmp/rv-test/c{index}");

    /// <summary>
    /// Guard: two tool steps that run at the same time never share a port
    /// range or a temp path, never leave the attempt's leased port range, and
    /// never hold more cores together than the envelope.
    /// </summary>
    [Theory]
    [InlineData(4, 3)]
    [InlineData(3, 3)]
    [InlineData(4, 8)]
    [InlineData(2, 8)]
    [InlineData(1, 3)]
    [Trait("Category", "Guard")]
    public async Task Concurrent_steps_never_share_a_port_range_or_temp_path(int parallelism, int cores)
    {
        var lanes = Lanes(parallelism, cores);
        var held = new List<ReviewToolStepLane>();
        var overlaps = 0;
        var gate = new object();
        var units = Enumerable.Range(0, 9).ToArray();

        await ReviewToolStepScheduler.RunAsync(units, units.Select(_ => (IReadOnlyCollection<int>)[]).ToArray(), lanes,
            async (_, lane, _) =>
            {
                lock (gate)
                {
                    foreach (var other in held)
                        Assert.False(lane.SharesResourcesWith(other), $"lane {lane} overlaps {other}");
                    Assert.InRange(lane.PortBase, PortBase, PortBase + ReviewToolStepLanes.AttemptPortCount - 1);
                    Assert.InRange(lane.PortEnd, PortBase, PortBase + ReviewToolStepLanes.AttemptPortCount - 1);
                    held.Add(lane);
                    Assert.True(held.Sum(item => item.Cores) <= cores);
                    if (held.Count > 1) overlaps++;
                }
                await Task.Delay(30);
                lock (gate) held.Remove(lane);
            }, CancellationToken.None);

        Assert.Equal(lanes.Cores, lanes.FreeCores);
        Assert.Equal(lanes.LaneCount, lanes.FreeLanes);
        if (lanes.LaneCount > 1) Assert.True(overlaps > 0);
    }

    [Fact]
    public void Lanes_follow_the_envelope_and_give_the_first_ready_step_the_most_cores()
    {
        var lanes = Lanes(parallelism: 3, cores: 6);
        Assert.Equal(3, lanes.LaneCount);
        Assert.Equal(2, lanes.PortCount);

        var build = lanes.TryAcquire(startable: 3)!;
        var frontend = lanes.TryAcquire(startable: 2)!;
        var lint = lanes.TryAcquire(startable: 1)!;

        Assert.Equal(4, build.Cores);
        Assert.Equal(1, frontend.Cores);
        Assert.Equal(1, lint.Cores);
        Assert.Null(lanes.TryAcquire(startable: 1));

        lanes.Release(frontend);
        lanes.Release(lint);
        var tests = lanes.TryAcquire(startable: 1)!;
        Assert.Equal(2, tests.Cores);

        // A build alone gets the whole envelope instead of the frozen cap of 2.
        var alone = Lanes(parallelism: 1, cores: 3);
        var only = alone.TryAcquire(startable: 1)!;
        Assert.Equal(3, only.Cores);
        Assert.Equal(ReviewToolStepLanes.AttemptPortCount, only.PortCount);
        Assert.Equal("/tmp/rv-test/c0", only.TempPath);
    }

    [Fact]
    public async Task One_lane_is_the_serial_loop_and_dependencies_hold()
    {
        var order = new List<int>();
        var lanes = Lanes(parallelism: 1, cores: 3);
        await ReviewToolStepScheduler.RunAsync([0, 1, 2, 3], [[], [], [], []], lanes,
            async (unit, _, _) => { lock (order) order.Add(unit); await Task.Yield(); }, CancellationToken.None);
        Assert.Equal([0, 1, 2, 3], order);

        var finished = new HashSet<int>();
        await ReviewToolStepScheduler.RunAsync([0, 1, 2, 3], [[], [], [0, 1], [2]], Lanes(4, 8),
            async (unit, _, _) =>
            {
                lock (finished)
                {
                    if (unit == 2) Assert.Superset(new HashSet<int> { 0, 1 }, finished);
                    if (unit == 3) Assert.Contains(2, finished);
                }
                await Task.Delay(unit == 0 ? 40 : 5);
                lock (finished) finished.Add(unit);
            }, CancellationToken.None);
        Assert.Equal(4, finished.Count);
    }

    [Fact]
    public async Task First_failure_stops_new_steps_cancels_running_ones_and_is_the_only_exception()
    {
        var started = new List<int>();
        var cancelled = 0;
        var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(() =>
            ReviewToolStepScheduler.RunAsync([0, 1, 2], [[], [], [0, 1]], Lanes(2, 4),
                async (unit, _, ct) =>
                {
                    lock (started) started.Add(unit);
                    if (unit == 0)
                    {
                        await Task.Delay(20, CancellationToken.None);
                        throw new ReviewInfrastructureException("ToolUnavailable", "boom");
                    }
                    try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
                    catch (OperationCanceledException) { Interlocked.Increment(ref cancelled); throw; }
                }, CancellationToken.None));

        Assert.Equal("ToolUnavailable", failure.Classification);
        Assert.DoesNotContain(2, started);
        Assert.Equal(1, cancelled);
    }

    [Fact]
    public async Task A_turn_is_given_up_only_around_the_step_process()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var first = new ReviewToolStepTurn(gate);
        var second = new ReviewToolStepTurn(gate);
        await first.EnterAsync(CancellationToken.None);

        var waiting = second.EnterAsync(CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        var released = new TaskCompletionSource();
        var outside = first.OutsideAsync(async () => { await released.Task; return 1; });
        await waiting;
        Assert.True(second.Held);
        Assert.False(first.Held);

        second.Exit();
        released.SetResult();
        Assert.Equal(1, await outside);
        Assert.True(first.Held);
        first.Exit();
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public void Focused_runs_of_one_project_form_one_unit_with_a_combined_filter()
    {
        var plan = ReviewToolStepDependencies.Mark(ReviewToolStepDependenciesTests.RepositoryPlan(), _ => null)
            .Where(command => command.ExecutionKind == ReviewCommandKinds.Tool).ToArray();
        var dependencies = ReviewToolStepDependencies.Resolve(plan);

        var units = ReviewTestRunMerge.Units(plan, dependencies, _ => false);

        var backend = Assert.Single(units, unit => unit.Count > 1);
        Assert.Equal(["verify-5", "verify-7"], backend.Select(command => command.StepId));
        var combined = ReviewTestRunMerge.Combine(backend)!;
        Assert.Equal("verify-5+verify-7", combined.StepId);
        var filter = ReviewRequiredTestPolicy.Filter(combined.Arguments);
        Assert.Equal(
            "((Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard|Category=ReviewBase))|" +
            "(((Category!=MachineBound)&(FullyQualifiedName~PersonaEndpointsTests))&(Category!=Guard&FullyQualifiedName!~.Architecture.&Category!=ReviewBase))",
            filter);
        Assert.Equal(filter, combined.RequiredTests!.Filter);
        Assert.Contains("backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter", combined.Arguments[1]);

        // A step reused from an earlier attempt, or an unmarked plan, is never combined.
        Assert.All(ReviewTestRunMerge.Units(plan, dependencies, command => command.StepId == "verify-7"),
            unit => Assert.Single(unit));
        var unmarked = ReviewToolStepDependenciesTests.RepositoryPlan()
            .Where(command => command.ExecutionKind == ReviewCommandKinds.Tool).ToArray();
        Assert.All(ReviewTestRunMerge.Units(unmarked, ReviewToolStepDependencies.Resolve(unmarked), _ => false),
            unit => Assert.Single(unit));
    }

    [Fact]
    public void Steps_with_different_other_dependencies_are_not_combined()
    {
        var plan = new[]
        {
            ReviewToolStepDependenciesTests.Shell("build", "build-tests", "dotnet build app.sln") with { DependsOn = [] },
            ReviewToolStepDependenciesTests.Shell("a", "build-tests",
                ReviewToolStepDependenciesTests.Test("Api.Tests.csproj", "FullyQualifiedName~A")) with { DependsOn = ["build"] },
            ReviewToolStepDependenciesTests.Shell("seed", "build-tests", "git status") with { DependsOn = ["build", "a"] },
            ReviewToolStepDependenciesTests.Shell("b", "build-tests",
                ReviewToolStepDependenciesTests.Test("Api.Tests.csproj", "FullyQualifiedName~B")) with { DependsOn = ["build", "a", "seed"] },
        };

        var units = ReviewTestRunMerge.Units(plan, ReviewToolStepDependencies.Resolve(plan), _ => false);

        Assert.All(units, unit => Assert.Single(unit));
    }

    [Fact]
    public void Combined_pass_is_attributed_only_to_steps_whose_own_name_conditions_ran()
    {
        var guard = ReviewToolStepDependenciesTests.Shell("verify-5", "build-tests", ReviewToolStepDependenciesTests.Test(
            "Api.Tests.csproj", "(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard)"));
        var focused = ReviewToolStepDependenciesTests.Shell("verify-7", "build-tests", ReviewToolStepDependenciesTests.Test(
            "Api.Tests.csproj", "(Category!=MachineBound)&(FullyQualifiedName~PersonaEndpointsTests)&(FullyQualifiedName!~.Architecture.)"));
        var categoryOnly = ReviewToolStepDependenciesTests.Shell("verify-9", "build-tests", ReviewToolStepDependenciesTests.Test(
            "Api.Tests.csproj", "Category=ReviewBase"));
        var run = new ReviewTestRunEvidenceDto("x", "h", "t", new string('a', 64),
        [
            new("Api.Tests.Architecture.LayerTests", "Api.Tests.Architecture.LayerTests.Holds", "Passed"),
            new("Api.Tests.OtherTests", "Api.Tests.OtherTests.Works", "Passed"),
        ], null);

        Assert.True(ReviewTestRunMerge.Evidenced(guard, run));
        Assert.False(ReviewTestRunMerge.Evidenced(focused, run));
        Assert.False(ReviewTestRunMerge.Evidenced(categoryOnly, run));
        Assert.True(ReviewTestRunMerge.Evidenced(focused, run with
        {
            Cases = [new("Api.Tests.PersonaEndpointsTests", "Api.Tests.PersonaEndpointsTests.Lists(count: 2)", "Passed")],
        }));

        var completed = new ProcessResult(0, "", "") { ReviewTestRun = run };
        Assert.True(ReviewTestRunMerge.CleanPass(completed, signal: null));
        Assert.False(ReviewTestRunMerge.CleanPass(completed, "timeout"));
        Assert.False(ReviewTestRunMerge.CleanPass(completed with { ExitCode = 1 }, null));
        Assert.False(ReviewTestRunMerge.CleanPass(new ProcessResult(0, "", "")
            { ReviewTestRun = run with { IncompleteReason = "The test host did not complete." } }, null));
    }

    [Fact]
    public void Filters_the_shell_would_expand_are_never_combined()
    {
        var a = ReviewToolStepDependenciesTests.Shell("a", "build-tests",
            ReviewToolStepDependenciesTests.Test("Api.Tests.csproj", "FullyQualifiedName~A"));
        var b = ReviewToolStepDependenciesTests.Shell("b", "build-tests",
            ReviewToolStepDependenciesTests.Test("Api.Tests.csproj", "FullyQualifiedName~$HOME"));
        var other = ReviewToolStepDependenciesTests.Shell("c", "build-tests",
            ReviewToolStepDependenciesTests.Test("Other.Tests.csproj", "FullyQualifiedName~C"));

        Assert.Null(ReviewTestRunMerge.Combine([a, b]));
        Assert.Null(ReviewTestRunMerge.Combine([a, other]));
        Assert.NotNull(ReviewTestRunMerge.Combine([a, a with { StepId = "a2" }]));
    }
}
