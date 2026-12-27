using AgentStudio.Runner;
using AgentStudio.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class SteeringFeedbackProjectionTests
{
    [Fact]
    public void Stopped_local_attempt_is_visible_on_card_with_distinct_authority_key()
    {
        var now = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc);
        var authority = new AttemptAuthorityService(
            NullLogger<AttemptAuthorityService>.Instance, () => now);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, () => now);
        var stops = new RemoteRunStopRequestStore(() => now);
        var local = new LocalRunClaimAdapter(leases,
            new RunnerIdentity("local", "local", "host", "backend", "token", "1"),
            NullLogger.Instance, stops);
        var lease = local.TryAcquire("AGT-3190", () => { }).Lease!;
        stops.Record("AGT-3190", RemoteRunStopReasons.User,
            lease.AttemptId, "operator", lease.FencingToken, "stop-card");
        Assert.True(local.StopRequested("AGT-3190"));
        local.Release("AGT-3190");

        var task = new TaskInfo
        {
            Key = "AGT-3190",
            TaskKey = "project::AGT-3190",
            State = "3-in-progress",
        };
        var feedback = new SteeringFeedbackProjection(authority, stops).Build(task);
        Assert.Contains(feedback.History,
            fact => fact.Kind == "run" && fact.State == "stopped");
        Assert.Contains(feedback.History,
            fact => fact.CommandId == "stop-card" && fact.State == "consumed");
    }

    [Theory]
    [InlineData(true, "consumed")]
    [InlineData(false, "rejected")]
    public void Settled_stop_receipt_does_not_claim_run_recovery(bool observed, string terminalState)
    {
        // clock-independent: the fixed instant is injected into both receipt stores.
        var now = new DateTime(2026, 10, 7, 8, 0, 0, DateTimeKind.Utc);
        var stops = new RemoteRunStopRequestStore(() => now);
        stops.Record("AGT-2938", "operator stop", "attempt-1", "operator", 4, "stop-1");
        if (observed)
        {
            now = now.AddMinutes(1);
            stops.Observe("AGT-2938", "attempt-1", 4);
        }
        now = now.AddMinutes(1);
        stops.Clear("AGT-2938", "attempt-1", 4);

        var authority = new AttemptAuthorityService(
            NullLogger<AttemptAuthorityService>.Instance, () => now);
        var projection = new SteeringFeedbackProjection(authority, stops);
        var task = new TaskInfo { TaskKey = "AGT-2938", State = "3-in-progress" };

        var feedback = projection.Build(task);
        var terminal = Assert.Single(feedback.History,
            fact => fact.Identity == "stop:stop-1:terminal");
        Assert.Equal(terminalState, terminal.State);
        Assert.Equal("stop-1", terminal.CommandId);
        Assert.Equal("attempt-1", terminal.AttemptId);
        Assert.DoesNotContain(feedback.History, fact => fact.State == "recovered");

        var timeline = SteeringFeedbackProjection.Timeline(feedback);
        var terminalEvent = Assert.Single(timeline,
            entry => entry.Details?.GetValueOrDefault("identity") == terminal.Identity);
        Assert.Equal(terminalState, terminalEvent.Details!["state"]);
    }

    [Fact]
    public void Kept_history_is_rebuilt_only_for_a_changed_source_of_the_card()
    {
        var now = new DateTime(2026, 10, 7, 8, 0, 0, DateTimeKind.Utc);
        var folder = Directory.CreateTempSubdirectory("steering-history-").FullName;
        try
        {
            var stops = new RemoteRunStopRequestStore(() => now);
            var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance, () => now);
            var projection = new SteeringFeedbackProjection(authority, stops);
            TaskInfo[] cards =
            [
                new() { Key = "AGT-1", TaskKey = "p::AGT-1", FolderPath = Path.Combine(folder, "one") },
                new() { Key = "AGT-2", TaskKey = "p::AGT-2", FolderPath = Path.Combine(folder, "two") },
            ];
            var run = authority.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 60, "run-1").RunAttempt!;
            var first = projection.ReadHistories(cards);
            Assert.Equal(2, projection.HistoryBuilds);

            // A heartbeat is a stored write, but no fact of the history changes.
            Assert.Equal(AttemptWriteStatus.Accepted, authority.RenewRun(Write(run, "renew"), "runner", 60).Status);
            Assert.Equal(first.Select(history => history.Revision),
                projection.ReadHistories(cards).Select(history => history.Revision));

            // A stop receipt changes its own card only.
            stops.Record("AGT-2", "operator stop", "attempt-x", "operator", 4, "stop-2");
            var stopped = projection.ReadHistories(cards);
            Assert.Equal(first[0].Revision, stopped[0].Revision);
            Assert.Contains(stopped[1].Facts, fact => fact.CommandId == "stop-2");
            Assert.Equal(3, projection.HistoryBuilds);

            // The settlement file of an accepted review moves without an attempt write.
            authority.SettleRun(new SettleRunAttemptRequest { Write = Write(run, "settle"), Outcome = "done", ResultSha = "sha-a" });
            var review = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
                "AGT-1", "PROJ-1", "sha-a", run.AttemptId, "req", "policy", [], "review-1")).ReviewAttempt!;
            var claimed = authority.ClaimReview(review.AttemptId, "reviewer", "host", 60, "claim").ReviewAttempt!;
            Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleReview(new SettleReviewAttemptRequest(
                new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "report"),
                "sha-a", ReviewTerminalOutcome.Pass)).Status);
            Assert.Equal("requested", Settlement().State);
            RemoteDeliverySettlementStore.Write(cards[0].FolderPath, new RemoteDeliverySettlementRecord
            {
                TaskKey = "AGT-1", ReviewAttemptId = review.AttemptId, Stage = RemoteDeliverySettlementStage.LaneSettled,
            });
            Assert.Equal("recovered", Settlement().State);

            SteeringFeedbackFact Settlement() => Assert.Single(projection.ReadHistories(cards)[0].Facts,
                fact => fact.Kind == "settlement");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static AttemptWriteReference Write(RunAttemptDto run, string key)
        => new(run.AttemptId, run.LastFence, run.AuthorityEpoch, key);
}
