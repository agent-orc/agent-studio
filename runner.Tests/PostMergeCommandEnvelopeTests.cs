using AgentStudio.OrchestrationDecisions;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class PostMergeCommandEnvelopeTests
{
    [Theory]
    [InlineData(true, true, 8192, true, false)]
    [InlineData(false, false, 8192, true, false)]
    [InlineData(false, true, null, true, false)]
    [InlineData(false, true, 0, true, false)]
    [InlineData(false, true, -1, true, false)]
    [InlineData(false, true, 8192, false, false)]
    [InlineData(false, true, 8192, true, true)]
    public void Only_a_dedicated_role_without_delegation_can_use_a_finite_container(
        bool delegated, bool dedicated, int? limit, bool processes, bool expected)
        => Assert.Equal(expected, PostMergeSchedulingPolicy.ContainerEligible(delegated, dedicated, limit, processes));

    [Theory]
    [InlineData(null, false)]
    [InlineData(0, false)]
    [InlineData(8191, false)]
    [InlineData(8192, true)]
    [InlineData(8193, true)]
    public void The_limit_must_cover_the_largest_stage_or_the_fallback(int? limit, bool fits)
    {
        ProjectExecutionStage[] stages =
        [
            new("build", ProjectStageKind.Build, "compile", new(8192)),
            new("routine", ProjectStageKind.Test, "suite", new(4096)),
        ];
        Assert.Equal(fits, PostMergeSchedulingPolicy.ContainerSizingRefusal(limit, stages, 1024) is null);
        Assert.Equal(fits, PostMergeSchedulingPolicy.ContainerSizingRefusal(limit, [], 8192) is null);
        Assert.Equal(fits, PostMergeSchedulingPolicy.ContainerSizingRefusal(limit,
            [stages[0] with { Resources = null }], 8192) is null);
    }

    [Theory]
    [InlineData(true, 0, 0, false)]
    [InlineData(false, 1, 0, false)]
    [InlineData(false, 0, 1, false)]
    [InlineData(false, 0, -1, false)]
    [InlineData(false, 0, 0, true)]
    public void Container_check_requires_exclusive_capacity(bool checking, int claims, int occupied, bool allowed)
        => Assert.Equal(allowed, PostMergeSchedulingPolicy.ContainerIdle(occupied, checking, claims));

    [Theory]
    [InlineData(10L, 10L, 1, 21, 21, false)]
    [InlineData(11L, 10L, 1, 22, 21, true)]
    [InlineData(11, null, 42, 22, 0, true)]
    [InlineData(11, null, 77, 21, 21, true)]
    [InlineData(11, null, 77, 22, 21, false)]
    [InlineData(11, null, 77, 0, 0, false)]
    public void Process_ownership_preserves_existing_identities_and_unrelated_trees(
        long start, long? prior, int parent, int session, int commandSession, bool owned)
    {
        var process = new PostMergeContainer.ProcessIdentity(start, parent, session);
        Assert.Equal(owned, process.BelongsToCommand(prior, runnerPid: 42, commandSession));
    }

    [Fact]
    public void Dedicated_container_checks_the_process_leaf_and_the_largest_stage()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var leaf = root.CreateSubdirectory("role").FullName;
            File.WriteAllText(Path.Combine(leaf, "cgroup.procs"), Environment.ProcessId.ToString());
            var max = Path.Combine(leaf, "memory.max");
            PostMergeContainer? Detect(bool delegated, bool dedicated)
                => PostMergeContainer.Detect(delegated, dedicated, root.FullName, "/role");
            Assert.Null(Detect(false, true));
            foreach (var value in new[] { "max", "0", "bogus" })
            {
                File.WriteAllText(max, value);
                Assert.Null(Detect(false, true));
            }
            File.WriteAllText(max, "8192");
            File.WriteAllText(Path.Combine(leaf, "cgroup.procs"), "0");
            Assert.Null(PostMergeContainer.Detect(false, true, out var reason, root.FullName, "/role"));
            Assert.Contains("cgroup.procs", reason);
            File.WriteAllText(Path.Combine(leaf, "cgroup.procs"), Environment.ProcessId.ToString());
            Assert.Null(Detect(false, false));
            Assert.Null(Detect(true, true));
            using (var delegated = new TestCommandEnvelope(TestEnvelope.EmptyEnvironment, reservedCgroup: leaf))
                Assert.Equal("worker", delegated.CgroupKind);
            var container = Assert.IsType<PostMergeContainer>(Detect(false, true));
            var stages = new ProjectExecutionStage[]
            {
                new("large", ProjectStageKind.Test, "suite", new(16384)),
                new("small", ProjectStageKind.Test, "smoke", new(4096)),
            };
            var refusal = container.CheckPlan("demo", stages);
            Assert.Contains("8192", refusal);
            Assert.Contains("16384", refusal);
            File.WriteAllText(max, "16384");
            Assert.Null(container.CheckPlan("demo", stages));
            using var command = WorkerCgroup.PrepareTestCommand(TestEnvelope.EmptyEnvironment, _ => { },
                containerCgroup: container.DirectoryPath);
            Assert.Equal("container", command.CgroupKind);
            Assert.Equal("sh", command.Launch("sh", []).FileName);
            Assert.Equal("container", command.Environment["TEST_ENVELOPE_CGROUP"]);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Container_counters_are_command_deltas_and_a_prior_peak_is_labelled()
    {
        var leaf = Directory.CreateTempSubdirectory();
        void Write(string file, string value) => File.WriteAllText(Path.Combine(leaf.FullName, file), value);
        try
        {
            Write("memory.max", "8192");
            Write("memory.current", "625");
            Write("memory.peak", "2048");
            Write("memory.events", "low 1\noom_group_kill 4\nhigh 9\nmax 35\noom 1\noom_kill 1\n");
            Write("memory.pressure", "some total=20\nfull total=5\n");
            using var command = new TestCommandEnvelope(TestEnvelope.EmptyEnvironment, containerCgroup: leaf.FullName);
            Write("memory.events", "low 3\noom_group_kill 4\nhigh 12\nmax 39\noom 3\noom_kill 2\n");
            Write("memory.pressure", "some total=50\nfull total=15\n");
            var memory = command.MeasureMemory()!;
            Assert.Equal(8192, memory.MaxBytes);
            Assert.Equal(2, memory.LowEvents);
            Assert.Equal(0, memory.OomGroupKills);
            Assert.Equal(3, memory.HighEvents);
            Assert.Equal(4, memory.MaxEvents);
            Assert.Equal(2, memory.OomEvents);
            Assert.Equal(1, memory.OomKills);
            Assert.Equal(30, memory.PartialStallMicroseconds);
            Assert.Equal(10, memory.FullStallMicroseconds);
            Assert.Equal(2048, memory.ContainerLifetimePeakBytes);
            Assert.Null(memory.PeakBytes);
            Assert.Equal(625, memory.SampledRunPeakBytes);
            Write("memory.peak", "4096");
            Assert.Equal(4096, command.MeasureMemory()!.PeakBytes);
            using var next = new TestCommandEnvelope(TestEnvelope.EmptyEnvironment, containerCgroup: leaf.FullName);
            Assert.Equal(0, next.MeasureMemory()!.OomKills);
        }
        finally { leaf.Delete(true); }
    }

    [Fact]
    public void Container_refuses_a_check_during_coding_or_a_pending_claim_and_refuses_claims_until_release()
    {
        var role = new PostMergeContainer("unused");
        var occupied = 0;
        using (var pending = role.TryClaimCoding(() => occupied = 1))
        {
            Assert.NotNull(pending);
            Assert.Null(role.TryStartCheck(() => 0));
        }
        Assert.Null(role.TryStartCheck(() => occupied));
        using (var check = role.TryStartCheck(() => 0))
        {
            Assert.NotNull(check);
            Assert.Null(role.TryClaimCoding());
            Assert.Null(role.TryStartCheck(() => 0));
        }
        using var next = role.TryClaimCoding();
        Assert.NotNull(next);
    }

    [Fact]
    public async Task Review_without_a_delegated_owner_preserves_its_command_shape()
    {
        await WorkerCgroup.RunReviewCommandsAsync(null, () =>
        {
            using var envelope = WorkerCgroup.PrepareTestCommand(
                TestEnvelope.EmptyEnvironment, _ => { }, processorCount: 1);
            var fingerprint = envelope.Fingerprint(TestEnvelope.EmptyEnvironment, "suite=1");
            Assert.Equal(OperatingSystem.IsLinux() ? "unavailable" : "none", fingerprint.CgroupKind);
            Assert.Equal(1, fingerprint.ProcessorCount);
            Assert.Null(fingerprint.CpuMax);
            Assert.Equal("fixture", envelope.Launch("fixture", []).FileName);
            return Task.FromResult(true);
        });
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public void Missing_delegation_is_recorded_without_refusing_the_command()
    {
        using var envelope = WorkerCgroup.PrepareTestCommand(TestEnvelope.EmptyEnvironment, _ => { });
        var fingerprint = envelope.Fingerprint(TestEnvelope.EmptyEnvironment, "suite=1");
        Assert.Contains(fingerprint.CgroupKind, new[] { "worker", "unavailable", "none" });
        Assert.Equal(TestEnvelope.ProcessorCount, fingerprint.ProcessorCount);
        Assert.Equal(fingerprint.CgroupKind == "worker" ? TestEnvelope.CpuMax : null, fingerprint.CpuMax);
        var home = envelope.Environment["HOME"]!;
        Assert.True(Directory.Exists(home));
        envelope.Dispose();
        Assert.False(Directory.Exists(home));
    }
}
