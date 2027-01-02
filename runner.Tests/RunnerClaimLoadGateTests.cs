using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

public sealed class RunnerClaimLoadGateTests
{
    [Fact]
    public void Linux_host_core_count_ignores_process_cgroup_quota()
    {
        var count = HostTelemetrySampler.ParseLinuxHostCpuCount([
            "cpu 100 20 30 400", "cpu0 10 2 3 40", "cpu1 10 2 3 40",
            "cpu2 10 2 3 40", "cpu3 10 2 3 40", "intr 0",
        ]);

        Assert.Equal(4, count);
    }

    [Fact]
    public void Telemetry_preserves_claim_gate_snapshot_fields()
    {
        // clock-independent: this fixed instant is only serialized and compared to itself.
        var now = new DateTime(2026, 11, 5, 12, 0, 0, DateTimeKind.Utc);
        var sample = new HostTelemetrySample(now, 80, 44.08, null, null,
            null, null, null, null, null, null, 8, 7);
        var gate = new ClaimLoadGateDto("closed", 5.51, 4, 702, now.AddMinutes(-12), 7);

        var wire = RunnerCapabilityProbe.Telemetry(sample, claimLoadGate: gate);
        var read = JsonSerializer.Deserialize<HostTelemetrySnapshotDto>(JsonSerializer.Serialize(wire));

        Assert.Equal(gate, read?.ClaimLoadGate);
        Assert.Equal(7, read?.ActiveSlots);
    }

    [Theory]
    [InlineData(5, 7)]
    [InlineData(12, 0)]
    public async Task Coding_heartbeat_reports_an_exhausted_envelope_while_a_clamped_host_keeps_capacity(
        int reviewSlots, int expectedFree)
    {
        using var root = new AdmissionDirectory();
        var options = root.Options("coding", hostMaxParallelism: 10, hostCodingSlots: 10, hostReviewSlots: reviewSlots);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 14, 0, 0, TimeSpan.Zero));
        var start = clock.GetUtcNow().UtcDateTime;
        var heartbeats = new List<JsonElement>();
        var reports = new List<HostReportRequest>();
        using var handler = new AdmissionTransport(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/capabilities", StringComparison.Ordinal))
            {
                var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                heartbeats.Add(payload.GetProperty("telemetry"));
            }
            if (path.EndsWith("/reports", StringComparison.Ordinal))
            {
                var report = (await request.Content!.ReadFromJsonAsync<HostReportRequest>(ct))!;
                reports.Add(report);
                if (expectedFree > 0 || reports.Count == 5)
                    stop.Cancel();
                else if (reports.Count <= 2)
                    clock.Advance(reports.Count == 1 ? TimeSpan.FromSeconds(299) : TimeSpan.FromSeconds(1));
                return Json(new HostReportResponse("accepted", report.Sequence,
                    new HostContractRangeDto(HostOrchestratorContract.Current, HostOrchestratorContract.Current),
                    1, "active", [], []));
            }
            return DefaultResponse(request, options);
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri(options.ServerUrl) };
        using var client = new TaskServerClient(http, options.RunnerId, options: options,
            usesDurableTaskServer: true, runnerInstanceId: "instance-admission", supportsHostOrchestrator: true);
        var logs = new List<(DateTime At, string Line)>();
        var daemon = new RemoteRunnerDaemon(options, client, line =>
        {
            if (line.StartsWith("coding slot admission ", StringComparison.Ordinal))
                logs.Add((clock.GetUtcNow().UtcDateTime, line));
        }, telemetryProbe: (active, _) => Sample(clock.GetUtcNow().UtcDateTime, 0, active) with
        {
            CpuCores = expectedFree == 0 && reports.Count >= 3 ? 13 : 12,
        })
        {
            AdmissionClock = clock,
            AdmissionRoleQuotaProbe = () => 12,
            AdmissionDiskProbe = () => Disk(false),
            AdmissionEnvelopeProbe = () => WorkerResourceEnvelope.Compute(expectedFree == 0 ? 13 : 12, 10, reviewSlots),
        };

        await daemon.RunAsync(stop.Token);

        var heartbeat = heartbeats[0];
        Assert.Equal("open", heartbeat.GetProperty("claimLoadGate").GetProperty("state").GetString());
        if (expectedFree == 0)
        {
            var hold = heartbeat.GetProperty("claimHold");
            Assert.Equal("envelope-budget-exhausted", hold.GetProperty("code").GetString());
            Assert.Contains("12 declared review slots", hold.GetProperty("reason").GetString());
            Assert.Equal(start, hold.GetProperty("since").GetDateTime());
            Assert.Equal([0, 0, 0, 1, 1], reports.Select(report => report.Capacity.Free));
            Assert.Equal(2, heartbeats.Count);
            Assert.False(HasClaimHold(heartbeats[1]));
            Assert.Equal([start, start.AddMinutes(5)],
                logs.Where(entry => entry.Line.StartsWith("coding slot admission closed", StringComparison.Ordinal))
                    .Select(entry => entry.At));
        }
        else
        {
            Assert.Equal(expectedFree, Assert.Single(reports).Capacity.Free);
            Assert.False(HasClaimHold(Assert.Single(heartbeats)));
            Assert.Contains("envelope budget clamped", Assert.Single(logs).Line);
            if (Environment.GetEnvironmentVariable("JOB_RESULTS_DIR") is { Length: > 0 } results)
                File.WriteAllText(Path.Combine(results, "coding-admission-heartbeat.json"), JsonSerializer.Serialize(
                    new { telemetry = heartbeat, hostReportCapacity = reports[0].Capacity, admission = logs[0].Line },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        }

        static bool HasClaimHold(JsonElement heartbeat)
            => heartbeat.TryGetProperty("claimHold", out var hold) && hold.ValueKind != JsonValueKind.Null;
    }

    [Fact]
    public async Task Coding_heartbeat_names_a_post_merge_reservation_as_its_claim_hold()
    {
        // AGT-5237: the reservation closed coding claims for twelve hours while claimHold stayed null.
        using var root = new AdmissionDirectory();
        var options = root.Options("coding", hostMaxParallelism: 4, hostCodingSlots: 4, hostReviewSlots: 0);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 15, 6, 0, TimeSpan.Zero));
        var heartbeats = new List<JsonElement>();
        var reports = new List<HostReportRequest>();
        using var handler = new AdmissionTransport(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/capabilities", StringComparison.Ordinal))
                heartbeats.Add((await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("telemetry"));
            if (path.EndsWith("/reports", StringComparison.Ordinal))
            {
                var report = (await request.Content!.ReadFromJsonAsync<HostReportRequest>(ct))!;
                reports.Add(report);
                stop.Cancel();
                return Json(new HostReportResponse("accepted", report.Sequence,
                    new HostContractRangeDto(HostOrchestratorContract.Current, HostOrchestratorContract.Current),
                    1, "active", [], []));
            }
            return DefaultResponse(request, options);
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri(options.ServerUrl) };
        using var client = new TaskServerClient(http, options.RunnerId, options: options,
            usesDurableTaskServer: true, runnerInstanceId: "instance-admission", supportsHostOrchestrator: true)
        { PostMergeReservation = "coding slots 3/5 in use, above the post-merge share of 50%" };
        var daemon = new RemoteRunnerDaemon(options, client, _ => { },
            telemetryProbe: (active, _) => Sample(clock.GetUtcNow().UtcDateTime, 0, active))
        {
            AdmissionClock = clock,
            AdmissionRoleQuotaProbe = () => 12,
            AdmissionDiskProbe = () => Disk(false),
            AdmissionEnvelopeProbe = () => WorkerResourceEnvelope.Compute(12, 4, 0),
        };

        await daemon.RunAsync(stop.Token);

        var hold = heartbeats[0].GetProperty("claimHold");
        Assert.Equal("post-merge-reservation", hold.GetProperty("code").GetString());
        Assert.Equal("Due post-merge window has reserved coding capacity, waiting for: "
            + "coding slots 3/5 in use, above the post-merge share of 50%.", hold.GetProperty("reason").GetString());
        Assert.Equal(clock.GetUtcNow().UtcDateTime, hold.GetProperty("since").GetDateTime());
        Assert.Equal(0, Assert.Single(reports).Capacity.Free);
    }

    [Theory]
    [InlineData(true, "open", "worker-throttled")]
    [InlineData(false, "closed", "memory-pressure")]
    public async Task Coding_heartbeat_keeps_the_gate_open_only_when_a_throttled_worker_explains_the_pressure(
        bool throttled, string state, string reason)
    {
        // AGT-5623: on 28.12.2026 one slowed worker closed coding claims while the host had 39 GB available.
        const string worker = "agent-runner.service/worker-heavy";
        const long gib = 1024L * 1024 * 1024;
        using var root = new AdmissionDirectory();
        var options = root.Options("coding", hostMaxParallelism: 4, hostCodingSlots: 4, hostReviewSlots: 0);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 28, 4, 0, 0, TimeSpan.Zero));
        var heartbeats = new List<JsonElement>();
        var reports = new List<HostReportRequest>();
        using var handler = new AdmissionTransport(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/capabilities", StringComparison.Ordinal))
                heartbeats.Add((await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("telemetry"));
            if (path.EndsWith("/reports", StringComparison.Ordinal))
            {
                var report = (await request.Content!.ReadFromJsonAsync<HostReportRequest>(ct))!;
                reports.Add(report);
                stop.Cancel();
                return Json(new HostReportResponse("accepted", report.Sequence,
                    new HostContractRangeDto(HostOrchestratorContract.Current, HostOrchestratorContract.Current),
                    1, "active", [], []));
            }
            return DefaultResponse(request, options);
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri(options.ServerUrl) };
        using var client = new TaskServerClient(http, options.RunnerId, options: options,
            usesDurableTaskServer: true, runnerInstanceId: "instance-admission", supportsHostOrchestrator: true);
        var daemon = new RemoteRunnerDaemon(options, client, _ => { },
            telemetryProbe: (active, _) => Sample(clock.GetUtcNow().UtcDateTime, 0, active) with
            {
                MemoryTotalBytes = 62 * gib, MemoryAvailableBytes = 36 * gib, MemoryPressureAvg10 = 66,
            })
        {
            AdmissionClock = clock,
            AdmissionRoleQuotaProbe = () => 12,
            AdmissionDiskProbe = () => Disk(false),
            AdmissionEnvelopeProbe = () => WorkerResourceEnvelope.Compute(12, 4, 0),
            AdmissionWorkerPressureProbe = () => [new(worker, 65.5, throttled)],
        };

        await daemon.RunAsync(stop.Token);

        var gate = heartbeats[0].GetProperty("claimLoadGate");
        Assert.Equal(state, gate.GetProperty("state").GetString());
        Assert.Equal(reason, gate.GetProperty("reason").GetString());
        Assert.Equal(throttled ? worker : null, gate.GetProperty("throttledWorker").GetString());
        Assert.Equal(throttled, Assert.Single(reports).Capacity.Free > 0);
    }

    [Fact]
    public void Post_merge_reservation_holds_only_an_otherwise_admitting_host()
    {
        var open = new HostResourceAdmissionDecision(3, "load/core 0.10 is below 2.00", 0.1);
        var condition = PostMergeCodingAdmission.SlotsOrLoad(new CoverageHostLoad(0.72, 6) { CodingSlots = 2 }, 5);
        Assert.Equal("load/core 0.72, above the limit of 0.50", condition);
        // Share and slot ceiling count this runner's coding slots, not the six slots of the machine.
        Assert.Null(PostMergeCodingAdmission.Share(new CoverageHostLoad(0.1, 6) { CodingSlots = 2 }, 5));
        Assert.Equal("coding slots 5/5 in use, no free coding slot; load/core 0.72, above the limit of 0.50",
            PostMergeCodingAdmission.SlotsOrLoad(new CoverageHostLoad(0.72, 8) { CodingSlots = 5 }, 5));
        var held = HostAdmissionPolicy.ReservePostMergeCapacity(open, condition);
        Assert.Equal((0, "post-merge-reservation",
                "Due post-merge window has reserved coding capacity, waiting for: load/core 0.72, above the limit of 0.50."),
            (held.AvailableSlots, held.HoldCode, held.Reason));
        Assert.Same(open, HostAdmissionPolicy.ReservePostMergeCapacity(open, null));
        var loadGate = new HostResourceAdmissionDecision(0, "Sustained load gate closed", 3.1, HoldCode: "host-load-gate");
        Assert.Same(loadGate, HostAdmissionPolicy.ReservePostMergeCapacity(loadGate, condition));
    }

    [Theory]
    [InlineData("load")]
    [InlineData("quota")]
    [InlineData("disk")]
    [InlineData("missing")]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Legacy_fill_rechecks_after_the_first_lease(string changedFact)
    {
        using var root = new AdmissionDirectory();
        var options = root.Options("coding");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var stopWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new FakeTimeProvider();
        var now = clock.GetUtcNow().UtcDateTime;
        // The fake server keeps this lease live for the fixture's entire lifetime.
        var expiresAt = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        var lease = new RunLeaseInfoDto("AGT-1", options.RunnerId, options.RunnerName, options.Hostname,
            1, options.BackendName, "lease-admission", 7, now, expiresAt, "run-admission");
        var offers = new List<RunnerClaimRequest>();
        var renewal = new TaskCompletionSource<RunLeaseHeartbeatRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new AdmissionTransport(async (request, ct) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/runner/claim":
                    var offer = (await request.Content!.ReadFromJsonAsync<RunnerClaimRequest>(ct))!;
                    if (offer.IdempotencyKey == "prime")
                        return Json(new RunnerClaimResponse(RunnerClaimStatus.Empty, DesiredMaxParallelism: 24));
                    offers.Add(offer);
                    if (offers.Count == 1 && offer.AvailableSlots > 0)
                        return Json(new RunnerClaimResponse(RunnerClaimStatus.Claimed, lease.TaskKey,
                            ProjectName: "fixture", Lease: lease));
                    // Finish the pass with the first task still occupying its slot.
                    if (offers.Count > 1)
                        await renewal.Task.WaitAsync(ct);
                    stop.Cancel();
                    stopWorker.TrySetResult();
                    return Json(new RunnerClaimResponse(RunnerClaimStatus.Empty));
                case "/api/runner/artifacts/limits":
                    await stopWorker.Task.WaitAsync(stop.Token);
                    throw new OperationCanceledException(stop.Token);
                case "/api/runner/lease/renew":
                    renewal.TrySetResult((await request.Content!.ReadFromJsonAsync<RunLeaseHeartbeatRequest>(ct))!);
                    return Json(new RunLeaseResponse("Renewed", true, lease));
                case "/api/runner/lease/release":
                    return Json(new RunLeaseResponse("Released", false, lease));
                default:
                    return DefaultResponse(request, options);
            }
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri(options.ServerUrl) };
        using var client = new TaskServerClient(http, options.RunnerId, options: options);
        await client.ClaimAsync(new RunnerClaimRequest(options.RunnerId, options.RunnerName, options.Hostname,
            1, options.BackendName, AvailableSlots: 0, IdempotencyKey: "prime"), stop.Token);
        Assert.Equal(24, client.HostMaxParallelism);

        var daemon = new RemoteRunnerDaemon(options, client, _ => { },
            telemetryProbe: (active, _) => offers.Count > 0 && changedFact == "missing"
                ? null
                : Sample(now, offers.Count > 0 && changedFact == "load" ? 120 : 0, active))
        {
            AdmissionClock = clock,
            AdmissionRoleQuotaProbe = () => offers.Count > 0 && changedFact == "quota" ? 1 : 2,
            AdmissionDiskProbe = () => Disk(offers.Count > 0 && changedFact == "disk"),
        };
        await daemon.RunAsync(stop.Token);

        Assert.Collection(offers,
            first =>
            {
                Assert.Equal(2, first.AvailableSlots);
                Assert.Equal(24, first.EffectiveMaxParallelism);
            },
            second =>
            {
                Assert.Equal(0, second.AvailableSlots);
                Assert.Equal(1, second.ActiveSlots);
            });
        Assert.True(renewal.Task.IsCompletedSuccessfully);
        Assert.Equal(lease.FencingToken, (await renewal.Task).FencingToken);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Permit_fill_rechecks_before_accepting_and_before_starting_the_queue()
    {
        using var root = new AdmissionDirectory();
        var options = root.Options("coding");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var clock = new FakeTimeProvider();
        var now = clock.GetUtcNow().UtcDateTime;
        // The fake server keeps this lease live for the fixture's entire lifetime.
        var expiresAt = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        var firstTask = new TaskDto("task-1", "project-1", "AGT-1", "First", "3-progress", 2, now, now, "prompt");
        var secondTask = firstTask with { TaskId = "task-2", TaskKey = "AGT-2" };
        const long fence = 7;
        var firstRun = new RunDto("run-admission", firstTask.TaskId, "running", options.RunnerId, fence, now, now, null);
        var lease = new LeaseDto("lease-admission", firstRun.RunId, firstTask.TaskId, options.RunnerId,
            "instance-admission", fence, now, expiresAt, "active");
        var acceptance = new WorkPermitAcceptanceDto("accepted", "permit-1", firstRun, firstTask, lease,
            lease.ExpiresAt, []);
        var permits = new WorkPermitDto[]
        {
            new("permit-1", firstTask, 1, lease.ExpiresAt),
            new("permit-2", secondTask, 1, lease.ExpiresAt),
        };
        var accepted = new List<string>();
        var reports = new List<HostReportRequest>();
        var starts = new List<PersistedRunnerSlot>();
        var flushStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = false;
        using var handler = new AdmissionTransport(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/reports", StringComparison.Ordinal))
            {
                var report = (await request.Content!.ReadFromJsonAsync<HostReportRequest>(ct))!;
                reports.Add(report);
                if (reports.Count > 1)
                    closed = false;
                return Json(new HostReportResponse("accepted", report.Sequence,
                    new HostContractRangeDto(HostOrchestratorContract.Current, HostOrchestratorContract.Current),
                    1, "active", reports.Count == 1 ? permits : [], []));
            }
            if (path.EndsWith("/accept", StringComparison.Ordinal))
            {
                accepted.Add(path);
                closed = true;
                return Json(acceptance);
            }
            if (path == "/api/v1/artifact-limits")
            {
                starts.AddRange(new RunnerStateStore(options.StateDir).LoadAll());
                stop.Cancel();
                throw new OperationCanceledException(stop.Token);
            }
            if (path.EndsWith("/lease/renew", StringComparison.Ordinal))
                return Json(new LeaseResponse("renewed", lease));
            if (path.EndsWith("/lease/release", StringComparison.Ordinal))
                return Json(new LeaseResponse("released", lease with { Status = "released" }));
            // Hold the final send open. The fake server rejects it, so the
            // shipper still has to append its disconnect record to the outbox.
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                flushStarted.TrySetResult();
                await allowFlush.Task.WaitAsync(ct);
            }
            return DefaultResponse(request, options);
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri(options.ServerUrl) };
        using var client = new TaskServerClient(http, options.RunnerId, options: options,
            usesDurableTaskServer: true, runnerInstanceId: lease.InstanceId, supportsHostOrchestrator: true);
        var daemon = new RemoteRunnerDaemon(options, client, _ => { },
            telemetryProbe: (active, _) => Sample(now, 0, active))
        {
            AdmissionClock = clock,
            AdmissionRoleQuotaProbe = () => 2,
            AdmissionDiskProbe = () => Disk(closed),
            AdmissionEnvelopeProbe = () => WorkerResourceEnvelope.Compute(12, 4, 0),
        };
        var running = daemon.RunAsync(stop.Token);
        try
        {
            await Task.WhenAny(flushStarted.Task, running).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(running.IsCompleted, "Daemon returned with an outbox write in flight.");
            Assert.True(DurableRunOutbox.IsActive(firstRun.RunId), "Attempt closed during the final send.");
        }
        finally
        {
            allowFlush.SetResult();
            await running;
        }

        var outbox = Assert.Single(DurableRunOutbox.OpenAll(Path.Combine(options.WorkDir, "outbox")));
        Assert.Contains(outbox.Pending, item => item.PayloadJson.Contains("transport disconnected", StringComparison.Ordinal));
        Assert.Equal("/api/v1/work-permits/permit-1/accept", Assert.Single(accepted));
        Assert.Collection(reports,
            first => Assert.Equal(2, first.Capacity.Free),
            second =>
            {
                Assert.Equal(0, second.Capacity.Free);
                Assert.Equal("queued", Assert.Single(second.Work).Phase);
            });
        var started = Assert.Single(starts);
        Assert.Equal((firstRun.RunId, lease.LeaseId, lease.Fence),
            (started.RunId, started.Lease.LeaseId, started.Lease.FencingToken));
    }

    private static HostTelemetrySample Sample(DateTime now, double load, int active)
        => new(now, null, load, null, null, null, null, null, null, null, null, 12, active);

    private static HostDiskPressureDecision Disk(bool critical)
        => new(critical ? HostDiskPressureLevel.Critical : HostDiskPressureLevel.Healthy, "fixture disk", null);

    internal static HttpResponseMessage Json<T>(T body)
        => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    internal static HttpResponseMessage DefaultResponse(HttpRequestMessage request, RunnerOptions options)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/clients/register")
            return Json(new ClientRegisterResponse("admission-client", options.RunnerName, "service"));
        if (path == $"/api/v1/runners/{options.RunnerId}"
            || path.EndsWith("/capabilities", StringComparison.Ordinal)
            || path.EndsWith("/runner-git-capability", StringComparison.Ordinal))
            return Json<object?>(null);
        if (path.EndsWith("/clean-context/terminal", StringComparison.Ordinal))
            return Json(Array.Empty<string>());
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    internal sealed class AdmissionTransport(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => send(request, ct);
    }

    internal sealed class AdmissionDirectory : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"host-admission-{Guid.NewGuid():N}");

        public RunnerOptions Options(string role, int hostMaxParallelism = 4, int hostCodingSlots = 1,
            int hostReviewSlots = 1) => new()
        {
            ServerUrl = "http://task-server",
            RunnerId = "admission-runner",
            RunnerName = "Admission fixture",
            Hostname = "admission-host",
            BackendName = "fixture",
            Role = role,
            WorkDir = Path.Combine(_root, "work"),
            StateDir = Path.Combine(_root, "state"),
            ReviewWorkDir = Path.Combine(_root, "review"),
            ClaudeCliBin = Path.Combine(_root, "unused-claude"),
            CodexCliBin = Path.Combine(_root, "unused-codex"),
            BaseBranch = "main",
            HostMaxParallelism = hostMaxParallelism,
            HostCodingSlots = hostCodingSlots,
            HostReviewSlots = hostReviewSlots,
            PostMergeEnabled = false,
            PollSeconds = 1,
            HeartbeatSeconds = 5,
            TtlSeconds = 120,
            ServerRequestTimeoutSeconds = 15,
        };

        public void Dispose()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }
}
