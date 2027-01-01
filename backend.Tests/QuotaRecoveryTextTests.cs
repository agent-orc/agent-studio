using AgentStudio.Cli;
using AgentStudio.Shared;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the text is a pure function; every test passes its own "now".
public sealed class QuotaRecoveryTextTests
{
    private static readonly DateTime Now = new(2026, 12, 27, 2, 50, 0, DateTimeKind.Utc);

    private static QuotaSnapshot Reading(DateTime at) => new()
    {
        FetchedAt = at, Windows = [new QuotaWindow { Label = "Weekly", UsedPct = 12 }]
    };

    [Fact]
    public void Without_any_observation_only_the_missing_reading_is_named()
        => Assert.Equal("There is no Codex quota reading yet.", QuotaRecoveryText.Facts("codex", null, null, Now));

    [Fact]
    public void An_expired_reading_without_a_failed_try_names_only_the_reading()
        => Assert.Equal("The last Claude quota reading is from 02:30 UTC (week 12 %).",
            QuotaRecoveryText.Facts("claude", Reading(Now.AddMinutes(-20)), null, Now));

    [Fact]
    public void An_earlier_day_is_named_and_an_unknown_host_is_left_out()
        => Assert.Equal("The last Claude quota reading is from 2026-12-26 02:50 UTC (week 12 %). The last try failed at 02:48 UTC.",
            QuotaRecoveryText.Facts("claude", Reading(Now.AddDays(-1)),
                new QuotaSnapshot { ProbeFailedAt = Now.AddMinutes(-2) }, Now));
}
