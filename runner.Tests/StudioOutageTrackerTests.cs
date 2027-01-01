using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>AGT-5350: each branch of the pure outage rules, without I/O or a clock.</summary>
public sealed class StudioOutageTrackerTests
{
    // clock-independent: the rules receive every instant as an argument.
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 11, 44, 0, TimeSpan.Zero);
    private static readonly StudioCheckResult Refused = new(false, StudioOutageSymptoms.NoConnection, "Connection refused");
    private static readonly IReadOnlyList<string> Channels = [FileLogStudioOutageChannel.ChannelName, WebhookStudioOutageChannel.ChannelName];

    private static StudioWatchOptions Options(int threshold = 5, bool handover = true) => new()
    {
        HealthUrl = new Uri("https://studio.example/healthz"),
        StateFile = "unused", LogFile = "unused", WatcherHost = "kori",
        FailureThreshold = threshold, Handover = handover,
    };

    private static void Observe(StudioWatchState state, StudioCheckResult result, int minute, StudioWatchOptions? options = null)
        => StudioOutageTracker.Observe(state, result, Start.AddMinutes(minute), options ?? Options(), Channels, $"outage-{minute}");

    [Fact]
    public void Failures_below_the_threshold_open_nothing_and_a_success_resets_the_streak()
    {
        var state = new StudioWatchState();
        for (var minute = 0; minute < 4; minute++) Observe(state, Refused, minute);
        Assert.Equal(4, state.ConsecutiveFailures);
        Assert.Null(state.Open);

        Observe(state, StudioCheckResult.Ok, 4);
        Assert.Equal(0, state.ConsecutiveFailures);
        Assert.Null(state.StreakStartedAt);
        Assert.Empty(state.StreakSymptoms);
        Assert.Empty(state.PendingNotices);
        Assert.Empty(state.PendingHandovers);
    }

    [Fact]
    public void The_threshold_check_opens_one_outage_from_the_first_failure_with_a_notice_for_every_channel()
    {
        var state = new StudioWatchState();
        for (var minute = 0; minute < 5; minute++) Observe(state, Refused, minute);

        var open = Assert.IsType<StudioOutageRecord>(state.Open);
        Assert.Equal("outage-4", open.Id);
        Assert.Equal(Start, open.StartedAt);
        Assert.Equal(Start.AddMinutes(4), open.DetectedAt);
        Assert.Null(open.EndedAt);
        var notice = Assert.Single(state.PendingNotices);
        Assert.Equal(StudioOutageNotice.Opened, notice.Event);
        Assert.Equal(Channels, notice.Channels);
    }

    [Fact]
    public void Further_failures_extend_the_open_outage_and_collect_new_symptoms_without_a_second_notice()
    {
        var state = new StudioWatchState();
        for (var minute = 0; minute < 5; minute++) Observe(state, Refused, minute);
        Observe(state, new StudioCheckResult(false, StudioOutageSymptoms.HttpStatus(502), "HTTP 502 Bad Gateway"), 5);
        Observe(state, new StudioCheckResult(false, StudioOutageSymptoms.Timeout, null), 6);

        Assert.Equal("outage-4", state.Open!.Id);
        Assert.Equal(7, state.Open.FailedChecks);
        Assert.Equal(["no-connection", "http-502", "timeout"], state.Open.Symptoms);
        Assert.Equal("timeout", state.Open.LastDetail);
        Assert.Single(state.PendingNotices);
    }

    [Fact]
    public void A_success_closes_the_outage_queues_its_notice_and_the_handover()
    {
        var state = new StudioWatchState();
        for (var minute = 0; minute < 5; minute++) Observe(state, Refused, minute);
        Observe(state, StudioCheckResult.Ok, 31);

        Assert.Null(state.Open);
        var closed = state.PendingNotices[1];
        Assert.Equal(StudioOutageNotice.Closed, closed.Event);
        Assert.Equal(Start.AddMinutes(31), closed.Outage.EndedAt);
        Assert.Equal("31 min", StudioOutageTracker.FormatDuration(closed.Outage));
        Assert.Equal(closed.Outage, Assert.Single(state.PendingHandovers));
    }

    [Fact]
    public void Without_handover_the_closed_outage_is_only_announced()
    {
        var state = new StudioWatchState();
        var options = Options(handover: false);
        for (var minute = 0; minute < 5; minute++) Observe(state, Refused, minute, options);
        Observe(state, StudioCheckResult.Ok, 5, options);

        Assert.Equal(2, state.PendingNotices.Count);
        Assert.Empty(state.PendingHandovers);
    }

    [Fact]
    public void A_threshold_of_one_opens_on_the_first_failure()
    {
        var state = new StudioWatchState();
        Observe(state, Refused, 0, Options(threshold: 1));
        Assert.Equal("outage-0", state.Open!.Id);
    }

    [Theory]
    [InlineData(-1, "0 min")]
    [InlineData(59, "59 min")]
    [InlineData(95, "1 h 35 min")]
    public void Duration_reads_in_minutes_then_hours(int minutes, string expected)
        => Assert.Equal(expected, StudioOutageTracker.FormatDuration(new StudioOutageRecord("x", "kori", "u",
            Start, Start, Start.AddMinutes(minutes), 1, [], null)));
}
