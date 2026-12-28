using Xunit;

namespace AgentStudio.Tests;

public sealed class BetterCandidateServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 28, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Attach_ProjectsMatrixCandidateOnlyOntoReadyTask()
    {
        var service = new BetterCandidateService(
            TokenEconomy.ModelBenchmarkMatrix.Default,
            TokenEconomy.BenchmarkEvidenceCatalog.Default,
            new FixedTimeProvider(Now));
        var ready = new TaskInfo
        {
            Id = "AGT-2770",
            State = TaskStates.Ready,
            Model = "claude-haiku-5-5",
            ThinkingLevel = "max",
        };
        var settings = new ProjectSettings { BenchmarkCapabilityClass = "CodingAgent" };

        var projected = service.Attach(ready, settings);
        var candidate = Assert.Single(projected.BetterCandidates!.Candidates,
            item => item.BenchmarkType == "terminal-bench-v4.1-official-native-agents");
        Assert.Equal("gpt-6.2-sol", candidate.Model);
        Assert.Equal("terminal-bench-v4.1-official-native-agents", candidate.BenchmarkType);
        Assert.True(candidate.ScoreDelta > 0);
        Assert.True(candidate.CostDeltaUsd < 0);
        Assert.True(candidate.EvidenceAgeDays >= 0);
        Assert.Equal(BetterCandidateService.MatrixUrl, projected.BetterCandidates.MatrixUrl);
        Assert.Equal("claude-haiku-5-5", projected.Model);
        Assert.Equal("max", projected.ThinkingLevel);

        Assert.Null(service.Attach(ready with { Model = "gpt-5.6-sol" }, settings).BetterCandidates);
        Assert.Null(service.Attach(ready with { State = TaskStates.Progress }, settings).BetterCandidates);
    }

    [Fact]
    public void FindRoute_CachesPerRouteBenchmarkAndEvidenceSnapshot()
    {
        var service = new BetterCandidateService(
            TokenEconomy.ModelBenchmarkMatrix.Default,
            TokenEconomy.BenchmarkEvidenceCatalog.Default,
            new FixedTimeProvider(Now));

        var first = service.FindRoute("claude-haiku-5-5", "max", "CodingAgent");
        var countAfterFirst = service.CachedQueryCount;
        var second = service.FindRoute("claude-haiku-5-5", "max", "CodingAgent");

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.True(countAfterFirst > 0);
        Assert.Equal(countAfterFirst, service.CachedQueryCount);
        Assert.Equal(first.EvidenceSnapshot, second.EvidenceSnapshot);
    }

    private sealed class FixedTimeProvider(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }
}
