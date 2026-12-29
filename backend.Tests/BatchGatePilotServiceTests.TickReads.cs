using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts.BatchGate;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3864: the live store held 918 manifests and every tick derived the
/// isolation findings of each parent by listing every manifest again, which
/// kept the API near 185 % CPU with no gate running. A tick now parses each
/// manifest at most once and a store parses an unchanged manifest only once.
/// </summary>
public sealed class BatchGatePilotTickReadTests(ITestOutputHelper output) : BatchGatePilotServiceTests
{
    // About the live store: 600 settled batches and 200 isolated parents with one child each.
    private const int StandaloneBatches = 600;
    private const int IsolatedParents = 200;
    // The tick lists the manifests once per step, not once per parent.
    private const int MaxListingsPerTick = 64;

    private sealed record TickReads(long Listings, long Reads, long Parses);

    private static async Task<TickReads> MeasuredTickAsync(BatchGatePilotService pilot, BatchGateStore store)
    {
        var (listings, reads, parses) = (store.ManifestListings, store.ManifestReads, store.ManifestParses);
        await pilot.TickAsync(CancellationToken.None);
        return new TickReads(store.ManifestListings - listings, store.ManifestReads - reads,
            store.ManifestParses - parses);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Unchanged_waiting_batch_poll()
    {
        using var factory = BuildFactory();
        using var client = factory.CreateClient();
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>();
        settings.SetIntegrationBranch(ProjectName, "develop");
        settings.SetBatchGate(ProjectName, new BatchGateFormationOptions(
            Enabled: true, Scope: "code", CloseSize: 8, MaximumSize: 8, PressureSize: 8));
        for (var index = 0; index < 7; index++)
            SeedMember(factory, $"POLL-{index}", $"src/Poll{index}.cs");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await PollCost.MeasureAsync(output, "batch-pilot-first", () => pilot.TickAsync(CancellationToken.None));
        var second = await PollCost.MeasureAsync(output, "batch-pilot-second", () => pilot.TickAsync(CancellationToken.None));

        Assert.Equal(7, store.ListPending().Count);
        Assert.Empty(store.ListManifests());
        Assert.Equal((0, 0), second);

        var git = factory.Services.GetRequiredService<AgentStudio.Git.GitService>();
        var firstTip = RemoteTip();
        // A remote-only update must be visible within the existing 30-second hosted cadence.
        var clone = Path.Combine(_workspace, "remote-writer");
        Git(_workspace, "clone", "-q", _origin, clone);
        Git(clone, "-c", "user.name=Batch Test", "-c", "user.email=batch-test@example.invalid",
            "commit", "-qm", "new integration tip", "--allow-empty");
        Git(clone, "push", "-q", "origin", "HEAD:develop");
        Assert.Equal(firstTip, git.GetBranchTip(_repo, "refs/remotes/origin/develop"));
        _clock += TimeSpan.FromSeconds(5);

        var changed = await PollCost.MeasureAsync(output, "batch-pilot-after-remote-change",
            () => pilot.TickAsync(CancellationToken.None));
        Assert.NotEqual(firstTip, git.GetBranchTip(_repo, "refs/remotes/origin/develop"));
        Assert.True(changed.Spawns > 0);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Unchanged_accepted_integration_backstop_poll()
    {
        var sha = RemoteTip();
        for (var index = 0; index < 18; index++)
        {
            var id = $"accepted-poll-{index}";
            var folder = Path.Combine(_watchPath, TaskStates.Completed, id);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
            {
                id,
                key = id,
                title = id,
                state = TaskStates.Completed,
                requiresIntegration = true,
                commits = new[] { new { sha, message = "base" } },
                completionClaim = new { resultSha = sha },
                integrationRecords = new[] { new
                {
                    id = $"operator-acceptance-{index}",
                    classification = IntegrationRecordClasses.IntegratedVerified,
                    integrationBranch = "develop",
                    integrationSha = sha,
                    sourceSha = sha,
                } },
            }));
        }

        using var factory = BuildFactory();
        using var client = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var backstop = factory.Services.GetRequiredService<AcceptedIntegrationBackstopHostedService>();
        Assert.Equal(18, scanner.ScanAllAutomationJobs().Count(AcceptedIntegrationBackstopPolicy.IsRecoveryCandidate));

        Task Poll()
        {
            Assert.Equal(0, backstop.RunOnce());
            return Task.CompletedTask;
        }

        await PollCost.MeasureAsync(output, "accepted-backstop-first", Poll);
        var second = await PollCost.MeasureAsync(output, "accepted-backstop-second", Poll);
        Assert.Equal((0, 0), second);
    }

    [Fact]
    public async Task One_tick_over_many_manifests_parses_each_manifest_at_most_once()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        SeedMember(factory, "DOC-READS-A", "docs/reads-a.md");
        SeedMember(factory, "DOC-READS-B", "docs/reads-b.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var template = ClosePendingBatch(factory);
        BatchGateStates.Reach(store, new BatchGateState(template.BatchId, template.MembershipDigest,
            BatchPhase.Abandoned, null, 1, _clock, "fixture"));
        AddSettledHistory(store, template);

        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 2);
        var cold = restarted.Services.GetRequiredService<BatchGateStore>();
        var pilot = restarted.Services.GetRequiredService<BatchGatePilotService>();
        var first = await MeasuredTickAsync(pilot, cold);
        var second = await MeasuredTickAsync(pilot, cold);
        // The tick may form a batch of its own; count the manifests it ended with.
        var manifests = cold.ListManifestFolders().Count;
        output.WriteLine($"manifests={manifests} first={first} second={second}");

        Assert.True(manifests >= 1000, $"fixture holds {manifests} manifests");
        Assert.True(first.Parses <= manifests, $"the first tick parsed {first.Parses} manifests of {manifests}");
        Assert.True(second.Parses == 0, $"the second tick parsed {second.Parses} unchanged manifests of {manifests}");
        // Linear: the number of listings does not grow with the number of parents.
        Assert.True(first.Listings < MaxListingsPerTick && second.Listings < MaxListingsPerTick,
            $"the ticks listed every manifest {first.Listings} and {second.Listings} times");
        Assert.True(second.Reads <= second.Listings * (manifests + 4),
            $"the second tick served {second.Reads} manifest reads over {second.Listings} listings");
    }

    [Fact]
    public async Task Isolation_findings_are_derived_for_a_parent_whose_child_just_finished()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var a = SeedMember(factory, "DOC-READS-RED", "docs/reads-red.md");
        SeedMember(factory, "DOC-READS-GREEN", "docs/reads-green.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var parent = ClosePendingBatch(factory);
        AddSettledHistory(store, parent);
        BatchGateStates.Reach(store, new BatchGateState(parent.BatchId, parent.MembershipDigest,
            BatchPhase.Running, null, 1, _clock));
        var child = CloseChild(store, parent, [a.Key]);
        BatchGateStates.Reach(store, new BatchGateState(child.BatchId, child.MembershipDigest,
            BatchPhase.Assembled, child.BaseSha, 1, _clock));
        // A live coordinator still owns the isolation, so recovery leaves it alone.
        var leases = factory.Services.GetRequiredService<BatchGateLeaseService>();
        var held = leases.TryAcquire(parent.Scope, "isolation-flight")!;
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();

        await pilot.TickAsync(CancellationToken.None);
        Assert.DoesNotContain(store.ListIsolationFindings(ProjectName), finding => finding.TaskKey == a.Key);
        FinishRed(store, child);
        var tick = await MeasuredTickAsync(pilot, store);
        leases.Release(held);
        output.WriteLine($"after the child finished: {tick}");

        Assert.Contains(store.ListIsolationFindings(ProjectName), finding =>
            finding.ParentBatchId == parent.BatchId && finding.TaskKey == a.Key
            && finding.Status == "proven-red" && finding.ProvingBatchId == child.BatchId);
        Assert.True(tick.Parses == 0, $"the tick after the child finished parsed {tick.Parses} unchanged manifests");
        Assert.True(tick.Listings < MaxListingsPerTick, $"the tick listed every manifest {tick.Listings} times");
    }

    [Fact]
    public async Task A_restart_over_many_manifests_still_recovers_an_interrupted_batch()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        SeedMember(factory, "DOC-READS-RESTART-A", "docs/reads-restart-a.md");
        SeedMember(factory, "DOC-READS-RESTART-B", "docs/reads-restart-b.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var parent = ClosePendingBatch(factory);
        AddSettledHistory(store, parent);
        BatchGateStates.Reach(store, new BatchGateState(parent.BatchId, parent.MembershipDigest,
            BatchPhase.Red, null, 1, _clock, "deterministic suite red"));
        var child = CloseChild(store, parent, [parent.Members[0].TaskKey]);
        BatchGateStates.Reach(store, new BatchGateState(child.BatchId, child.MembershipDigest,
            BatchPhase.Running, null, 1, _clock));
        foreach (var item in store.ListPending())
            BatchGateOwnershipStore.Write(item.JobFolderPath,
                new BatchGateOwnership(item.ReviewAttemptId, item.Subject));
        _gate.Batch = request => Green(request.ExpectedSha);

        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 2);
        var cold = restarted.Services.GetRequiredService<BatchGateStore>();
        var tick = await MeasuredTickAsync(restarted.Services.GetRequiredService<BatchGatePilotService>(), cold);
        var manifests = cold.ListManifestFolders().Count;
        output.WriteLine($"manifests={manifests} restarted tick: {tick}");

        Assert.Equal(BatchPhase.Abandoned, cold.LatestState(child.BatchId).Phase);
        Assert.Equal(BatchPhase.Paused, cold.LatestState(parent.BatchId).Phase);
        Assert.Equal("isolation interrupted", cold.LatestState(parent.BatchId).Reason);
        foreach (var member in parent.Members)
            Assert.NotEqual(parent.BatchId, Ownership(member.TaskKey)?.BatchId);
        Assert.True(tick.Parses <= manifests, $"the restarted tick parsed {tick.Parses} manifests of {manifests}");
        Assert.True(tick.Listings < MaxListingsPerTick, $"the restarted tick listed every manifest {tick.Listings} times");
    }

    // Settled batches of earlier days: abandoned batches and abandoned isolated
    // parents whose child ended red or abandoned.
    private void AddSettledHistory(BatchGateStore store, BatchGateManifest template)
    {
        // Seed the same thousand real manifests and journals. These ticks measure
        // directory scans and parses, with no power failure during history setup.
        using var suspension = AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
        for (var index = 0; index < StandaloneBatches; index++)
            Settle(store, template with { BatchId = Guid.NewGuid().ToString("N") }, BatchPhase.Abandoned);
        for (var index = 0; index < IsolatedParents; index++)
        {
            var parent = template with { BatchId = Guid.NewGuid().ToString("N") };
            Settle(store, parent, BatchPhase.Abandoned);
            var child = CloseChild(store, parent, [template.Members[0].TaskKey]);
            if (index % 2 == 0) Settle(store, child, BatchPhase.Abandoned);
            else FinishRed(store, child, classification: "InfrastructureRed");
        }

        void Settle(BatchGateStore target, BatchGateManifest manifest, BatchPhase phase)
        {
            if (!target.HasManifest(manifest.BatchId)) target.CloseManifest(manifest);
            BatchGateStates.Reach(target, new BatchGateState(manifest.BatchId, manifest.MembershipDigest,
                phase, null, 1, _clock, "fixture"));
        }
    }

    private static BatchGateManifest CloseChild(BatchGateStore store, BatchGateManifest parent, string[] keys)
    {
        var members = parent.Members.Where(member => keys.Contains(member.TaskKey)).ToArray();
        var child = parent with
        {
            BatchId = Guid.NewGuid().ToString("N"),
            MembershipDigest = BatchGatePolicy.MembershipDigest(parent.BaseSha, parent.Scope, members),
            Members = members,
            ParentBatchId = parent.BatchId,
            Diagnostic = true,
        };
        store.CloseManifest(child);
        return child;
    }

    // The run and verdict land before the red phase, as the isolation flight writes them.
    private void FinishRed(BatchGateStore store, BatchGateManifest child,
        string classification = "DeterministicSuiteRed")
    {
        var runId = Guid.NewGuid().ToString("N");
        var evidence = Path.Combine(_workspace, runId + ".jsonl");
        File.WriteAllText(evidence, JsonSerializer.Serialize(Red(child.BaseSha)));
        BatchGateStates.Reach(store, new BatchGateState(child.BatchId, child.MembershipDigest,
            BatchPhase.Assembled, child.BaseSha, 1, _clock));
        store.RecordRun(new BatchGateRunRecord(runId, child.BatchId, child.MembershipDigest,
            child.BaseSha, child.BaseSha, child.Scope.GateProfile,
            child.Scope.GateProfileDigest, "fixture", 1, ["echo test"], _clock, evidence));
        store.RecordVerdict(new BatchGateRunVerdict(runId, child.BatchId, child.MembershipDigest,
            child.BaseSha, child.Scope.GateProfileDigest, "red", classification, evidence, _clock));
        BatchGateStates.Reach(store, new BatchGateState(child.BatchId, child.MembershipDigest,
            BatchPhase.Red, child.BaseSha, 1, _clock));
    }
}
