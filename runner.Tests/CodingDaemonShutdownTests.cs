using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;
using static AgentRunner.Tests.RunnerClaimLoadGateTests;

namespace AgentRunner.Tests;

public sealed class CodingDaemonShutdownTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Free_slot_is_offered_to_teamMembers_before_coding_and_stays_occupied_until_completion()
    {
        using var root = new AdmissionDirectory();
        var options = root.Options("coding", hostMaxParallelism: 1);
        var finishTeamMember = Signal();
        var occupied = Signal();
        var cardSlot = Signal();
        var teamMemberPolls = 0;
        using var transport = new AdmissionTransport(async (request, ct) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/runner/team-members/claim":
                    var offer = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                    Assert.True(offer.GetProperty("slotAvailable").GetBoolean());
                    if (Interlocked.Increment(ref teamMemberPolls) != 1)
                        return new(System.Net.HttpStatusCode.NoContent);
                    return Json(new TeamMemberLeaseWire("due", Guid.NewGuid().ToString("N"), "main",
                        "cost-controller", "cost-controller", "Report", "gpt-6.2-sol", "low",
                        10, 0, 1_000, false, null, null, CliType: "codex"));
                case "/api/runner/team-members/complete":
                    await finishTeamMember.Task.WaitAsync(ct);
                    return Json(new { accepted = true });
                case "/api/runner/claim":
                    var claim = (await request.Content!.ReadFromJsonAsync<RunnerClaimRequest>(ct))!;
                    Assert.True(Volatile.Read(ref teamMemberPolls) > 0);
                    if (claim.AvailableSlots == 0)
                    {
                        Assert.Equal(1, claim.ActiveSlots);
                        occupied.TrySetResult();
                    }
                    else
                    {
                        Assert.True(finishTeamMember.Task.IsCompleted && Volatile.Read(ref teamMemberPolls) > 1);
                        Assert.Equal(1, claim.AvailableSlots);
                        cardSlot.TrySetResult();
                    }
                    return Json(new RunnerClaimResponse(RunnerClaimStatus.Empty));
                default:
                    return DefaultResponse(request, options);
            }
        });
        using var http = new HttpClient(transport) { BaseAddress = new Uri(options.ServerUrl) };
        using var client = new TaskServerClient(http, options.RunnerId, options: options);
        using var stop = new CancellationTokenSource();
        var clock = new FakeTimeProvider();
        var daemon = new RemoteRunnerDaemon(options, client, output.WriteLine,
            (active, _) => new HostTelemetrySample(clock.GetUtcNow().UtcDateTime, null, 0, null,
                null, null, null, null, null, null, null, 12, active))
        {
            AdmissionClock = clock,
            AdmissionRoleQuotaProbe = () => 2,
            AdmissionDiskProbe = () => new(HostDiskPressureLevel.Healthy, "fixture disk", null),
            AdmissionEnvelopeProbe = () => WorkerResourceEnvelope.Compute(12,
                options.HostCodingSlots, options.HostReviewSlots, options.WorkerCpuBurst),
        };
        var running = daemon.RunAsync(stop.Token);
        try
        {
            await occupied.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(cardSlot.Task.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref teamMemberPolls));
            finishTeamMember.TrySetResult();
            await cardSlot.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            finishTeamMember.TrySetResult();
            await stop.CancelAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Idle_daemon_stops_while_a_coding_claim_and_decision_poll_are_in_flight(bool claimReturnsAfterStop)
    {
        using var root = new AdmissionDirectory();
        var options = root.Options("coding");
        const int hostCores = 12;
        var clock = new FakeTimeProvider();
        var now = clock.GetUtcNow().UtcDateTime;
        var lease = new RunLeaseInfoDto("AGT-SHUTDOWN", options.RunnerId, options.RunnerName,
            options.Hostname, Environment.ProcessId, options.BackendName, "shutdown-lease", 1, now, now.AddMinutes(2));
        var claimEntered = new TaskCompletionSource<RunnerClaimRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimStopped = Signal();
        var decisionEntered = Signal();
        var decisionStopped = Signal();
        var acknowledgeClaim = Signal();
        var releaseEntered = Signal();
        var releaseRequests = Signal();
        var logs = new ConcurrentQueue<string>();
        using var transport = new AdmissionTransport(async (request, ct) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/runner/claim":
                    var claim = await request.Content!.ReadFromJsonAsync<RunnerClaimRequest>(ct);
                    claimEntered.TrySetResult(claim!);
                    if (claimReturnsAfterStop)
                    {
                        await acknowledgeClaim.Task.WaitAsync(ct);
                        return Json(new RunnerClaimResponse(RunnerClaimStatus.Claimed, lease.TaskKey,
                            ProjectName: "fixture", Lease: lease));
                    }
                    try { await releaseRequests.Task.WaitAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        claimStopped.TrySetResult();
                        throw;
                    }
                    return Json(new RunnerClaimResponse(RunnerClaimStatus.Empty));
                case "/api/runner/lease/release":
                    releaseEntered.TrySetResult();
                    await releaseRequests.Task.WaitAsync(ct);
                    return Json(new RunLeaseResponse("Released", false, lease));
                case "/api/runner/orchestrator-decisions/claim":
                    decisionEntered.TrySetResult();
                    try { await releaseRequests.Task.WaitAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        decisionStopped.TrySetResult();
                        throw;
                    }
                    return Json(new OrchestratorDecisionJobClaimResponse(DecisionJobClaimStatuses.Empty));
                default:
                    return DefaultResponse(request, options);
            }
        });
        using var http = new HttpClient(transport) { BaseAddress = new Uri(options.ServerUrl) };
        using var client = new TaskServerClient(http, options.RunnerId, options: options);
        using var stop = new CancellationTokenSource();
        var daemon = new RemoteRunnerDaemon(options, client, logs.Enqueue,
            (active, _) => new HostTelemetrySample(now, null, 0, null,
                null, null, null, null, null, null, null, hostCores, active))
        {
            AdmissionClock = clock,
            AdmissionRoleQuotaProbe = () => 2,
            AdmissionDiskProbe = () => new(HostDiskPressureLevel.Healthy, "fixture disk", null),
            AdmissionEnvelopeProbe = () => WorkerResourceEnvelope.Compute(hostCores,
                options.HostCodingSlots, options.HostReviewSlots, options.WorkerCpuBurst),
        };
        var running = daemon.RunAsync(stop.Token);
        try
        {
            await Task.WhenAll(claimEntered.Task, decisionEntered.Task).WaitAsync(TimeSpan.FromSeconds(30));
            var claim = await claimEntered.Task;
            Assert.True(claim.AvailableSlots > 0);
            Assert.Equal(0, claim.ActiveSlots);
            Assert.Empty(new RunnerStateStore(options.StateDir).LoadAll());
            var shutdownStarted = Stopwatch.GetTimestamp();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await stop.CancelAsync().WaitAsync(deadline.Token);
            acknowledgeClaim.TrySetResult();
            if (claimReturnsAfterStop)
                await releaseEntered.Task.WaitAsync(deadline.Token);
            await decisionStopped.Task.WaitAsync(deadline.Token);
            await running.WaitAsync(deadline.Token);
            output.WriteLine($"Idle daemon stopped in {Stopwatch.GetElapsedTime(shutdownStarted).TotalMilliseconds:F0} ms.");
            if (claimReturnsAfterStop)
            {
                var slot = Assert.Single(new RunnerStateStore(options.StateDir).LoadAll());
                Assert.Equal(lease.LeaseId, slot.Lease.LeaseId);
                Assert.Null(slot.ProcessId);
                Assert.Contains(logs, line => line.Contains("skipped remaining lease release", StringComparison.Ordinal));
            }
            else
            {
                Assert.True(claimStopped.Task.IsCompletedSuccessfully);
                Assert.Contains(logs, line => line.Contains("skipped waiting for coding claim acknowledgement", StringComparison.Ordinal));
            }
            Assert.DoesNotContain(logs, line => line.Contains("shutdown slot-state flush timed out", StringComparison.Ordinal));
        }
        finally
        {
            foreach (var line in logs)
                output.WriteLine(line);
            await stop.CancelAsync();
            acknowledgeClaim.TrySetResult();
            releaseRequests.TrySetResult();
            await running.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
