using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

namespace AgentRunner.Tests;

// clock-independent: sample timestamps meet only the fixture clocks (policy `now` and the daemon's fake admission clock).

/// <summary>
/// AGT-4781: on 6 December 2026 the claim load threshold of runner-01 was
/// changed from 9.0 to 2.0 by editing /etc/agent-runner/runner-coding.env and
/// restarting agent-runner.service. The threshold is now a field of the runner
/// record: the daemon adopts it from Studio's answers while it runs, and the
/// environment value stays the bootstrap for a runner without a central value.
/// </summary>
public sealed class CentralClaimLoadThresholdTests(ITestOutputHelper output) : IDisposable
{
    private static readonly JsonSerializerOptions Json = CreateWireJson();
    private static readonly DateTime Start = new(2026, 12, 6, 23, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"central-load-threshold-{Guid.NewGuid():N}");

    private static JsonSerializerOptions CreateWireJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    [Fact]
    public void Gate_follows_a_changed_threshold_without_a_new_gate()
    {
        var gate = new RunnerLoadGate(9.0, TimeSpan.FromSeconds(120));
        var start = Start;
        var busy = Sample(4.51);

        Assert.False(gate.Observe(busy, start).Throttle);

        Assert.True(gate.SetThreshold(2.0));
        Assert.Equal(2.0, gate.Threshold);
        Assert.False(gate.Observe(busy, start.AddSeconds(10)).Throttle);
        var closed = gate.Observe(busy, start.AddSeconds(131));
        Assert.True(closed.Throttle);
        Assert.True(closed.EmitEvent);

        Assert.True(gate.SetThreshold(9.0));
        var reopened = gate.Observe(busy, start.AddSeconds(140));
        Assert.False(reopened.Throttle);
        Assert.True(reopened.EmitOpenEvent);

        Assert.False(gate.SetThreshold(9.0));
        Assert.False(gate.SetThreshold(double.NaN));
        Assert.False(gate.SetThreshold(0));
    }

    [Fact]
    public void Review_heartbeat_reports_its_last_load_decision_as_the_gate()
    {
        var gate = new ReviewLoadGateObservation();
        Assert.Null(gate.Snapshot(1.5, ClaimLoadThresholds.Bootstrap, Start));

        gate.Observe(ReviewSlotAdmissionPolicy.Decide(Sample(1.8), 0, 2, 1.5, now: Start), 0, Start);
        // A slot or disk decision carries no load and leaves the gate as it was.
        gate.Observe(new ReviewSlotAdmissionDecision(false, "slot ceiling reached (2/2)", null), 2, Start.AddSeconds(30));
        var closed = gate.Snapshot(1.5, ClaimLoadThresholds.Bootstrap, Start.AddSeconds(60))!;
        // AGT-4234: the gate also carries the memory facts it was decided with,
        // and a closed gate names load as its reason.
        Assert.Equal(new ClaimLoadGateDto("closed", 1.8, 1.5, 60, Start, 0, ClaimLoadThresholds.Bootstrap,
            ClaimGateReasons.Load, 8_000_000_000, 2_400_000_000, null, HostMemoryAdmission.MaximumPressureSomeAvg10),
            closed with { MemoryFactsMissing = null });
        Assert.Equal([HostMemoryAdmission.PressureFact], closed.MemoryFactsMissing);

        // The central threshold reopens it from the next decision.
        gate.Observe(ReviewSlotAdmissionPolicy.Decide(Sample(1.8), 0, 2, 2.0, now: Start), 0, Start.AddSeconds(90));
        Assert.Equal(new ClaimLoadGateDto("open", 1.8, 2.0, 0, Start.AddSeconds(90), 0, ClaimLoadThresholds.Central,
            null, 8_000_000_000, 2_400_000_000, null, HostMemoryAdmission.MaximumPressureSomeAvg10),
            gate.Snapshot(2.0, ClaimLoadThresholds.Central, Start.AddSeconds(100))! with { MemoryFactsMissing = null });
    }

    [Fact]
    public void Bootstrap_threshold_is_the_environment_value()
    {
        var (options, _, _, _) = RunnerOptions.Parse([], name => name == "RUNNER_CLAIM_MAX_LOAD_PER_CORE" ? "9.0" : null);
        using var http = new HttpClient(new Stub(_ => Ok("{}"))) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-env", options: options);

        Assert.Equal(9.0, client.ClaimMaxLoadPerCore);
        Assert.Equal(ClaimLoadThresholds.Bootstrap, client.ClaimMaxLoadPerCoreSource);
    }

    [Fact]
    public async Task Capability_answer_sets_and_clears_the_central_threshold()
    {
        CentralClaimLoadThresholdDto? policy = new(2.0);
        var now = Start;
        using var http = new HttpClient(new Stub(_ => Ok(JsonSerializer.Serialize(new
        {
            runnerId = "runner-central", name = "kori-coding", hostId = "kori", instanceId = "kori:fixture",
            runnerVersion = "1.0.0", protocolVersion = TaskServerProtocol.Current, status = "active",
            registeredAt = now, lastSeenAt = now, capabilities = Array.Empty<object>(),
            claimLoadThreshold = policy,
        }, Json)))) { BaseAddress = new Uri("http://task-server") };
        var options = Options(bootstrapThreshold: 9.0);
        using var client = new TaskServerClient(http, options.RunnerId, usesDurableTaskServer: true,
            options: options, runnerInstanceId: "kori:fixture");

        await Advertise(client);
        Assert.Equal(2.0, client.ClaimMaxLoadPerCore);
        Assert.Equal(ClaimLoadThresholds.Central, client.ClaimMaxLoadPerCoreSource);

        // An answer without the field (an older server) keeps the adopted value.
        policy = null;
        await Advertise(client);
        Assert.Equal(2.0, client.ClaimMaxLoadPerCore);

        // A value outside the accepted range is ignored.
        policy = new(1000);
        await Advertise(client);
        Assert.Equal(2.0, client.ClaimMaxLoadPerCore);

        // The record without a central value returns the runner to its bootstrap value.
        policy = new(null);
        await Advertise(client);
        Assert.Equal(9.0, client.ClaimMaxLoadPerCore);
        Assert.Equal(ClaimLoadThresholds.Bootstrap, client.ClaimMaxLoadPerCoreSource);
    }

    [Fact]
    public async Task Running_daemon_applies_a_central_threshold_from_the_next_poll()
    {
        var options = Options(bootstrapThreshold: 9.0);
        var server = new ClaimServer();
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server"), Timeout = Timeout.InfiniteTimeSpan };
        using var client = new TaskServerClient(http, options.RunnerId, options: options);
        var logs = new ConcurrentQueue<string>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        // 4.51 load per core, the value of the 6 December gate line.
        var daemon = new RemoteRunnerDaemon(options, client, logs.Enqueue,
            telemetryProbe: (active, _) => Sample(4.51, active))
        {
            // AGT-4216: fresh admission checks sample age, quota, disk and envelope;
            // fix them so the shared host's cgroup, load and disk cannot decide.
            AdmissionClock = new FakeTimeProvider(new DateTimeOffset(Start)),
            AdmissionRoleQuotaProbe = () => 4,
            AdmissionDiskProbe = () => new(HostDiskPressureLevel.Healthy, "fixture disk", null),
            AdmissionEnvelopeProbe = () => WorkerResourceEnvelope.Compute(4, options.HostCodingSlots,
                options.HostReviewSlots, options.WorkerCpuBurst),
        };
        var run = daemon.RunAsync(stop.Token);
        try
        {
            await WaitFor(() => server.Claims.Count(claim => claim.AvailableSlots > 0) >= 2, logs, "two open polls");
            Assert.Contains(logs, line => line.Contains("claim-load-gate threshold=9.00 source=bootstrap", StringComparison.Ordinal));
            Assert.DoesNotContain(logs, line => line.Contains("claim-load-gate closed", StringComparison.Ordinal));

            server.Policy = new(2.0);
            await WaitFor(() => logs.Any(line => line.Contains(
                "claim-load-gate closed loadPerCore=4.51 threshold=2.00 source=central", StringComparison.Ordinal)),
                logs, "the gate closed under the central threshold");
            Assert.Contains(logs, line => line.Contains(
                "claim-load-gate threshold=2.00 previous=9.00 source=central; applied without a restart", StringComparison.Ordinal));
            var closedAt = server.Claims.Count;
            await WaitFor(() => server.Claims.Count > closedAt + 1, logs, "a gated poll");
            Assert.Equal(0, server.Claims.Last().AvailableSlots);

            server.Policy = new(null);
            await WaitFor(() => logs.Any(line => line.Contains(
                "claim-load-gate threshold=9.00 previous=2.00 source=bootstrap; applied without a restart", StringComparison.Ordinal)),
                logs, "the bootstrap threshold again");
            var reopenedAt = server.Claims.Count;
            await WaitFor(() => server.Claims.Skip(reopenedAt).Any(claim => claim.AvailableSlots > 0), logs, "an open poll");
            Assert.False(run.IsCompleted, "the daemon kept running across both changes");
        }
        finally
        {
            await stop.CancelAsync();
            try { await run.WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (OperationCanceledException) { }
            foreach (var line in logs.Where(line => line.Contains("claim-load-gate", StringComparison.Ordinal)).Distinct())
                output.WriteLine(line);
        }
    }

    private static Task Advertise(TaskServerClient client)
        => client.AdvertiseCapabilitiesAsync(
            [new AdvertisedCapabilityDto(CapabilityProtocol.CodingExecutor, "executor")], null, 1, CancellationToken.None);

    private static HostTelemetrySample Sample(double loadPerCore, int activeSlots = 0)
        => new(Start, 50, loadPerCore * 4, loadPerCore * 4, loadPerCore * 4, 8_000_000_000, 16_000_000_000,
            0, 0, 0, 0, 4, activeSlots);

    private RunnerOptions Options(double bootstrapThreshold) => new()
    {
        ServerUrl = "http://task-server",
        RunnerId = "runner-central",
        RunnerName = "kori-coding",
        Hostname = "kori",
        BackendName = "fake-task-server",
        WorkDir = Path.Combine(_root, "work"),
        StateDir = Path.Combine(_root, "state"),
        BaseBranch = "main",
        ClaudeCliBin = "claude",
        TtlSeconds = 120,
        HeartbeatSeconds = 30,
        RunTimeoutSeconds = 120,
        HostMaxParallelism = 2,
        PollSeconds = 1,
        ServerRequestTimeoutSeconds = 5,
        IdleWatchdogMinutes = 3,
        ClaimMaxLoadPerCore = bootstrapThreshold,
        LoadGateSustainedSeconds = 0,
    };

    private static async Task WaitFor(Func<bool> condition, ConcurrentQueue<string> logs, string what)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (waited.Elapsed > TimeSpan.FromSeconds(30))
                throw new Xunit.Sdk.XunitException($"Timed out waiting for {what}. Daemon log:{Environment.NewLine}"
                    + string.Join(Environment.NewLine, logs));
            await Task.Delay(50);
        }
    }

    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    public void Dispose() => ResilientDirectory.TryDelete(_root);

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }

    /// <summary>A legacy claim plane that never grants work and states the runner record's threshold on every poll.</summary>
    private sealed class ClaimServer : HttpMessageHandler
    {
        private CentralClaimLoadThresholdDto? _policy = new(null);
        public ConcurrentQueue<RunnerClaimRequest> Claims { get; } = new();

        public CentralClaimLoadThresholdDto? Policy
        {
            get => Volatile.Read(ref _policy);
            set => Volatile.Write(ref _policy, value);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            object response;
            switch (path)
            {
                case "/api/clients/register":
                    response = new ClientRegisterResponse("runner-central", "kori-coding", "service");
                    break;
                case "/api/runner/project-chat/claim":
                    response = new RemoteChatWorkClaimResponse(RemoteChatWorkClaimStatuses.Empty);
                    break;
                case "/api/runner/claim":
                    var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                    Claims.Enqueue(JsonSerializer.Deserialize<RunnerClaimRequest>(body, Json)!);
                    response = new RunnerClaimResponse(RunnerClaimStatus.Empty, ClaimLoadThreshold: Policy);
                    break;
                default:
                    if (path.StartsWith("/api/clients/", StringComparison.Ordinal)
                        || path.StartsWith("/api/runner/", StringComparison.Ordinal))
                    {
                        response = new { };
                        break;
                    }
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            }
            return Ok(JsonSerializer.Serialize(response, Json));
        }
    }
}
