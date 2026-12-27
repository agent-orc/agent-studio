using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class MergeIntoDevelopRunnerTests
{
    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Speculative_gate_runs_with_the_head_and_uses_its_own_verdict(bool secondPasses)
    {
        var fixture = SeedStackedQueue();
        var gates = new StackedGateProbe();
        var runner = NewStackedRunner(fixture, gates);
        var pending = EnqueueStacked(runner, fixture.Deliveries);
        var first = await gates.NextAsync();
        var second = await gates.NextAsync();

        Assert.Equal(fixture.Deliveries[0].JobId, first.Request.JobId);
        Assert.Equal(fixture.Deliveries[1].JobId, second.Request.JobId);
        Assert.Equal(fixture.Base, Parent(fixture, first));
        Assert.Equal(first.Request.ExpectedSha, Parent(fixture, second));
        Assert.False(first.Request.StackedIntegration);
        Assert.True(second.Request.StackedIntegration);
        Assert.True(second.Request.RequireExactSubject);
        Assert.Equal(first.Request.RequiredTestLevel, second.Request.RequiredTestLevel);
        Assert.Equal(fixture.Base, RemoteSha(fixture.Remote, "develop"));
        Assert.False(gates.HasPending);

        second.Complete(secondPasses);
        Assert.Null(Receipt(fixture.Deliveries[1], second));
        first.Complete();

        var firstResult = await pending[0].WaitAsync(TimeSpan.FromSeconds(30));
        var secondResult = await pending[1].WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(first.Request.ExpectedSha, firstResult.MergedSha);
        Assert.Equal(secondPasses ? MergeIntoIntegrationOutcome.Merged : MergeIntoIntegrationOutcome.GateFailed,
            secondResult.Outcome);
        Assert.Equal(secondPasses ? BuildTestGateVerdict.Ok : BuildTestGateVerdict.Fail,
            Receipt(fixture.Deliveries[1], second)?.Verdict);
        Assert.Equal(secondPasses ? second.Request.ExpectedSha : first.Request.ExpectedSha,
            RemoteSha(fixture.Remote, "develop"));
        Assert.Contains(IntegrationLaneEvents.Read(fixture.Deliveries[1].JobFolderPath),
            row => row.Kind == "speculative-gate-settled" && row.Outcome == "used");

        // A third gate starts only after the pair has settled.
        var third = await gates.NextAsync();
        var fourth = await gates.NextAsync();
        Assert.Equal(fixture.Deliveries[2].JobId, third.Request.JobId);
        Assert.Equal(fixture.Deliveries[3].JobId, fourth.Request.JobId);
        third.Complete();
        fourth.Complete();
        Assert.All(await Task.WhenAll(pending[2], pending[3]).WaitAsync(TimeSpan.FromSeconds(30)),
            result => Assert.True(result.Outcome.IsFreshMerge(), result.Error));
        Assert.False(gates.HasPending);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Fast_document_delivery_behind_a_code_head_starts_no_speculative_gate()
    {
        var fixture = SeedStackedQueue(secondFile: "docs/a.md");
        fixture.Settings.SetTestingStrategy("Fixture", TestingStrategies.Fast);
        var gates = new StackedGateProbe();
        var pending = EnqueueStacked(NewStackedRunner(fixture, gates, postMergeMode: new PostMergeModeService()), fixture.Deliveries.Take(2));
        var first = await gates.NextAsync();
        Assert.Equal(fixture.Deliveries[0].JobId, first.Request.JobId);
        first.Complete();

        Assert.True((await pending[0].WaitAsync(TimeSpan.FromSeconds(30))).Outcome.IsFreshMerge());
        var documents = await pending[1].WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, documents.Outcome);
        Assert.Contains("only documents (1 files)", documents.GateSkipReason);
        Assert.Equal(documents.MergedSha, RemoteSha(fixture.Remote, "develop"));
        Assert.False(gates.HasPending);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Red_head_rebuilds_the_next_delivery_without_the_speculative_failure(bool secondAlreadyRed)
    {
        var fixture = SeedStackedQueue();
        var gates = new StackedGateProbe();
        var pending = EnqueueStacked(NewStackedRunner(fixture, gates), fixture.Deliveries.Take(2));
        var first = await gates.NextAsync();
        var second = await gates.NextAsync();
        if (secondAlreadyRed)
        {
            second.Complete(passed: false);
            await second.Returning.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        first.Complete(passed: false);

        var retry = await gates.NextAsync();
        Assert.Equal(second.Request.JobId, retry.Request.JobId);
        Assert.Equal(fixture.Base, Parent(fixture, retry));
        Assert.False(retry.Request.StackedIntegration);
        Assert.Null(Receipt(fixture.Deliveries[1], second));
        Assert.Equal(fixture.Base, RemoteSha(fixture.Remote, "develop"));
        if (!secondAlreadyRed)
        {
            Assert.True(second.Cancelled.Task.IsCompletedSuccessfully);
            Assert.Contains(IntegrationLaneEvents.Read(fixture.Deliveries[1].JobFolderPath),
                row => row.Kind == "speculative-gate-settled" && row.Outcome == "cancelled");
        }
        retry.Complete();
        Assert.Equal(MergeIntoIntegrationOutcome.GateFailed,
            (await pending[0].WaitAsync(TimeSpan.FromSeconds(30))).Outcome);
        Assert.Equal(retry.Request.ExpectedSha, (await pending[1].WaitAsync(TimeSpan.FromSeconds(30))).MergedSha);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Repair_during_a_speculative_gate_invalidates_the_verdict()
    {
        var fixture = SeedStackedQueue();
        var gates = new StackedGateProbe();
        var pending = EnqueueStacked(NewStackedRunner(fixture, gates), fixture.Deliveries.Take(2));
        var first = await gates.NextAsync();
        var second = await gates.NextAsync();
        first.Complete();
        var published = (await pending[0].WaitAsync(TimeSpan.FromSeconds(30))).MergedSha;
        Assert.Equal(first.Request.ExpectedSha, published);

        RunGit(fixture.Repo, $"checkout -qb direct-repair {published}");
        File.WriteAllText(Path.Combine(fixture.Repo, "repair.txt"), "Repair\n");
        Commit(fixture.Repo, "Repair develop directly");
        RunGit(fixture.Repo, "push -q origin HEAD:develop");
        var repaired = RemoteSha(fixture.Remote, "develop");
        second.Complete(passed: false);

        var retry = await gates.NextAsync();
        Assert.Equal(second.Request.JobId, retry.Request.JobId);
        Assert.Equal(repaired, Parent(fixture, retry));
        Assert.Null(Receipt(fixture.Deliveries[1], second));
        Assert.Contains(IntegrationLaneEvents.Read(fixture.Deliveries[1].JobFolderPath),
            row => row.Kind == "speculative-gate-settled" && row.Outcome == "discarded");
        retry.Complete();
        Assert.True((await pending[1].WaitAsync(TimeSpan.FromSeconds(30))).Outcome.IsFreshMerge());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Deploy_switch_window_drains_existing_pair_and_blocks_new_lookahead()
    {
        var fixture = SeedStackedQueue();
        var gates = new StackedGateProbe();
        var time = new FakeTimeProvider();
        var runner = NewStackedRunner(fixture, gates, time: time);
        var pending = EnqueueStacked(runner, fixture.Deliveries);
        var first = await gates.NextAsync();
        var second = await gates.NextAsync();
        runner.HoldSpeculativeAdmissionUntil(time.GetUtcNow().AddMinutes(5));

        first.Complete();
        await pending[0].WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(runner.IsMergeGateBusy);
        second.Complete();
        Assert.True((await pending[1].WaitAsync(TimeSpan.FromSeconds(30))).Outcome.IsFreshMerge());
        var third = await gates.NextAsync();
        Assert.False(third.Request.StackedIntegration);
        third.Complete();

        var fourth = await gates.NextAsync();
        Assert.Equal(third.Request.ExpectedSha, Parent(fixture, fourth));
        Assert.False(fourth.Request.StackedIntegration);
        fourth.Complete();
        Assert.All(await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(30)),
            result => Assert.True(result.Outcome.IsFreshMerge(), result.Error));
        Assert.False(runner.IsMergeGateBusy);
        Assert.DoesNotContain(IntegrationLaneEvents.Read(fixture.Deliveries[3].JobFolderPath),
            row => row.Kind == "speculative-gate-requested");
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_single_available_gate_slot_or_opt_out_keeps_the_serial_lane(bool optOut)
    {
        var fixture = SeedStackedQueue();
        if (optOut) fixture.Settings.SetStackedIntegrationQueue("Fixture", new(Enabled: false));
        var gates = new StackedGateProbe();
        var runner = NewStackedRunner(fixture, gates, slots: optOut ? 5 : 1);
        var pending = EnqueueStacked(runner, fixture.Deliveries.Take(2));
        var first = await gates.NextAsync();
        first.Complete();
        var second = await gates.NextAsync();
        Assert.False(second.Request.StackedIntegration);
        Assert.Equal(first.Request.ExpectedSha, Parent(fixture, second));
        second.Complete();
        Assert.All(await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(30)),
            result => Assert.True(result.Outcome.IsFreshMerge(), result.Error));
    }

    private static string? Parent(StackedFixture fixture, StackedGateCall gate)
        => fixture.Git.GetFirstParent(fixture.Repo, gate.Request.ExpectedSha!);

    private static BuildTestGateResult? Receipt(RemoteDeliveryIntegrationRequest request, StackedGateCall gate)
        => IntegrationGateReceipts.ReadExact(request.JobFolderPath,
            IntegrationGateJournal.PreDevelopBuildGateStep, gate.Request.ExpectedSha!);

    private StackedFixture SeedStackedQueue(string secondFile = "delivery-2.txt")
    {
        var (repo, remote) = SeedRepoWithOrigin("stacked-queue");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "push -q -u origin develop");
        var anchor = RemoteSha(remote, "develop");
        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var requests = new List<RemoteDeliveryIntegrationRequest>();
        for (var index = 1; index <= 4; index++)
        {
            var id = $"AGT-{index}";
            var branch = $"deliveries/{id}";
            RunGit(repo, $"checkout -q -b {branch} develop");
            var file = index == 2 ? secondFile : $"delivery-{index}.txt";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repo, file))!);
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

    private static MergeIntoDevelopRunner NewStackedRunner(StackedFixture fixture, StackedGateProbe gate, int slots = 5,
        TimeProvider? time = null, PostMergeModeService? postMergeMode = null)
        => new(fixture.Git, fixture.Log, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: fixture.Settings, pushQueue: new IntegrationPushQueue(),
            preDevelopBuildGate: new PreDevelopBuildGate(gate), refMutationLeases: new RefMutationLeaseService(),
            batchReservations: new BatchIntegrationReservationService(), timeProvider: time, postMergeMode: postMergeMode,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["RemoteGate:GateSlots"] = slots.ToString(System.Globalization.CultureInfo.InvariantCulture) }).Build());

    private static Task<MergeIntoIntegrationResult>[] EnqueueStacked(
        MergeIntoDevelopRunner runner, IEnumerable<RemoteDeliveryIntegrationRequest> deliveries)
    {
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            _ => throw new InvalidOperationException("The queue must dispatch through the merge runner."),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            integrateWithLookAhead: (request, candidate, lookAhead) => runner.RunWithCandidateAsync(
                request.Project, request.JobId, request.JobFolderPath, request.WatchPath,
                request.IntegrationBranch, CancellationToken.None, request.IntegrationStrategy, request.PipelineType,
                apply => { apply(); return true; }, request.ReviewedResultSha, candidate, request, lookAhead));
        coordinator.HoldForStartupRecovery(TimeSpan.FromSeconds(30));
        var tasks = deliveries.Select(request => coordinator.EnqueueAsync(request)).ToArray();
        coordinator.ReleaseStartupRecovery();
        return tasks;
    }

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
            bool passed;
            try { passed = await call.Result.Task.WaitAsync(ct); }
            catch (OperationCanceledException)
            {
                call.Cancelled.TrySetResult();
                throw;
            }
            call.Returning.TrySetResult();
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
        internal TaskCompletionSource Returning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Complete(bool passed = true) => Result.SetResult(passed);
    }
}
