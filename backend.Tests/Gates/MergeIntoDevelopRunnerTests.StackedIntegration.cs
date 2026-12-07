using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class MergeIntoDevelopRunnerTests
{
    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Stacked_queue_gates_exact_candidates_in_parallel_and_publishes_in_order(
        bool secondFails, bool thirdConflicts)
    {
        var fixture = SeedStackedQueue(thirdConflicts);
        var gates = new StackedGateProbe();
        var runner = NewStackedRunner(fixture, gates);
        var (queue, release) = StartStackedQueue(runner);
        var pending = fixture.Deliveries.Select(request => queue.EnqueueAsync(request)).ToArray();
        release.SetResult();

        var initial = new List<StackedGateCall>();
        for (var index = 0; index < (thirdConflicts ? 2 : 4); index++)
        {
            var call = await gates.NextAsync();
            Assert.Equal(fixture.Deliveries[index].JobId, call.Request.JobId);
            Assert.Equal(index == 0 ? fixture.Base : initial[^1].Request.ExpectedSha,
                fixture.Git.GetFirstParent(fixture.Repo, call.Request.ExpectedSha!));
            Assert.True(call.Request.StackedIntegration);
            Assert.True(call.Request.RequireExactSubject);
            initial.Add(call);
        }

        // Even a green suffix cannot advance develop ahead of the first gate.
        for (var index = initial.Count - 1; index > 0; index--)
            initial[index].Complete(passed: !(secondFails && index == 1));
        Assert.Equal(fixture.Base, RemoteSha(fixture.Remote, "develop"));
        Assert.All(pending, result => Assert.False(result.IsCompleted));
        initial[0].Complete();

        var first = await pending[0].WaitAsync(TimeSpan.FromSeconds(30));
        var second = await pending[1].WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(initial[0].Request.ExpectedSha, first.MergedSha);
        Assert.Equal(secondFails ? MergeIntoIntegrationOutcome.GateFailed : MergeIntoIntegrationOutcome.Merged,
            second.Outcome);
        if (secondFails)
        {
            var receipt = IntegrationGateReceipts.ReadExact(fixture.Deliveries[1].JobFolderPath,
                IntegrationGateJournal.PreDevelopBuildGateStep, initial[1].Request.ExpectedSha!);
            Assert.Equal(BuildTestGateVerdict.Fail, receipt?.Verdict);
            Assert.Contains("fixture gate failed", second.Error);
        }
        else
            Assert.Equal(initial[1].Request.ExpectedSha, second.MergedSha);

        if (thirdConflicts)
            Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired,
                (await pending[2].WaitAsync(TimeSpan.FromSeconds(30))).Outcome);

        var parent = secondFails ? first.MergedSha : second.MergedSha;
        if (secondFails || thirdConflicts)
        {
            Assert.Equal(parent, RemoteSha(fixture.Remote, "develop"));
            for (var index = thirdConflicts ? 3 : 2; index < 4; index++)
            {
                var rebuilt = await gates.NextAsync();
                Assert.Equal(fixture.Deliveries[index].JobId, rebuilt.Request.JobId);
                Assert.Equal(parent, fixture.Git.GetFirstParent(fixture.Repo, rebuilt.Request.ExpectedSha!));
                if (secondFails) Assert.NotEqual(initial[index].Request.ExpectedSha, rebuilt.Request.ExpectedSha);
                parent = rebuilt.Request.ExpectedSha;
                rebuilt.Complete();
            }
        }

        var results = await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(30));
        var published = results.Where(result => result.Outcome.IsFreshMerge()).Select(result => result.MergedSha).ToArray();
        Assert.Equal(published.Reverse(), RunGit(fixture.Repo,
            $"rev-list --first-parent {fixture.Base}..origin/develop").Out.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(published[^1], RemoteSha(fixture.Remote, "develop"));
        Assert.False(gates.HasPending);
        var events = fixture.Deliveries.SelectMany(request => IntegrationLaneEvents.Read(request.JobFolderPath)).ToArray();
        var now = events.Max(row => row.AtUtc);
        var peak = IntegrationLaneHours.Aggregate([("Fixture", events)], now.AddHours(-1), now).Max(row => row.PeakConcurrentStackedGates);
        Assert.Equal(thirdConflicts ? 2 : 4, peak);
        Assert.All(fixture.Deliveries.Zip(results).Where(pair => pair.Second.Outcome.IsFreshMerge()), pair =>
        {
            Assert.Equal(BuildTestGateVerdict.Ok, IntegrationGateReceipts.ReadExact(pair.First.JobFolderPath,
                IntegrationGateJournal.PreDevelopBuildGateStep, pair.Second.MergedSha!)?.Verdict);
            Assert.Contains(IntegrationLaneEvents.Read(pair.First.JobFolderPath), row =>
                row.Kind == "gate-finished" && row.Receipt == pair.Second.MergedSha);
        });
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Stacked_queue_restart_recovers_published_prefix_and_ungated_deliveries()
    {
        var fixture = SeedStackedQueue();
        var initialGates = new StackedGateProbe();
        var firstRunner = NewStackedRunner(fixture, initialGates);

        // Model termination after the first push, before the review worker
        // persisted its delivery settlement. The replacement process sees all
        // four reviewed deliveries again.
        string? published;
        await using (var stack = Assert.IsType<StackedIntegrationBatch>(await firstRunner.PlanStackedIntegrationAsync(
            fixture.Deliveries.Select((request, index) => new StackedIntegrationItem(request, index + 1)).ToArray())))
        {
            Assert.True(stack.TryTake(fixture.Deliveries[0], out var head));
            var firstGate = await initialGates.NextAsync();
            firstGate.Complete();
            await head!.Gate!.WaitAsync(TimeSpan.FromSeconds(30));
            published = (await RunStackedAsync(firstRunner, fixture.Deliveries[0], head)).MergedSha;
            Assert.Equal(firstGate.Request.ExpectedSha, published);
        }

        var newGates = new StackedGateProbe();
        var (queue, release) = StartStackedQueue(NewStackedRunner(fixture, newGates));
        var pending = fixture.Deliveries.Select(request => queue.EnqueueAsync(request)).ToArray();
        release.SetResult();
        var recovered = await pending[0].WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, recovered.Outcome);

        var parent = published;
        foreach (var request in fixture.Deliveries.Skip(1))
        {
            var call = await newGates.NextAsync();
            Assert.Equal(request.JobId, call.Request.JobId);
            Assert.Equal(parent, fixture.Git.GetFirstParent(fixture.Repo, call.Request.ExpectedSha!));
            parent = call.Request.ExpectedSha;
            call.Complete();
        }
        Assert.All(await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(30)),
            result => Assert.True(result.Outcome.IsSuccessfulIntegration(), result.Error));
        Assert.Equal(parent, RemoteSha(fixture.Remote, "develop"));
        Assert.Equal("4", RunGit(fixture.Repo, $"rev-list --count --first-parent {fixture.Base}..origin/develop").Out.Trim());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Stacked_queue_caps_its_width_at_the_free_slot_count()
    {
        var fixture = SeedStackedQueue();
        var slots = new GateSlotUsageTracker();
        slots.Acquired("existing-1", 5);
        slots.Acquired("existing-2", 5);
        var gates = new StackedGateProbe();
        var runner = NewStackedRunner(fixture, gates, slots);
        await using var stack = Assert.IsType<StackedIntegrationBatch>(await runner.PlanStackedIntegrationAsync(
            fixture.Deliveries.Select((request, index) => new StackedIntegrationItem(request, index + 1)).ToArray()));
        for (var index = 0; index < 3; index++)
            Assert.Equal(fixture.Deliveries[index].JobId, (await gates.NextAsync()).Request.JobId);
        Assert.False(gates.HasPending);
    }

    private StackedFixture SeedStackedQueue(bool conflict = false)
    {
        var (repo, remote) = SeedRepoWithOrigin("stacked-queue");
        RunGit(repo, "checkout -q -b develop");
        if (conflict)
        {
            File.WriteAllText(Path.Combine(repo, "shared.txt"), "shared base\n");
            Commit(repo, "Add shared file");
        }
        RunGit(repo, "push -q -u origin develop");
        var anchor = RemoteSha(remote, "develop");
        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetStackedIntegrationQueue("Fixture", new(Enabled: true));
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var requests = new List<RemoteDeliveryIntegrationRequest>();
        for (var index = 1; index <= 4; index++)
        {
            var id = $"AGT-{index}";
            var branch = $"deliveries/{id}";
            RunGit(repo, $"checkout -q -b {branch} develop");
            var file = conflict && index is 1 or 3 ? "shared.txt" : $"delivery-{index}.txt";
            File.WriteAllText(Path.Combine(repo, file), $"Delivery {index}\n");
            Commit(repo, $"Deliver {id}");
            RunGit(repo, $"push -q origin {branch}");
            var sha = RemoteSha(remote, branch);
            var folder = BeginRun(log, repo, id);
            var deliveredAt = DateTimeOffset.UnixEpoch.AddSeconds(index);
            ReviewSubjectStore.Write(folder, new ReviewSubjectRecord
            {
                TaskKey = id, RunAttemptId = $"run-{index}", Project = "Fixture", Repository = repo,
                ResultSha = sha, AttemptChainId = $"attempt-{index}", Executor = "runner", LeaseId = "lease",
                FencingToken = 1, ImmutableResultRef = $"refs/heads/{branch}", IntegrationBranch = "develop",
                CompletedAtUtc = deliveredAt,
            });
            requests.Add(new("Fixture", id, folder, repo, "develop", IntegrationStrategies.DirectMerge,
                PipelineTypes.Task, deliveredAt, $"review-{index}", sha));
        }
        RunGit(repo, "checkout -q develop");
        return new(repo, remote, git, log, settings, anchor, requests);
    }

    private static MergeIntoDevelopRunner NewStackedRunner(StackedFixture fixture, StackedGateProbe gate, GateSlotUsageTracker? slots = null)
        => new(fixture.Git, fixture.Log, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: fixture.Settings, pushQueue: new IntegrationPushQueue(),
            preDevelopBuildGate: new PreDevelopBuildGate(gate), refMutationLeases: new RefMutationLeaseService(),
            batchReservations: new BatchIntegrationReservationService(), gateSlots: slots,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["RemoteGate:GateSlots"] = "5" }).Build());

    private static (RemoteDeliveryIntegrationCoordinator Queue, TaskCompletionSource Release) StartStackedQueue(
        MergeIntoDevelopRunner runner)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(async request =>
        {
            Assert.Equal("blocker", request.JobId);
            await release.Task;
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged);
        }, NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            planStack: runner.PlanStackedIntegrationAsync,
            integrateCandidate: (request, candidate) => RunStackedAsync(runner, request, candidate));
        _ = coordinator.EnqueueAsync(new("Fixture", "blocker", "", null, "develop",
            IntegrationStrategies.DirectMerge, PipelineTypes.Task, DateTimeOffset.UnixEpoch));
        return (coordinator, release);
    }

    private static Task<MergeIntoIntegrationResult> RunStackedAsync(
        MergeIntoDevelopRunner runner, RemoteDeliveryIntegrationRequest request, StackedIntegrationCandidate candidate)
        => runner.RunWithCandidateAsync(request.Project, request.JobId, request.JobFolderPath, request.WatchPath,
            request.IntegrationBranch, CancellationToken.None, request.IntegrationStrategy, request.PipelineType,
            apply => { apply(); return true; }, request.ReviewedResultSha, candidate);

    private sealed record StackedFixture(string Repo, string Remote, GitService Git, PipelineExecutionLog Log,
        ProjectSettingsService Settings, string Base, IReadOnlyList<RemoteDeliveryIntegrationRequest> Deliveries);

    private sealed class StackedGateProbe : IBuildTestGateRunner
    {
        private readonly Channel<StackedGateCall> _calls = Channel.CreateUnbounded<StackedGateCall>();
        internal bool HasPending => _calls.Reader.TryPeek(out _);
        internal async Task<StackedGateCall> NextAsync()
            => await _calls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        public async Task<BuildTestGateResult> RunAsync(BuildTestGateRequest request, IReadOnlyList<string>? changedFiles,
            BuildProfile? profile, PostStepMode mode, TimeSpan timeout, CancellationToken ct)
        {
            var call = new StackedGateCall(request);
            request.OnMachineGateAcquired?.Invoke();
            await _calls.Writer.WriteAsync(call, ct);
            var passed = await call.Result.Task.WaitAsync(ct);
            return new(passed ? BuildTestGateVerdict.Ok : BuildTestGateVerdict.Fail,
                passed ? 0 : 1, 25, "", passed ? "fixture gate passed" : "fixture gate failed", true, false)
            {
                ExpectedSha = request.ExpectedSha, TestedSha = request.ExpectedSha,
                StageTimingsVersion = 1,
            };
        }
    }

    private sealed record StackedGateCall(BuildTestGateRequest Request)
    {
        internal TaskCompletionSource<bool> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Complete(bool passed = true) => Result.SetResult(passed);
    }
}
