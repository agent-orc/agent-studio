using AgentStudio.Benchmarks;
using Xunit;

namespace AgentStudio.Tests;

public sealed class BenchLimitPolicyTests
{
    [Theory]
    [InlineData(99, 59, null)]
    [InlineData(100, 59, "budget-reached")]
    [InlineData(101, 59, "budget-reached")]
    [InlineData(99, 60, "time-reached")]
    [InlineData(100, 60, "time-reached")]
    public void Reached_uses_inclusive_limits(long tokens, int minutes, string? expected)
    {
        var started = DateTimeOffset.UnixEpoch;
        var run = new BenchRun(Guid.NewGuid(), new("repository", "main", "v1", new string('a', 64)),
            "commit", "static-web", new("variant", "template", new Dictionary<string, BenchMemberSettings>()),
            100, 1, "project", BenchRunStates.Running, started, started);
        Assert.Equal(expected, BenchLimitPolicy.Reached(run, started.AddMinutes(minutes), tokens));
        Assert.Null(BenchLimitPolicy.Reached(run with { State = BenchRunStates.Failed }, started.AddMinutes(minutes), tokens));
    }
}
