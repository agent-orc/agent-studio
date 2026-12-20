using AgentStudio.Benchmarks;
using Xunit;

namespace AgentStudio.Tests;

public sealed class BenchScreenshotPolicyTests
{
    [Theory]
    [InlineData("P1/round-0-1400.png", true)]
    [InlineData("P5/round-12-390.png", true)]
    [InlineData("P1/kit.json", false)]
    [InlineData("P1/../kit.json", false)]
    [InlineData("../P1/round-0-1400.png", false)]
    [InlineData("p1/round-0-1400.png", false)]
    [InlineData("P1/round-0-1400.png.bak", false)]
    [InlineData("", false)]
    public void Accepts_only_the_shape_the_store_writes(string path, bool expected) =>
        Assert.Equal(expected, BenchScreenshotPolicy.IsWellFormed(path));

    [Fact]
    public void Admits_only_a_path_the_run_record_lists()
    {
        var phase = new BenchPhase("P2", "G2", "v2", "passed", Screenshots: [new(1400, "P2/round-1-1400.png")]);
        var run = new BenchRun(Guid.NewGuid(), new("repository", "main", "v1", new string('a', 64)),
            "commit", "static-web", new("variant", "template", new Dictionary<string, BenchMemberSettings>()),
            100, 1, "project", BenchRunStates.Running, DateTimeOffset.UnixEpoch, Phases: [phase]);

        Assert.True(BenchScreenshotPolicy.IsListed(run, "P2/round-1-1400.png"));
        Assert.False(BenchScreenshotPolicy.IsListed(run, "P2/round-0-1400.png"));
        Assert.False(BenchScreenshotPolicy.IsListed(run, "P2/round-1-390.png"));
        Assert.False(BenchScreenshotPolicy.IsListed(run with { Phases = null }, "P2/round-1-1400.png"));
        Assert.False(BenchScreenshotPolicy.IsListed(run with { Phases = [phase with { Screenshots = null }] }, "P2/round-1-1400.png"));
        // A record listing a path the store never writes is still refused.
        var forged = run with { Phases = [phase with { Screenshots = [new(1400, "../kit.json")] }] };
        Assert.False(BenchScreenshotPolicy.IsListed(forged, "../kit.json"));
    }
}
