using AgentStudio.Clients;

using Xunit;

namespace AgentStudio.Tests;

public sealed class HostStartMemoryPolicyTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly DateTime Now = new(2026, 12, 27, 4, 5, 0, DateTimeKind.Utc);
    private static readonly DateTime FirstStart = new(2026, 12, 27, 4, 3, 5, DateTimeKind.Utc);

    private static HostStartMemoryFacts Facts(long available, int active, int recent, TimeSpan? age = null)
        => new("kori-docker", new(47 * GiB, available * GiB, Now - (age ?? TimeSpan.Zero)),
            active, recent, recent > 0 ? FirstStart : null, Now);

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public void Recent_starts_reserve_the_memory_the_reading_does_not_show_yet(int recent, bool admitted)
    {
        var verdict = HostStartMemoryPolicy.Decide(new(), Facts(40, recent, recent));

        Assert.Equal(admitted, verdict.Admitted);
        Assert.Equal(admitted ? "admitted" : "host-start-memory", verdict.ReasonCode);
    }

    [Fact]
    public void Refusal_names_the_figures_and_the_next_check()
        => Assert.Equal("kori-docker: 5 runs started in the last 10 minutes reserve 30.0 GiB; 3.0 of 47.0 GiB remain, "
            + "the next run needs 6.0 GiB and 7.1 GiB must stay free; next check at 04:13:05Z",
            HostStartMemoryPolicy.Decide(new(), Facts(33, 5, 5)).Detail);

    [Fact]
    public void Settled_runs_that_use_the_memory_wait_for_the_next_reading()
    {
        var verdict = HostStartMemoryPolicy.Decide(new(), Facts(12, 5, 0));

        Assert.False(verdict.Admitted);
        Assert.EndsWith("next check at the next memory reading", verdict.Detail);
    }

    [Fact]
    public void Machine_without_an_active_run_is_admitted()
        => Assert.True(HostStartMemoryPolicy.Decide(new(), Facts(12, 0, 0)).Admitted);

    [Fact]
    public void Exact_floor_is_admitted()
    {
        // 100 GiB total: 15 GiB must stay free after the next 6 GiB.
        var facts = new HostStartMemoryFacts("host", new(100 * GiB, 21 * GiB, Now), 1, 0, null, Now);

        Assert.True(HostStartMemoryPolicy.Decide(new(), facts).Admitted);
        Assert.False(HostStartMemoryPolicy.Decide(new(), facts with
        {
            Reading = new(100 * GiB, 21 * GiB - 1, Now),
        }).Admitted);
    }

    [Fact]
    public void Missing_or_stale_reading_is_admitted_and_says_so()
    {
        var stale = HostStartMemoryPolicy.Decide(new(), Facts(1, 5, 5, TimeSpan.FromMinutes(4)));
        var missing = HostStartMemoryPolicy.Decide(new(), Facts(1, 5, 5) with { Reading = null });

        Assert.All([stale, missing], verdict =>
        {
            Assert.True(verdict.Admitted);
            Assert.Equal("no fresh memory reading", verdict.Detail);
        });
        Assert.False(HostStartMemoryPolicy.Decide(new(), Facts(1, 5, 5, TimeSpan.FromMinutes(3))).Admitted);
    }

    [Fact]
    public void Zero_reservation_switches_the_rule_off()
        => Assert.True(HostStartMemoryPolicy.Decide(new(ReservedMemoryMiB: 0), Facts(1, 14, 14)).Admitted);
}
