using AgentStudio.Pipeline;
using Xunit;

namespace AgentStudio.Tests;

public sealed class IntegrationConflictRoundCountsTests
{
    [Fact]
    public void CountsFencedStartsAndDurableOutcomesByUtcDayWithoutCountingReplays()
    {
        var midnight = DateTime.UnixEpoch.AddDays(1);
        var savedAt = midnight.AddMinutes(-3).ToString("O");
        var queued = new TimelineEvent
        {
            Kind = TimelineEventKinds.IntegrationRecoveryQueued,
            Ts = midnight.AddMinutes(-2),
            Details = new()
            {
                ["conflictedFiles"] = "docs/shared.md",
                [IntegrationRecoveryBudget.HandoffPromptKey] = "hash",
                [IntegrationRecoveryBudget.HandoffSavedAtKey] = savedAt,
            },
        };
        var started = new TimelineEvent
        {
            Kind = TimelineEventKinds.FollowUpConsumed,
            Ts = midnight.AddMinutes(-1),
            RunId = "conflict",
            Details = new() { ["promptSha256"] = "hash", ["savedAt"] = savedAt },
        };
        var terminal = new TimelineEvent
        {
            Kind = TimelineEventKinds.AgentRunFinished,
            Ts = midnight.AddMinutes(3),
            RunId = started.RunId,
            Details = new() { ["integrationConflictResolved"] = "true", ["timedOut"] = "true" },
        };
        TimelineEvent[] card =
        [
            queued, started, started, terminal, terminal,
            started with { RunId = "different-intent", Details = new() { ["promptSha256"] = "hash", ["savedAt"] = "later" } },
            terminal with { RunId = "different-intent" },
        ];
        TimelineEvent[] gateRetry =
        [
            queued with { Details = new(queued.Details!) { ["conflictedFiles"] = "" } }, started, terminal,
        ];

        var day = DateOnly.FromDateTime(midnight);
        Assert.Equal(new(day.AddDays(-1), 1, 0, 0), IntegrationConflictRoundCounts.Read(day.AddDays(-1), [card, gateRetry]));
        Assert.Equal(new(day, 0, 1, 1), IntegrationConflictRoundCounts.Read(day, [card, gateRetry]));
    }

    [Theory]
    [InlineData("done", "", 0)]
    [InlineData("mechanicalfallback", "Fresh attempt required (resume-duration-ceiling).", 1)]
    [InlineData("mechanicalfallback", "Fresh attempt required (resume-token-ceiling).", 0)]
    public void HistoricalReceiptsCountRecordedDurationExpiry(string status, string reason, int timedOut)
    {
        var now = DateTime.UnixEpoch;
        var savedAt = now.ToString("O");
        TimelineEvent[] card =
        [
            new() { Kind = TimelineEventKinds.IntegrationRecoveryQueued, Ts = now, Details = new()
            {
                ["conflictedFiles"] = "shared.md",
                [IntegrationRecoveryBudget.HandoffPromptKey] = "hash",
                [IntegrationRecoveryBudget.HandoffSavedAtKey] = savedAt,
            } },
            new() { Kind = TimelineEventKinds.FollowUpConsumed, Ts = now, RunId = "conflict", Details = new()
            {
                ["promptSha256"] = "hash", ["savedAt"] = savedAt,
            } },
            new() { Kind = TimelineEventKinds.AgentRunFinished, Ts = now, RunId = "conflict", Details = new()
            {
                ["status"] = status, ["reason"] = reason, ["resultSha"] = "reported-result",
            } },
        ];

        var day = DateOnly.FromDateTime(now);
        Assert.Equal(new(day, 1, 0, timedOut), IntegrationConflictRoundCounts.Read(day, [card]));
    }
}
