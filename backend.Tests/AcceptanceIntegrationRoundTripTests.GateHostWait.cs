using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.Watcher;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AcceptanceIntegrationRoundTripTests
{
    /// <summary>
    /// AGT-4694: a delivery whose integration parked on a quarantined gate host
    /// keeps the integrating phase, which the watchdog used to read as an owner.
    /// Nothing integrates it, so the watchdog counts the wait from the park and
    /// escalates after its threshold with the host and the quarantine cause.
    /// </summary>
    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(5, false)]
    [InlineData(45, true)]
    public async Task Stranding_watchdog_escalates_a_delivery_waiting_for_a_quarantined_gate_host(
        int waitedMinutes, bool escalates)
    {
        var clock = VerificationFixtureAtUtc;
        var deliverySha = PublishDelivery("gate-host-wait.txt", "delivered work\n");
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview,
            seedContent: false, authorityClock: () => clock);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "enteredLaneAt",
            clock.AddMinutes(-90), NullLogger.Instance));
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "phase",
            LifecyclePhases.Integrating, NullLogger.Instance));
        deps.Scanner.InvalidateCache();
        var run = deps.Authority.GetTaskProjection(TaskKey).CurrentRunAttempt!;
        var created = deps.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            TaskKey, run.RepositoryId, deliverySha, run.AttemptId,
            AttemptAuthorityService.Hash("requirements"), AttemptAuthorityService.Hash("policy"),
            run.EvidenceDigests, "gate-host-wait-review"));
        Assert.True(created.Accepted);
        var claimed = deps.Authority.ClaimReview(created.AttemptId, "reviewer", "host", 60,
            "claim-gate-host-wait-review").ReviewAttempt!;
        Assert.True(deps.Authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence,
                claimed.AuthorityEpoch, "settle-gate-host-wait-review"),
            deliverySha, ReviewTerminalOutcome.IntegrationBranchDefect)).Accepted);
        // The park receipt the gate-environment sweep writes, stamped at the fixture clock.
        Assert.True(deps.Timeline.Append(card.FolderPath, new TimelineEvent
        {
            Ts = clock,
            Kind = TimelineEventKinds.IntegrationGateEnvironmentParked,
            Actor = TimelineActors.System,
            Summary = "Waiting for gate host gate-a: quarantined for gate-environment fault fp-node "
                + "(Tool 'node' version v24.18.0 does not match .nvmrc). Parked after 3 automatic retries.",
            Details = new() { [GateEnvironmentRetryReceipts.DeliveryShaKey] = deliverySha, ["attempts"] = "3" },
        }));

        var lifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var records = new StallInterventionStore(() => _tempDir);
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var projector = new WatcherActivityProjector(log, deps.Scanner, deps.Configuration,
            NullLogger<WatcherActivityProjector>.Instance);
        var receipts = new StallInterventionReceipts(log, projector, deps.Scanner, deps.Timeline,
            NullLogger<StallInterventionReceipts>.Instance);
        var escalation = new HumanReviewEscalation(deps.States, deps.Transitions,
            _tempDir, NullLogger.Instance, deps.Scanner);
        var watchdogTime = new FakeTimeProvider(new DateTimeOffset(clock.AddMinutes(waitedMinutes)));
        var watchdog = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            lifecycle, new BatchGateStore(_tempDir), null!, deps.Settings,
            deps.Pipeline, new AutoReviewPostProcessingQueue(), deps.Transitions,
            null!, escalation, records, receipts, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance, time: watchdogTime, timeline: deps.Timeline);

        Assert.Equal(escalates ? 1 : 0, await watchdog.RunOnceAsync());
        var after = deps.Scanner.FindJob(Slug, _watchPath)!;
        if (!escalates)
        {
            Assert.Equal(TaskStates.AutoReview, after.State);
            Assert.Empty(records.All());
            return;
        }
        Assert.Equal(TaskStates.Escalated, after.State);
        var intervention = Assert.Single(records.All());
        Assert.Equal(AutoReviewStrandingAction.Escalate.ToString(), intervention.Action);
        Assert.Contains("Waiting for gate host gate-a", after.ParkedBlocker?.Reason);
        Assert.Contains("does not match .nvmrc", after.ParkedBlocker?.Reason);
    }
}
