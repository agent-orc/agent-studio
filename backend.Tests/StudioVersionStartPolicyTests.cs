using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5537: the seven rules in their order, and the earliest time of each wait.</summary>
// clock-independent: the policy gets every time as a value.
public sealed class StudioVersionStartPolicyTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly StudioVersionOwnerFact StoredData = new("stored-data", "TaskServerStore",
        JsonSerializer.SerializeToElement(48), JsonSerializer.SerializeToElement(49));

    // 18:00 in Berlin.
    private static readonly StudioVersionStartFacts Free = new(Utc("2026-12-28T17:00"), Berlin,
        new(3, TimeSpan.FromHours(3), new(21, 0), new(7, 0)), HoldOn: false, HoldFile: false, HoldOffAt: null, WaysBack: [],
        Refused: false, OwnerFacts: [], StartedByOwner: false, Versions: []);

    /// <summary>One change of the facts per rule, in the order of the rules. Every change alone triggers its rule.</summary>
    private static readonly (string Rule, Func<StudioVersionStartFacts, StudioVersionStartFacts> Apply)[] Rules =
    [
        ("hold", facts => facts with { HoldOn = true }),
        ("two-ways-back", facts => facts with { WaysBack = [facts.Now.AddHours(-1), facts.Now.AddHours(-23)] }),
        ("refused", facts => facts with { Refused = true }),
        ("needs-owner", facts => facts with { OwnerFacts = [StoredData] }),
        ("versions-per-day", facts => facts with { Versions = [.. facts.Versions, BerlinHour(9), BerlinHour(5), BerlinHour(1)] }),
        ("distance", facts => facts with { Versions = [.. facts.Versions, facts.Now.AddHours(-2)] }),
        ("quiet-time", facts => facts with { Limits = facts.Limits with { QuietFrom = new(19, 0) } }),
        ("may-start", facts => facts),
    ];

    public static TheoryData<int> RuleNumbers => new(Enumerable.Range(0, Rules.Length));
    public static TheoryData<int> Neighbours => new(Enumerable.Range(0, Rules.Length - 1));

    [Theory]
    [MemberData(nameof(RuleNumbers))]
    public void Every_rule_decides_alone(int rule) => Assert.Equal(Rules[rule].Rule, Name(Rules[rule].Apply(Free)));

    [Theory]
    [MemberData(nameof(Neighbours))]
    public void The_earlier_of_two_neighbours_wins(int rule)
        => Assert.Equal(Rules[rule].Rule, Name(Rules[rule].Apply(Rules[rule + 1].Apply(Free))));

    [Fact]
    public void The_file_holds_like_the_setting() => Assert.Equal("hold", Name(Free with { HoldFile = true }));

    [Theory]
    [InlineData(1, 23, null, "two-ways-back")]
    [InlineData(1, 24, null, "may-start")]
    // The hold was turned off after both, between them, and before them.
    [InlineData(1, 2, 0.5, "may-start")]
    [InlineData(1, 3, 2.0, "may-start")]
    [InlineData(1, 2, 3.0, "two-ways-back")]
    public void Ways_back_count_for_a_day_and_since_the_hold_was_turned_off(double first, double second, double? off, string expected)
        => Assert.Equal(expected, Name(Free with
        {
            WaysBack = [Free.Now.AddHours(-first), Free.Now.AddHours(-second)],
            HoldOffAt = off is { } hours ? Free.Now.AddHours(-hours) : null,
        }));

    [Fact]
    public void Holds_and_refusals_have_no_earliest_time_and_the_Owner_gets_the_facts()
    {
        foreach (var rule in Rules[..3])
            Assert.Null(StudioVersionStartPolicy.Decide(rule.Apply(Free)).EarliestUtc);
        var decision = StudioVersionStartPolicy.Decide(Free with { OwnerFacts = [StoredData] });
        Assert.Equal((StudioVersionStart.NeedsOwner, null, null), (decision.Result, decision.Reason, decision.EarliestUtc));
        Assert.Equal([StoredData], decision.Facts);
    }

    [Fact]
    public void A_start_by_the_Owner_replaces_only_the_Owner_rule()
    {
        var started = Free with { OwnerFacts = [StoredData], StartedByOwner = true };
        Assert.Equal("may-start", Name(started));
        foreach (var rule in Rules.Where(rule => rule.Rule is not ("needs-owner" or "may-start")))
            Assert.Equal(rule.Rule, Name(rule.Apply(started)));
    }

    [Fact]
    public void The_day_and_the_distance_end_at_local_midnight_and_after_the_hours()
    {
        // 23:30 in Berlin on the day before does not count for today.
        var threeWithYesterday = new[] { Utc("2026-12-27T22:30"), BerlinHour(1), BerlinHour(5) };
        Assert.Equal("may-start", Name(Free with { Versions = threeWithYesterday }));
        Assert.Equal(Utc("2026-12-28T23:00"),
            StudioVersionStartPolicy.Decide(Free with { Versions = [.. threeWithYesterday, BerlinHour(9)] }).EarliestUtc);

        Assert.Equal(Free.Now.AddMinutes(1),
            StudioVersionStartPolicy.Decide(Free with { Versions = [Free.Now.AddMinutes(-179)] }).EarliestUtc);
        Assert.Equal("may-start", Name(Free with { Versions = [Free.Now.AddHours(-3)] }));
    }

    [Theory]
    // 65 minutes for the switch and 30 for the watch end exactly at 21:00.
    [InlineData("2026-12-28T18:25", null)]
    [InlineData("2026-12-28T18:26", "2026-12-29T06:00")]
    [InlineData("2026-12-28T23:30", "2026-12-29T06:00")]
    [InlineData("2026-12-29T05:59", "2026-12-29T06:00")]
    [InlineData("2026-12-29T06:00", null)]
    // The clock goes from 02:00 to 03:00 in this night.
    [InlineData("2026-03-28T22:00", "2026-03-29T05:00")]
    // And from 03:00 to 02:00 in this one.
    [InlineData("2026-10-24T21:00", "2026-10-25T06:00")]
    public void The_watch_ends_before_the_quiet_time(string now, string? end)
        => Assert.Equal(end is null ? null : Utc(end), StudioVersionStartPolicy.Decide(Free with { Now = Utc(now) }).EarliestUtc);

    [Theory]
    [InlineData(12, 14, "2026-12-28T09:24", null)]
    [InlineData(12, 14, "2026-12-28T09:26", "2026-12-28T13:00")]
    [InlineData(12, 14, "2026-12-28T13:00", null)]
    [InlineData(12, 12, "2026-12-28T11:00", null)]
    public void The_quiet_time_can_lie_within_a_day_or_be_off(int from, int until, string now, string? end)
        => Assert.Equal(end is null ? null : Utc(end), StudioVersionStartPolicy.Decide(Free with
        {
            Now = Utc(now), Limits = Free.Limits with { QuietFrom = new(from, 0), QuietUntil = new(until, 0) },
        }).EarliestUtc);

    [Fact]
    public void A_quiet_time_that_ends_in_the_skipped_hour_ends_after_it()
        => Assert.Equal(Utc("2026-03-29T01:00"), StudioVersionStartPolicy.Decide(Free with
        {
            Now = Utc("2026-03-28T22:00"), Limits = Free.Limits with { QuietUntil = new(2, 30) },
        }).EarliestUtc);

    private static string Name(StudioVersionStartFacts facts)
    {
        var decision = StudioVersionStartPolicy.Decide(facts);
        return decision.Reason ?? JsonSerializer.SerializeToElement(decision.Result).GetString()!;
    }

    /// <summary>An hour of 28 December in Berlin.</summary>
    private static DateTimeOffset BerlinHour(int hour) => new(2026, 12, 28, hour, 0, 0, TimeSpan.FromHours(1));

    private static DateTimeOffset Utc(string time)
        => DateTimeOffset.Parse(time + "Z", System.Globalization.CultureInfo.InvariantCulture);
}
