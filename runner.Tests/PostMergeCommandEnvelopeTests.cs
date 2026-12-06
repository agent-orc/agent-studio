using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class PostMergeCommandEnvelopeTests
{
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
