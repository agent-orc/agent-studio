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

        var three = Lanes(parallelism: 3, cores: 3);
        var first = three.TryAcquire(startable: 3)!;
        var second = three.TryAcquire(startable: 2)!;
        Assert.Equal(2, first.Cores);
        Assert.Equal(1, second.Cores);
        Assert.Null(three.TryAcquire(startable: 1));
        three.Release(second);
        var third = three.TryAcquire(startable: 1)!;
        Assert.Equal(1, third.Cores);
        three.Release(third);
        three.Release(first);
        Assert.Equal(3, three.FreeCores);

        // A build alone gets the whole envelope instead of the frozen cap of 2.
        var alone = Lanes(parallelism: 1, cores: 3);
        var only = alone.TryAcquire(startable: 1)!;
        Assert.Equal(3, only.Cores);
        Assert.Equal(ReviewToolStepLanes.AttemptPortCount, only.PortCount);
        Assert.Equal("/tmp/rv-test/c0", only.TempPath);
    }

    [Fact]
    public async Task Three_independent_steps_share_three_cores_and_all_complete()
    {
        var lanes = Lanes(parallelism: 3, cores: 3);
        var gate = new object();
        var heldCores = 0;
        var shares = new int[3];

        await ReviewToolStepScheduler.RunAsync([0, 1, 2], [[], [], []], lanes,
            async (unit, lane, _) =>
            {
                lock (gate)
                {
                    shares[unit] = lane.Cores;
                    heldCores += lane.Cores;
                    Assert.InRange(heldCores, 1, 3);
                }
                await Task.Yield();
                lock (gate) heldCores -= lane.Cores;
            }, CancellationToken.None);

        Assert.Equal(2, shares[0]);
        Assert.Equal(1, shares[1]);
        Assert.InRange(shares[2], 1, 3);
        Assert.Equal(0, heldCores);
        Assert.Equal(3, lanes.FreeCores);
        Assert.Equal(3, lanes.FreeLanes);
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
    public void Repository_plan_filters_stay_in_single_units()
    {
        var plan = ReviewToolStepDependencies.Mark(ReviewToolStepDependenciesTests.RepositoryPlan(), _ => null)
            .Where(command => command.ExecutionKind == ReviewCommandKinds.Tool).ToArray();
        var dependencies = ReviewToolStepDependencies.Resolve(plan);

        var units = ReviewTestRunMerge.Units(plan, dependencies, _ => false);

        Assert.All(units, unit => Assert.Single(unit));
        Assert.Equal(plan.Select(command => command.StepId), units.Select(unit => unit[0].StepId));
        Assert.Null(ReviewTestRunMerge.Combine(plan.Where(command => command.StepId is "verify-5" or "verify-7").ToArray()));
    }

    [Fact]
    public void Simple_filters_of_one_project_form_one_unit_with_a_combined_filter()
    {
        var plan = new[]
        {
            ReviewToolStepDependenciesTests.Shell("a", "build-tests",
                ReviewToolStepDependenciesTests.Test("Api.Tests.csproj", "FullyQualifiedName~A")) with { DependsOn = [] },
            ReviewToolStepDependenciesTests.Shell("b", "build-tests",
                ReviewToolStepDependenciesTests.Test("Api.Tests.csproj", "FullyQualifiedName=B.Works")) with { DependsOn = [] },
        };
        var dependencies = ReviewToolStepDependencies.Resolve(plan);

        var unit = Assert.Single(ReviewTestRunMerge.Units(plan, dependencies, _ => false));
        var combined = ReviewTestRunMerge.Combine(unit)!;
        Assert.Equal("a+b", combined.StepId);
        const string filter = "(FullyQualifiedName~A)|(FullyQualifiedName=B.Works)";
        Assert.Equal(filter, ReviewRequiredTestPolicy.Filter(combined.Arguments));
        Assert.Equal(filter, combined.RequiredTests!.Filter);
        Assert.All(ReviewTestRunMerge.Units(plan, dependencies, command => command.StepId == "b"),
            unit => Assert.Single(unit));
        var unmarked = plan.Select(command => command with { DependsOn = null }).ToArray();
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
    public void Combined_pass_requires_evidence_for_the_full_original_filter()
    {
        var run = new ReviewTestRunEvidenceDto("x", "h", "t", new string('a', 64),
        [
            new("Api.Tests.Architecture.LayerTests", "Api.Tests.Architecture.LayerTests.DisplayName (count: 2)", "Passed")
            {
                FilterFullyQualifiedName = "Api.Tests.Architecture.LayerTests.Holds",
            },
            new("Api.Tests.OtherTests", "Api.Tests.OtherTests.DisplayLabel", "Passed"),
        ], null);

        bool Evidenced(string filter) => ReviewTestRunMerge.Evidenced(
            ReviewToolStepDependenciesTests.Shell("step", "build-tests",
                ReviewToolStepDependenciesTests.Test("Api.Tests.csproj", filter)), run);

        Assert.True(Evidenced("FullyQualifiedName~.architecture."));
        Assert.True(Evidenced("FullyQualifiedName=Api.Tests.Architecture.LayerTests.Holds"));
        Assert.False(Evidenced("FullyQualifiedName~.Architecture.&FullyQualifiedName~Missing"));
        Assert.False(Evidenced("FullyQualifiedName~.Architecture.&FullyQualifiedName!~LayerTests"));
        Assert.False(Evidenced("(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard)"));
        Assert.False(Evidenced("Category=Guard"));
        Assert.False(Evidenced("FullyQualifiedName~label"));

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
