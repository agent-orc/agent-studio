using AgentStudio.Runner;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-4780: the bounded in-memory record behind <c>GET /api/operator/claim-decisions</c>.</summary>
public sealed class RemoteClaimDecisionLogTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 6, 23, 53, 0, TimeSpan.Zero);

    [Fact]
    public void Replays_a_head_card_refused_with_a_pending_completion_while_cards_behind_it_are_claimed()
    {
        var clock = new FakeTimeProvider(Start);
        var log = new RemoteClaimDecisionLog(clock);
        // The refusal repeats every 7 seconds for seven minutes; it is one entry with a count.
        for (var tick = 0; tick < 60; tick++)
        {
            log.Rejected("runner-k", "kori-coding", "agent-studio", "AGT-4745", "completion-pending",
                "The current attempt owns pending completion.", leaseRefused: true);
            clock.Advance(TimeSpan.FromSeconds(7));
        }
        log.Claimed("runner-k", "kori-coding", "agent-studio", "AGT-4753");
        log.Rejected("runner-o", "other-coding", "agent-studio", "AGT-4754", "project-concurrency-full", "2/2 cards running");

        var refusal = Assert.Single(log.Read(runner: "kori-coding", taskKey: "AGT-4745"));
        Assert.Equal(RemoteClaimDecisionKinds.LeaseRefused, refusal.Kind);
        Assert.Equal(60, refusal.Count);
        Assert.Equal(Start.UtcDateTime, refusal.FirstAtUtc);
        Assert.Equal(Start.UtcDateTime.AddSeconds(59 * 7), refusal.LastAtUtc);

        var kori = log.Read(runner: "kori-coding");
        Assert.Equal(["AGT-4745", "AGT-4753"], kori.Select(entry => entry.TaskKey));
        Assert.Equal(RemoteClaimDecisionKinds.Claimed, kori[1].Kind);
        Assert.Equal(3, log.Read().Count);
        Assert.Single(log.Read(runner: "runner-o"));
        Assert.Equal(["AGT-4753", "AGT-4754"],
            log.Read(sinceUtc: clock.GetUtcNow().UtcDateTime.AddSeconds(-1)).Select(entry => entry.TaskKey));
    }

    [Fact]
    public void Keeps_at_most_the_capacity_per_runner_and_drops_the_oldest_entries_first()
    {
        var clock = new FakeTimeProvider(Start);
        var log = new RemoteClaimDecisionLog(clock);
        var total = RemoteClaimDecisionLog.CapacityPerRunner + 25;
        for (var index = 0; index < total; index++)
        {
            log.Rejected("runner-k", "kori-coding", "agent-studio", $"AGT-{index}", "quota-admission", "wait");
            clock.Advance(TimeSpan.FromMilliseconds(10));
        }
        log.Claimed("runner-o", "other-coding", "agent-studio", "AGT-9999");

        var kept = log.Read(runner: "kori-coding");
        Assert.Equal(RemoteClaimDecisionLog.CapacityPerRunner, kept.Count);
        Assert.Equal("AGT-25", kept[0].TaskKey);
        Assert.Equal($"AGT-{total - 1}", kept[^1].TaskKey);
        Assert.Single(log.Read(runner: "other-coding"));
    }

    [Fact]
    public void Forgets_entries_older_than_the_retention_and_bounds_the_number_of_runners()
    {
        var clock = new FakeTimeProvider(Start);
        var log = new RemoteClaimDecisionLog(clock);
        log.Claimed("runner-old", "old-coding", "agent-studio", "AGT-1");
        clock.Advance(RemoteClaimDecisionLog.Retention + TimeSpan.FromSeconds(1));
        log.Claimed("runner-k", "kori-coding", "agent-studio", "AGT-2");
        Assert.Equal(["AGT-2"], log.Read().Select(entry => entry.TaskKey));

        for (var index = 0; index < RemoteClaimDecisionLog.MaxRunners + 3; index++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            log.Claimed($"runner-{index}", $"host-{index}", "agent-studio", $"AGT-{100 + index}");
        }
        var runners = log.Read().Select(entry => entry.RunnerName).Distinct().ToArray();
        Assert.Equal(RemoteClaimDecisionLog.MaxRunners, runners.Length);
        Assert.DoesNotContain("kori-coding", runners);
        Assert.Contains($"host-{RemoteClaimDecisionLog.MaxRunners + 2}", runners);
    }

    [Fact]
    public void Starvation_summaries_are_fleet_entries_filtered_to_readable_projects_and_the_named_card()
    {
        var log = new RemoteClaimDecisionLog(new FakeTimeProvider(Start));
        log.Starvation(3, 7, [
            new("agent-studio", "AGT-4745", "completion-pending: The current attempt owns pending completion."),
            new("agent-studio", "AGT-4753", RemoteQueueStarvationCauses.NoRefusalRecorded),
            new("secret-project", "SEC-1", "quota-wait codex Weekly"),
        ], null);
        log.Rejected("runner-s", "kori-coding", "secret-project", "SEC-1", "quota-admission", "wait");

        var visible = log.Read(runner: "kori-coding", canSee: project => project != "secret-project");
        var summary = Assert.Single(visible);
        Assert.Equal(RemoteClaimDecisionKinds.Starvation, summary.Kind);
        Assert.Equal(7, summary.AvailableSlots);
        Assert.Equal(["AGT-4745", "AGT-4753"], summary.Causes!.Select(cause => cause.TaskKey));

        var forCard = Assert.Single(log.Read(taskKey: "agt-4753"));
        Assert.Equal(["AGT-4753"], forCard.Causes!.Select(cause => cause.TaskKey));
        Assert.Empty(log.Read(taskKey: "SEC-1", canSee: project => project != "secret-project"));
    }

    [Fact]
    public void Watchdog_records_a_starvation_summary_and_its_recovery()
    {
        var log = new RemoteClaimDecisionLog(new FakeTimeProvider(Start));
        var watchdog = new RemoteQueueStarvationWatchdog(null!, null!, null!, new ConfigurationBuilder().Build(),
            NullLogger<RemoteQueueStarvationWatchdog>.Instance, claimDecisions: log);
        var acute = new RemoteQueueStarvationSnapshot
        {
            Active = true, WaitingTaskCount = 1, AvailableSlots = 7, ObservedAt = Start.UtcDateTime,
            Items = [new RemoteQueueStarvationItem { TaskKey = "AGT-4745", ProjectName = "agent-studio",
                LastRejection = new() { Code = "completion-pending", Reason = "pending completion" } }],
        };

        watchdog.PublishLogTransition(new RemoteQueueStarvationSnapshot(), acute, Start.UtcDateTime);
        watchdog.PublishLogTransition(acute, new RemoteQueueStarvationSnapshot(), Start.UtcDateTime.AddMinutes(1));

        var entries = log.Read();
        Assert.Equal([RemoteClaimDecisionKinds.Starvation, RemoteClaimDecisionKinds.StarvationRecovered],
            entries.Select(entry => entry.Kind));
        Assert.Equal("completion-pending: pending completion", Assert.Single(entries[0].Causes!).Cause);
    }
}
