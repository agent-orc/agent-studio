using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-3562: a hung flight frees its slot and a finished flight starts the next batch.</summary>
public sealed class BatchGatePilotFlightLivenessTests : BatchGatePilotServiceTests
{
    [Fact]
    public async Task Flight_blocked_on_the_reservation_is_cancelled_at_its_deadline_and_the_next_batch_runs()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        ConfigureOneFlightPerPair(factory, flightLeaseDeadlineMinutes: 5);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.WaitForFlightsInTick = false;
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var reservations = factory.Services.GetRequiredService<BatchIntegrationReservationService>();
        _gate.Batch = request => Green(request.ExpectedSha);
        // 2 November 2026: a flight waited on the project reservation for
        // hours and only an API restart freed the project slot.
        var held = await reservations.AcquireAsync(ProjectName, CancellationToken.None);
        try
        {
            var first = SeedMember(factory, "CODE-HUNG-A1", "src/hung-a1.cs");
            SeedMember(factory, "CODE-HUNG-A2", "src/hung-a2.cs");
            pilot.RequestCloseNow(ProjectName);
            await pilot.TickAsync(CancellationToken.None);
            var blocked = Assert.Single(store.ListRecoverableManifests());
            var firstClaim = AssertLiveClaim(store, blocked.BatchId, BatchFlightStage.Reserving);
            var blockedExit = CaptureExit(pilot, firstClaim);
            SeedMember(factory, "CODE-HUNG-B1", "src/hung-b1.cs");
            SeedMember(factory, "CODE-HUNG-B2", "src/hung-b2.cs");
            _clock = _clock.AddSeconds(1);
            pilot.RequestCloseNow(ProjectName);
            await pilot.TickAsync(CancellationToken.None);
            var next = Assert.Single(store.ListRecoverableManifests(), manifest =>
                manifest.BatchId != blocked.BatchId
                && store.LatestState(manifest.BatchId).Phase == BatchPhase.Formed);
            Assert.Equal(BatchPhase.Formed, store.LatestState(blocked.BatchId).Phase);
            Assert.Equal(0, _gate.BatchRuns);

            _clock = firstClaim.StageDeadlineUtc.AddTicks(1);
            await pilot.TickAsync(CancellationToken.None);

            var cancelled = store.LatestState(blocked.BatchId);
            Assert.Equal(BatchPhase.Formed, cancelled.Phase);
            Assert.Equal(BatchGateStartPolicy.LeaseDeadlineReason(5), cancelled.Reason);
            var folder = Path.Combine(_watchPath, TaskStates.AutoReview, first.Key);
            var timeline = factory.Services.GetRequiredService<TimelineLog>().ReadAll(folder);
            Assert.Equal(blocked.BatchId, Assert.Single(timeline, entry =>
                entry.Kind == BatchGateStartPolicy.LeaseDeadlineEventKind).Details!["batchId"]);
            var state = System.Text.Json.JsonSerializer.Serialize(pilot.State(ProjectName));
            Assert.Contains("no coordinator lease within 5 minutes", state);

            // The stuck holder lets go: the next batch runs without a restart,
            // and the cancelled batch is retried after it.
            await AcknowledgeAsync(blockedExit, "expired reservation exited", pilot, store);
            held.Dispose();
            await AcknowledgeAsync(pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None),
                "next formed batch finished", pilot, store);

            Assert.Equal(BatchPhase.Published, store.LatestState(next.BatchId).Phase);
            Assert.True(Published("CODE-HUNG-A1") && Published("CODE-HUNG-A2"), _errors.ToString());
            Assert.True(_gate.BatchRuns >= 2);
        }
        finally
        {
            held.Dispose();
            await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
        }

        bool Published(string key) => store.ListManifests().Any(manifest =>
            manifest.Members.Any(member => member.TaskKey == key)
            && store.LatestState(manifest.BatchId).Phase == BatchPhase.Published);
    }

    [Fact]
    public async Task Detached_hung_flight_does_not_hold_a_flight_wait_and_shows_on_the_state()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        ConfigureOneFlightPerPair(factory, flightLeaseDeadlineMinutes: 5);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.WaitForFlightsInTick = false;
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        _gate.Batch = request => Green(request.ExpectedSha);
        // The first flight hangs before its lease and ignores the cancellation.
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? detachedExit = null;
        pilot.BeforeReservationForTesting = manifest =>
            entered.TrySetResult(manifest.BatchId) ? hang.Task : Task.CompletedTask;
        try
        {
            SeedMember(factory, "CODE-DETACH-A1", "src/detach-a1.cs");
            SeedMember(factory, "CODE-DETACH-A2", "src/detach-a2.cs");
            pilot.RequestCloseNow(ProjectName);
            await pilot.TickAsync(CancellationToken.None);
            var hung = Assert.Single(store.ListRecoverableManifests());
            var claim = AssertLiveClaim(store, hung.BatchId, BatchFlightStage.Reserving);
            detachedExit = CaptureExit(pilot, claim);
            await AcknowledgeAsync(entered.Task, "first flight reached reservation barrier", pilot, store);
            Assert.Equal(hung.BatchId, await entered.Task);
            SeedMember(factory, "CODE-DETACH-B1", "src/detach-b1.cs");
            SeedMember(factory, "CODE-DETACH-B2", "src/detach-b2.cs");
            _clock = _clock.AddSeconds(1);
            pilot.RequestCloseNow(ProjectName);
            await pilot.TickAsync(CancellationToken.None);
            var next = Assert.Single(store.ListRecoverableManifests(), manifest =>
                manifest.BatchId != hung.BatchId);

            _clock = claim.StageDeadlineUtc.AddTicks(1);
            await pilot.TickAsync(CancellationToken.None);
            await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(60));

            Assert.False(detachedExit.IsCompleted);
            Assert.Equal(BatchPhase.Published, store.LatestState(next.BatchId).Phase);
            Assert.Equal(BatchPhase.Formed, store.LatestState(hung.BatchId).Phase);
            using var state = System.Text.Json.JsonDocument.Parse(
                System.Text.Json.JsonSerializer.Serialize(pilot.State(ProjectName)));
            var detached = Assert.Single(state.RootElement.GetProperty("detachedFlights").EnumerateArray());
            Assert.Equal(hung.BatchId, detached.GetProperty("BatchId").GetString());
            Assert.Equal(5, detached.GetProperty("DeadlineMinutes").GetInt32());
            Assert.Equal(BatchGateStartPolicy.LeaseDeadlineReason(5), detached.GetProperty("Reason").GetString());
            var finalClaim = store.ReadFlightClaim(ProjectName);
            var history = store.StateHistory(hung.BatchId);
            hang.SetResult();
            await AcknowledgeAsync(detachedExit, "detached reservation exited", pilot, store);
            Assert.Equal(finalClaim, store.ReadFlightClaim(ProjectName));
            Assert.Equal(history, store.StateHistory(hung.BatchId));
            Assert.Empty(store.ListRuns(hung.BatchId));
            Assert.Null(store.ReadPublication(hung.BatchId));
        }
        finally
        {
            hang.TrySetResult();
            if (detachedExit is not null)
                await AcknowledgeAsync(detachedExit, "detached reservation cleanup", pilot, store);
            await AcknowledgeAsync(pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None),
                "attached flight cleanup", pilot, store);
        }
    }

    [Fact]
    public async Task Finished_flight_starts_the_next_formed_batch_without_a_tick()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        ConfigureOneFlightPerPair(factory, flightLeaseDeadlineMinutes: 40);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.WaitForFlightsInTick = false;
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        _gate.BatchAsync = async (request, ct) =>
        {
            if (Interlocked.Increment(ref runs) == 1) await release.Task.WaitAsync(ct);
            else secondStarted.TrySetResult();
            return Green(request.ExpectedSha);
        };
        try
        {
            SeedMember(factory, "CODE-NEXT-A1", "src/next-a1.cs");
            SeedMember(factory, "CODE-NEXT-A2", "src/next-a2.cs");
            pilot.RequestCloseNow(ProjectName);
            await pilot.TickAsync(CancellationToken.None);
            await _gate.FirstBatchStarted;
            var running = Assert.Single(store.ListRecoverableManifests());
            SeedMember(factory, "CODE-NEXT-B1", "src/next-b1.cs");
            SeedMember(factory, "CODE-NEXT-B2", "src/next-b2.cs");
            _clock = _clock.AddSeconds(1);
            pilot.RequestCloseNow(ProjectName);
            await pilot.TickAsync(CancellationToken.None);
            Assert.Single(store.ListRecoverableManifests(), manifest =>
                manifest.BatchId != running.BatchId
                && store.LatestState(manifest.BatchId).Phase == BatchPhase.Formed);

            // No tick follows the release: the finished flight starts the next batch.
            release.TrySetResult();
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(60));
            await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);

            Assert.Equal(BatchPhase.Published, store.LatestState(running.BatchId).Phase);
            Assert.All(new[] { "CODE-NEXT-B1", "CODE-NEXT-B2" }, key => Assert.Contains(
                store.ListManifests(), manifest => manifest.Members.Any(member => member.TaskKey == key)
                    && store.LatestState(manifest.BatchId).Phase == BatchPhase.Published));
        }
        finally
        {
            release.TrySetResult();
            await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
        }
    }

    private static void ConfigureOneFlightPerPair(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory,
        int flightLeaseDeadlineMinutes)
    {
        factory.Services.GetRequiredService<BatchGatePilotService>().HeartbeatInterval = Timeout.InfiniteTimeSpan;
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>();
        settings.SetIntegrationBranch(ProjectName, "develop");
        settings.SetBatchGate(ProjectName, new BatchGateFormationOptions(
            Enabled: true, Scope: "code", Planner: "threshold", CloseSize: 2,
            MinimumSize: 2, MaximumSize: 2, DeadlineMinutes: 45, PressureSize: 2,
            FlightLeaseDeadlineMinutes: flightLeaseDeadlineMinutes));
    }
}
