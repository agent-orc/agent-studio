using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3569: a batch flight runs on a durable claim. The claim is written
/// before the reservation wait, expires to a retry or a visible gate without a
/// restart, a stale holder can neither touch the candidate nor publish, and a
/// second host over the same store never flies a claimed batch.
/// </summary>
public sealed class BatchGatePilotFlightClaimTests : BatchGatePilotServiceTests
{
    [Fact]
    public async Task Flight_claims_its_batch_durably_before_the_reservation_wait()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        ConfigureFlights(factory, reservationDeadlineMinutes: 5);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.WaitForFlightsInTick = false;
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var reservations = factory.Services.GetRequiredService<BatchIntegrationReservationService>();
        _gate.Batch = request => Green(request.ExpectedSha);
        var held = await reservations.AcquireAsync(ProjectName, CancellationToken.None);
        try
        {
            SeedMember(factory, "CODE-CLAIM-A1", "src/claim-a1.cs");
            SeedMember(factory, "CODE-CLAIM-A2", "src/claim-a2.cs");
            pilot.RequestCloseNow(ProjectName);
            await pilot.TickAsync(CancellationToken.None);

            var batch = Assert.Single(store.ListRecoverableManifests());
            var claim = Assert.IsType<BatchFlightClaim>(store.ReadFlightClaim(ProjectName));
            Assert.Equal(batch.BatchId, claim.BatchId);
            Assert.Equal(pilot.FlightClaimOwner, claim.Owner);
            Assert.Equal(BatchFlightStage.Reserving, claim.Stage);
            Assert.Equal(_clock.AddMinutes(5), claim.StageDeadlineUtc);
            Assert.Null(claim.End);
            var journal = store.StateHistory(batch.BatchId)[^1];
            Assert.Equal(BatchPhase.Formed, journal.Phase);
            Assert.Equal(claim.ClaimId, journal.FlightClaimId);
            Assert.Contains("\"flightClaim\"", System.Text.Json.JsonSerializer.Serialize(pilot.State(ProjectName)));

            held.Dispose();
            await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);

            Assert.Equal(BatchPhase.Published, store.LatestState(batch.BatchId).Phase);
            var released = store.ReadFlightClaim(ProjectName)!;
            Assert.True(released.SameGrant(claim));
            Assert.Equal(new BatchFlightClaimEnd(released.End!.AtUtc, "flight finished",
                SettledAtUtc: released.End.AtUtc), released.End);
        }
        finally
        {
            held.Dispose();
            await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Hung_reservation_retries_once_then_pauses_to_a_visible_gate_without_a_restart()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        ConfigureFlights(factory, reservationDeadlineMinutes: 5);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.WaitForFlightsInTick = false;
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var reservations = factory.Services.GetRequiredService<BatchIntegrationReservationService>();
        _gate.Batch = request => Green(request.ExpectedSha);
        var held = await reservations.AcquireAsync(ProjectName, CancellationToken.None);
        try
        {
            SeedMember(factory, "CODE-RETRY-A1", "src/retry-a1.cs");
            SeedMember(factory, "CODE-RETRY-A2", "src/retry-a2.cs");
            pilot.RequestCloseNow(ProjectName);
            await pilot.TickAsync(CancellationToken.None);
            var batch = Assert.Single(store.ListRecoverableManifests());
            var first = AssertLiveClaim(store, batch.BatchId, BatchFlightStage.Reserving);
            var firstExit = CaptureExit(pilot, first);

            _clock = first.StageDeadlineUtc.AddTicks(1);
            await pilot.TickAsync(CancellationToken.None);

            // The batch stays formed; the same tick may already have claimed it again.
            Assert.Equal(BatchPhase.Formed, store.LatestState(batch.BatchId).Phase);
            var retried = Assert.Single(store.StateHistory(batch.BatchId), state => state.FlightClaimExpiry is not null);
            Assert.Equal(BatchPhase.Formed, retried.Phase);
            Assert.Equal(BatchGateStartPolicy.LeaseDeadlineReason(5), retried.Reason);
            Assert.Equal(BatchFlightClaimExpiry.StageDeadlinePassed, retried.FlightClaimExpiry);
            // The same batch flies again on a new claim once its old flight unwound.
            var second = await AcknowledgeReservationRetryAsync(pilot, store, first, firstExit);

            var secondExit = CaptureExit(pilot, second);
            _clock = second.StageDeadlineUtc.AddTicks(1);
            await pilot.TickAsync(CancellationToken.None);
            await AcknowledgeAsync(secondExit, "expired reservation exited", pilot, store);

            var paused = Assert.Single(store.StateHistory(batch.BatchId), state => state.Phase == BatchPhase.Paused);
            Assert.Equal(BatchFlightClaimExpiry.StageDeadlinePassed, paused.FlightClaimExpiry);
            Assert.Contains("retry budget spent", paused.Reason);
            var expired = store.ReadFlightClaim(ProjectName)!;
            Assert.Equal(BatchFlightExpiryOutcome.VisibleGate, expired.End!.Outcome);
            Assert.True(expired.End.Settled);
            // The pause hands the members to the per-task gate with a visible cause.
            Assert.StartsWith("paused-to-per-task-gate: flight claim expired",
                store.LatestState(batch.BatchId).Reason);
        }
        finally
        {
            held.Dispose();
            await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
        }
    }

    // AGT-3882: on 16 November 2026 a reserving flight waited behind per-task
    // gates past its deadline and went behind newer work.
    [Fact]
    public async Task Reservation_held_by_a_per_task_gate_names_the_job_and_keeps_the_queue_position()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        ConfigureFlights(factory, reservationDeadlineMinutes: 5);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.WaitForFlightsInTick = false;
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var reservations = factory.Services.GetRequiredService<BatchIntegrationReservationService>();
        _gate.Batch = request => Green(request.ExpectedSha);
        var held = await reservations.AcquireAsync(ProjectName,
            IntegrationReservationKinds.PerTaskIntegration, "AGT-HOLD", CancellationToken.None);
        var reserving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryReserving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reservationsStarted = 0;
        reservations.BatchReservingForTesting = _ =>
        {
            if (Interlocked.Increment(ref reservationsStarted) == 1) reserving.SetResult();
            else retryReserving.TrySetResult();
        };
        Task<IDisposable>? arrival = null;
        try
        {
            SeedMember(factory, "CODE-HELD-A1", "src/held-a1.cs");
            SeedMember(factory, "CODE-HELD-A2", "src/held-a2.cs");
            pilot.RequestCloseNow(ProjectName);
            await pilot.TickAsync(CancellationToken.None);
            var batch = Assert.Single(store.ListRecoverableManifests());
            var first = AssertLiveClaim(store, batch.BatchId, BatchFlightStage.Reserving);
            var firstExit = CaptureExit(pilot, first);
            await AcknowledgeAsync(reserving.Task, "initial reservation registered", pilot, store);

            // A per-task gate that arrives while the flight reserves is held back.
            arrival = reservations.AcquireAsync(ProjectName,
                IntegrationReservationKinds.PerTaskIntegration, "AGT-LATE", CancellationToken.None);
            using (var state = System.Text.Json.JsonDocument.Parse(
                       System.Text.Json.JsonSerializer.Serialize(pilot.State(ProjectName))))
            {
                var wait = state.RootElement.GetProperty("flightReservationWait");
                Assert.Equal(batch.BatchId, wait.GetProperty("batchId").GetString());
                Assert.Equal("AGT-HOLD", wait.GetProperty("holder").GetProperty("TaskKey").GetString());
                Assert.Equal("per-task-integration", wait.GetProperty("holder").GetProperty("Kind").GetString());
                Assert.Equal("AGT-LATE", Assert.Single(wait.GetProperty("heldBack").EnumerateArray())
                    .GetProperty("TaskKey").GetString());
                Assert.True(wait.TryGetProperty("gateSlots", out _));
                var row = state.RootElement.GetProperty("batches").EnumerateArray()
                    .Single(item => item.GetProperty("BatchId").GetString() == batch.BatchId);
                Assert.Contains("per-task-integration AGT-HOLD holds the project reservation",
                    row.GetProperty("reservationWaitsFor").GetString());
            }

            _clock = first.StageDeadlineUtc.AddTicks(1);
            await pilot.TickAsync(CancellationToken.None);

            var retried = Assert.Single(store.StateHistory(batch.BatchId), state => state.FlightClaimExpiry is not null);
            Assert.Equal(BatchPhase.Formed, retried.Phase);
            Assert.Equal(BatchFlightClaimExpiry.ReservationHeldByJob, retried.FlightClaimExpiry);
            Assert.Contains("because per-task-integration AGT-HOLD (since ", retried.Reason);
            Assert.Contains("keeps its queue position", retried.Reason);
            // Not deferred behind the other formed batches: the same batch claims again first.
            Assert.Equal([batch.BatchId], pilot.StartOrderForTesting([batch]).Select(item => item.BatchId));
            await AcknowledgeReservationRetryAsync(pilot, store, first, firstExit);
            await AcknowledgeAsync(retryReserving.Task, "retry reservation registered", pilot, store);
            Assert.False(arrival.IsCompleted);

            // The running gate ends: the flight takes its reservation before the
            // held-back gate, which resumes after the flight.
            held.Dispose();
            await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
            Assert.Equal(BatchPhase.Published, store.LatestState(batch.BatchId).Phase);
            using var resumed = await arrival.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            held.Dispose();
            if (arrival is not null) (await arrival.WaitAsync(TimeSpan.FromSeconds(30))).Dispose();
            await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hung_gate_expires_to_a_retry_and_its_stale_flight_writes_nothing(
        bool staleCompletesBeforeSuccessor)
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        ConfigureFlights(factory, reservationDeadlineMinutes: 40);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.WaitForFlightsInTick = false;
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var successorStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSuccessor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? staleExit = null;
        var runs = 0;
        _gate.BatchAsync = async (request, _) =>
        {
            switch (Interlocked.Increment(ref runs))
            {
                case 1:
                    // The first gate hangs and ignores its cancellation.
                    await hang.Task;
                    break;
                case 2:
                    successorStarted.SetResult();
                    await releaseSuccessor.Task;
                    break;
            }
            return Green(request.ExpectedSha);
        };
        try
        {
            SeedMember(factory, "CODE-GATEHANG-1", "src/gatehang-1.cs");
            SeedMember(factory, "CODE-GATEHANG-2", "src/gatehang-2.cs");
            pilot.RequestCloseNow(ProjectName);
            await pilot.TickAsync(CancellationToken.None);
            await _gate.FirstBatchStarted;
            var hung = Assert.Single(store.ListRecoverableManifests());
            var stale = AssertLiveClaim(store, hung.BatchId, BatchFlightStage.Gating);
            staleExit = CaptureExit(pilot, stale);

            // A later formed flight must not wait for the hung process to exit.
            SeedMember(factory, "CODE-AFTERHANG-1", "src/afterhang-1.cs");
            SeedMember(factory, "CODE-AFTERHANG-2", "src/afterhang-2.cs");
            pilot.RequestCloseNow(ProjectName);
            await pilot.TickAsync(CancellationToken.None);
            var later = Assert.Single(store.ListRecoverableManifests(), item => item.BatchId != hung.BatchId);
            Assert.Equal(BatchPhase.Formed, store.LatestState(later.BatchId).Phase);

            _clock = stale.StageDeadlineUtc.AddTicks(1);
            await pilot.TickAsync(CancellationToken.None);

            var retired = store.LatestState(hung.BatchId);
            Assert.Equal(BatchPhase.Abandoned, retired.Phase);
            Assert.Equal(BatchFlightClaimExpiry.StageDeadlinePassed, retired.FlightClaimExpiry);
            Assert.Contains("gate step", retired.Reason);
            Assert.Null(store.ReadPublication(hung.BatchId));

            await AcknowledgeAsync(successorStarted.Task, "successor entered gate", pilot, store);
            var successor = AssertLiveClaim(store, later.BatchId, BatchFlightStage.Gating);
            Assert.Equal(stale.Fence + 1, successor.Fence);
            Assert.False(staleExit.IsCompleted);

            // Return the stale green either while the successor holds its
            // claim or after the successor has published and released it.
            if (staleCompletesBeforeSuccessor) await AssertStaleExitAsync();

            releaseSuccessor.SetResult();
            await AcknowledgeAsync(pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None),
                "successor published", pilot, store);
            Assert.Equal(BatchPhase.Published, store.LatestState(later.BatchId).Phase);
            Assert.NotNull(store.ReadPublication(later.BatchId));
            if (!staleCompletesBeforeSuccessor) await AssertStaleExitAsync();

            pilot.RequestCloseNow(ProjectName);
            await pilot.TickAsync(CancellationToken.None);
            await AcknowledgeAsync(pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None),
                "expired batch members published from a new batch", pilot, store);

            var replayed = Assert.Single(store.ListManifests(), manifest => manifest.BatchId != hung.BatchId
                && manifest.Members.Any(member => member.TaskKey == "CODE-GATEHANG-1")
                && store.LatestState(manifest.BatchId).Phase == BatchPhase.Published);
            Assert.Equal(hung.Members.Select(member => member.TaskKey),
                replayed.Members.Select(member => member.TaskKey));
            Assert.NotNull(store.ReadPublication(replayed.BatchId));

            async Task AssertStaleExitAsync()
            {
                var before = store.ReadFlightClaim(ProjectName);
                var history = store.StateHistory(hung.BatchId);
                var tip = Git(_origin, "rev-parse", "develop");
                hang.SetResult();
                await AcknowledgeAsync(staleExit, "stale green exited", pilot, store);
                Assert.Equal(before, store.ReadFlightClaim(ProjectName));
                Assert.Equal(history, store.StateHistory(hung.BatchId));
                Assert.Null(store.ReadVerdict(hung.BatchId, Assert.Single(store.ListRuns(hung.BatchId)).BatchRunId));
                Assert.Null(store.ReadPublication(hung.BatchId));
                Assert.Equal(tip, Git(_origin, "rev-parse", "develop"));
            }
        }
        finally
        {
            hang.TrySetResult();
            releaseSuccessor.TrySetResult();
            if (staleExit is not null)
                await AcknowledgeAsync(staleExit, "stale gate cleanup", pilot, store);
            await AcknowledgeAsync(pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None),
                "flight cleanup", pilot, store);
        }
    }

    [Fact]
    public async Task Flight_whose_claim_another_process_took_over_during_the_gate_does_not_publish()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        ConfigureFlights(factory, reservationDeadlineMinutes: 40);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.WaitForFlightsInTick = false;
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var other = new BatchGateStore(Path.Combine(_workspace, "batch-gates"));
        _gate.BatchAsync = (request, _) =>
        {
            TakeOver(other, request.LedgerBatchId!);
            return Task.FromResult(Green(request.ExpectedSha));
        };
        var originTip = Git(_origin, "rev-parse", "develop");

        SeedMember(factory, "CODE-STALE-1", "src/stale-1.cs");
        SeedMember(factory, "CODE-STALE-2", "src/stale-2.cs");
        pilot.RequestCloseNow(ProjectName);
        await pilot.TickAsync(CancellationToken.None);
        await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(60));

        var batch = Assert.Single(store.ListManifests());
        Assert.Equal(1, _gate.BatchRuns);
        Assert.Equal(BatchPhase.Running, store.LatestState(batch.BatchId).Phase);
        var run = Assert.Single(store.ListRuns(batch.BatchId));
        Assert.Null(store.ReadVerdict(batch.BatchId, run.BatchRunId));
        Assert.Null(store.ReadPublication(batch.BatchId));
        Assert.Equal(originTip, Git(_origin, "rev-parse", "develop"));
        Assert.Equal("other-host", store.ReadFlightClaim(ProjectName)!.Owner);
    }

    [Fact]
    public async Task Flight_whose_claim_was_taken_over_while_it_waited_never_touches_the_candidate()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        ConfigureFlights(factory, reservationDeadlineMinutes: 40);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.WaitForFlightsInTick = false;
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var other = new BatchGateStore(Path.Combine(_workspace, "batch-gates"));
        _gate.Batch = request => Green(request.ExpectedSha);
        pilot.BeforeReservationForTesting = manifest =>
        {
            TakeOver(other, manifest.BatchId);
            return Task.CompletedTask;
        };

        SeedMember(factory, "CODE-NOCAND-1", "src/nocand-1.cs");
        SeedMember(factory, "CODE-NOCAND-2", "src/nocand-2.cs");
        pilot.RequestCloseNow(ProjectName);
        await pilot.TickAsync(CancellationToken.None);
        await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(60));

        var batch = Assert.Single(store.ListManifests());
        Assert.Equal(BatchPhase.Formed, store.LatestState(batch.BatchId).Phase);
        Assert.Equal(0, _gate.BatchRuns);
        Assert.All(batch.Members, member => Assert.Null(store.TryReadReplay(batch.BatchId, member.TaskKey)));
        Assert.Empty(Git(_repo, "for-each-ref", "refs/agent-studio/batch-candidates/" + batch.BatchId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Second_host_never_flies_a_claimed_batch_and_takes_it_over_after_the_deadline(
        bool staleCompletesBeforeSuccessor)
    {
        using var first = BuildFactory();
        _ = first.CreateClient();
        ConfigureFlights(first, reservationDeadlineMinutes: 5);
        var firstPilot = first.Services.GetRequiredService<BatchGatePilotService>();
        firstPilot.WaitForFlightsInTick = false;
        var store = first.Services.GetRequiredService<BatchGateStore>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSuccessor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        firstPilot.BeforeReservationForTesting = _ =>
        {
            entered.SetResult();
            return hang.Task;
        };
        _gate.BatchAsync = async (request, _) =>
        {
            await releaseSuccessor.Task;
            return Green(request.ExpectedSha);
        };

        WebApplicationFactory<Program>? second = null;
        BatchGatePilotService? secondPilot = null;
        Task? firstExit = null;
        try
        {
            SeedMember(first, "CODE-HOSTS-1", "src/hosts-1.cs");
            SeedMember(first, "CODE-HOSTS-2", "src/hosts-2.cs");
            firstPilot.RequestCloseNow(ProjectName);
            await firstPilot.TickAsync(CancellationToken.None);
            var batch = Assert.Single(store.ListRecoverableManifests());
            var firstClaim = AssertLiveClaim(store, batch.BatchId, BatchFlightStage.Reserving);
            Assert.Equal(firstPilot.FlightClaimOwner, firstClaim.Owner);
            firstExit = CaptureExit(firstPilot, firstClaim);
            await AcknowledgeAsync(entered.Task, "first host reached reservation barrier", firstPilot, store);

            // BuildFactory resolves services and starts the host. Start it only
            // after the first host has written its attempts and claim.
            second = BuildFactory();
            _ = second.CreateClient();
            ConfigureFlights(second, reservationDeadlineMinutes: 5);
            secondPilot = second.Services.GetRequiredService<BatchGatePilotService>();
            secondPilot.WaitForFlightsInTick = false;
            Assert.NotEqual(firstPilot.FlightClaimOwner, secondPilot.FlightClaimOwner);
            await secondPilot.TickAsync(CancellationToken.None);

            Assert.Equal(0, _gate.BatchRuns);
            Assert.True(store.LatestState(batch.BatchId).Phase == BatchPhase.Formed,
                DescribeFlightProgress("second host observed the live claim", secondPilot, store));
            Assert.Equal(firstClaim, store.ReadFlightClaim(ProjectName));

            _clock = firstClaim.StageDeadlineUtc.AddTicks(1);
            await secondPilot.TickAsync(CancellationToken.None);
            await AcknowledgeAsync(_gate.FirstBatchStarted, "second host reached gate", secondPilot, store);
            var replacement = AssertLiveClaim(store, batch.BatchId, BatchFlightStage.Gating);
            Assert.Equal(secondPilot.FlightClaimOwner, replacement.Owner);
            Assert.Equal(firstClaim.Fence + 1, replacement.Fence);
            var expiry = Assert.Single(store.StateHistory(batch.BatchId), row => row.FlightClaimExpiry is not null);
            Assert.Equal(BatchGateStartPolicy.LeaseDeadlineReason(5), expiry.Reason);
            Assert.False(firstExit.IsCompleted);

            if (staleCompletesBeforeSuccessor) await AssertStaleExitAsync();

            releaseSuccessor.SetResult();
            await AcknowledgeAsync(secondPilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None),
                "second host published", secondPilot, store);
            Assert.Equal(BatchPhase.Published, store.LatestState(batch.BatchId).Phase);
            Assert.NotNull(store.ReadPublication(batch.BatchId));
            var final = store.ReadFlightClaim(ProjectName)!;
            Assert.True(final.SameGrant(replacement));
            Assert.True(final.End?.Settled);

            if (!staleCompletesBeforeSuccessor) await AssertStaleExitAsync();

            async Task AssertStaleExitAsync()
            {
                var before = store.ReadFlightClaim(ProjectName);
                var history = store.StateHistory(batch.BatchId);
                var tip = Git(_origin, "rev-parse", "develop");
                hang.SetResult();
                await AcknowledgeAsync(firstExit, "first host's stale reservation exited", firstPilot, store);
                Assert.Equal(history, store.StateHistory(batch.BatchId));
                Assert.Equal(before, store.ReadFlightClaim(ProjectName));
                Assert.Equal(tip, Git(_origin, "rev-parse", "develop"));
                Assert.Single(store.ListRuns(batch.BatchId));
            }
        }
        finally
        {
            hang.TrySetResult();
            releaseSuccessor.TrySetResult();
            using (second)
            {
                if (firstExit is not null)
                    await AcknowledgeAsync(firstExit, "first host cleanup", firstPilot, store);
                if (secondPilot is not null)
                    await AcknowledgeAsync(secondPilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None),
                        "second host cleanup", secondPilot, store);
            }
        }
    }

    [Fact]
    public async Task Restart_frees_the_claim_of_an_exited_owner_without_waiting_for_its_heartbeat()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        ConfigureFlights(factory, reservationDeadlineMinutes: 40);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.WaitForFlightsInTick = false;
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var other = new BatchGateStore(Path.Combine(_workspace, "batch-gates"));
        _gate.Batch = request => Green(request.ExpectedSha);
        var exited = ExitedProcessId();
        // The claim the batch's first flight wrote passes to an owner that then exits.
        pilot.BeforeReservationForTesting = manifest =>
        {
            TakeOver(other, manifest.BatchId, $"{Environment.MachineName}/{exited}/previous-instance",
                advanceClock: false);
            return Task.CompletedTask;
        };
        SeedMember(factory, "CODE-RESTART-1", "src/restart-1.cs");
        SeedMember(factory, "CODE-RESTART-2", "src/restart-2.cs");
        pilot.RequestCloseNow(ProjectName);
        await pilot.TickAsync(CancellationToken.None);
        await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(60));
        var batch = Assert.Single(store.ListManifests());
        Assert.Equal(BatchPhase.Formed, store.LatestState(batch.BatchId).Phase);
        Assert.Contains($"/{exited}/", store.ReadFlightClaim(ProjectName)!.Owner);
        var previous = store.ReadFlightClaim(ProjectName)!;
        var clock = _clock;
        factory.Dispose();

        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        ConfigureFlights(restarted, reservationDeadlineMinutes: 40);
        var recovered = restarted.Services.GetRequiredService<BatchGatePilotService>();
        await recovered.TickAsync(CancellationToken.None);
        await AcknowledgeAsync(recovered.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None),
            "restarted host recovered the exited owner's claim", recovered, store);

        Assert.Equal(clock, _clock);
        Assert.Equal(BatchPhase.Published, store.LatestState(batch.BatchId).Phase);
        Assert.NotNull(store.ReadPublication(batch.BatchId));
        var claim = store.ReadFlightClaim(ProjectName)!;
        Assert.Equal(recovered.FlightClaimOwner, claim.Owner);
        Assert.Equal(previous.Fence + 1, claim.Fence);
        Assert.True(claim.End?.Settled);
    }

    /// <summary>
    /// Another process expires the current claim after its heartbeat lapsed
    /// and claims the slot itself, as a takeover by a second host does.
    /// </summary>
    private void TakeOver(BatchGateStore other, string batchId, string owner = "other-host",
        bool advanceClock = true)
    {
        var current = other.ReadFlightClaim(ProjectName)!;
        Assert.Equal(batchId, current.BatchId);
        if (advanceClock) _clock = _clock.AddMinutes(3);
        Assert.NotNull(other.ExpireFlightClaim(current, BatchFlightExpiryOutcome.Recover, "taken over",
            settled: true, _clock, ownerGone: !advanceClock));
        Assert.NotNull(other.TryClaimFlight(ProjectName, batchId, owner, 40, _clock).Claim);
    }

    private static int ExitedProcessId()
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("true")
        {
            UseShellExecute = false,
        })!;
        process.WaitForExit();
        return process.Id;
    }

    private async Task<BatchFlightClaim> AcknowledgeReservationRetryAsync(
        BatchGatePilotService pilot, BatchGateStore store, BatchFlightClaim first, Task firstExit)
    {
        await AcknowledgeAsync(firstExit, "first reservation flight exited", pilot, store);
        await pilot.TickAsync(CancellationToken.None);
        var next = AssertLiveClaim(store, first.BatchId, BatchFlightStage.Reserving);
        Assert.Equal(first.Fence + 1, next.Fence);
        return next;
    }

    private static void ConfigureFlights(WebApplicationFactory<Program> factory, int reservationDeadlineMinutes)
    {
        factory.Services.GetRequiredService<BatchGatePilotService>().HeartbeatInterval = Timeout.InfiniteTimeSpan;
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>();
        settings.SetIntegrationBranch(ProjectName, "develop");
        settings.SetBatchGate(ProjectName, new BatchGateFormationOptions(
            Enabled: true, Scope: "code", Planner: "threshold", CloseSize: 2,
            MinimumSize: 2, MaximumSize: 2, DeadlineMinutes: 45, PressureSize: 2,
            FlightLeaseDeadlineMinutes: reservationDeadlineMinutes));
    }
}
