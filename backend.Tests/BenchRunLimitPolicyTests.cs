using AgentStudio.Bench;
using Xunit;

namespace AgentStudio.Tests;

public sealed class BenchRunLimitPolicyTests
{
    [Theory]
    [InlineData(9, 59, BenchRunStates.Running, null)]
    [InlineData(10, 59, BenchRunStates.Running, BenchRunStates.BudgetReached)]
    [InlineData(11, 59, BenchRunStates.Running, BenchRunStates.BudgetReached)]
    [InlineData(9, 60, BenchRunStates.Running, BenchRunStates.TimeReached)]
    [InlineData(10, 60, BenchRunStates.Running, BenchRunStates.TimeReached)]
    [InlineData(11, 61, BenchRunStates.BudgetReached, null)]
    [InlineData(11, 61, BenchRunStates.TimeReached, null)]
    [InlineData(11, 61, BenchRunStates.Created, null)]
    [InlineData(11, 61, BenchRunStates.Failed, null)]
    [InlineData(11, 61, BenchRunStates.Finished, null)]
    public void Limits_are_inclusive_and_terminal_states_are_latched(long tokens, int minutes, string state, string? expected)
    {
        var start = DateTimeOffset.UnixEpoch;
        var run = new BenchRun(Guid.Empty, new("kit", "main", "v1", new string('0', 64)), "static-web",
            new("variant", "template", new Dictionary<string, BenchMember>()),
            10, 1, "bench-test", state, start, start);
        Assert.Equal(expected, BenchRunStates.Limit(run, tokens, start.AddMinutes(minutes)));
    }
}
