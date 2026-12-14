using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5033: the worker rollout on k3s. A new runner pod keeps claim admission
/// closed until it acknowledges the exact release, enrolls as the slot identity
/// the old pod does not hold, and the old pod's preStop drain lets its running
/// review settle under the lease it already holds.
/// </summary>
public sealed class RunnerPodRolloutTests : IDisposable
{
    private const string RunnerVersion = "1.2.3";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string Image = "ghcr.io/agent-orc/agent-host@sha256:" + new string('a', 64);
    private static readonly string Commit = new('c', 40);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "runner-pod-rollout-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best effort */ }
        ReviewAttemptTemp.SweepOrphans(ReviewAttemptTemp.DefaultBase(), _root, new HashSet<string>(), _ => { });
    }

    [Fact]
    public async Task A_new_pod_keeps_admission_closed_until_it_acknowledges_the_exact_release()
    {
        var settings = Settings("runner-review-new");
        Enroll("a", "runner_review_a");
        Enroll("b", "runner_review_b");
        var logs = new ConcurrentQueue<string>();
        using var slot = await AcquireAsync(settings, logs);
        var plane = new PodPlane { ServerVersion = "1.2.2" };
        using var http = new HttpClient(plane) { BaseAddress = new Uri("http://task-server") };
        var options = Options(slot);
        using var client = new TaskServerClient(http, options.RunnerId, usesDurableTaskServer: true, options: options);
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var acknowledgement = RunnerPodRelease.AcknowledgeAsync(settings, slot, client, Identity(), RunnerVersion,
            logs.Enqueue, shutdown.Token, Clock, retry: TimeSpan.FromMilliseconds(20));
        await WaitForAsync(() => logs.Any(line => line.Contains("control plane runs 1.2.2", StringComparison.Ordinal)), logs);

        // The control plane still runs the previous release: no acknowledgement,
        // not ready, and no claim has been asked for.
        await Task.Delay(200);
        Assert.False(acknowledgement.IsCompleted);
        Assert.Null(slot.ReadAcknowledgement());
        Assert.Equal(1, RunnerPodRelease.ReadyExitCode(settings, slot, logs.Enqueue));
        Assert.Equal(0, plane.ClaimAttempts);

        plane.ServerVersion = RunnerVersion;
        Assert.Equal(0, await acknowledgement.WaitAsync(TimeSpan.FromSeconds(20)));
        var record = slot.ReadAcknowledgement();
        Assert.NotNull(record);
        Assert.Equal(("runner-review-new", "a", Image, RunnerVersion, Commit, RunnerVersion),
            (record!.Pod, record.Slot, record.Image, record.Version, record.Commit, record.ServerVersion));
        Assert.Equal(0, RunnerPodRelease.ReadyExitCode(settings, slot, logs.Enqueue));
        Assert.True(RunnerPodRelease.OpenedAdmission(settings, slot));
        Assert.False(RunnerPodRelease.OpenedAdmission(Settings("runner-review-other"), slot));
        Assert.Equal(0, plane.ClaimAttempts);

        // Only now does the daemon start, and with it claim admission.
        var run = new RemoteReviewDaemon(options, client, logs.Enqueue, Admitting, AdmittingBudget()) { AdmissionClock = Clock }
            .RunAsync(shutdown.Token);
        await WaitForAsync(() => plane.ClaimAttempts > 0, logs);
        Assert.Contains(logs, line => line.Contains("pod release acknowledged", StringComparison.Ordinal)
            && line.Contains($"commit {Commit}", StringComparison.Ordinal));
        await shutdown.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_pod_that_does_not_run_the_declared_image_never_opens_admission()
    {
        var settings = Settings("runner-coding-new");
        Enroll("a", "runner_coding_a");
        Enroll("b", "runner_coding_b");
        var logs = new ConcurrentQueue<string>();
        using var slot = await AcquireAsync(settings, logs);
        var plane = new PodPlane { ServerVersion = RunnerVersion };
        using var http = new HttpClient(plane) { BaseAddress = new Uri("http://task-server") };
        var options = Options(slot, role: "coding");
        using var client = new TaskServerClient(http, options.RunnerId, usesDurableTaskServer: true, options: options);
        var other = Identity() with { ImageRef = "ghcr.io/agent-orc/agent-host@sha256:" + new string('b', 64) };

        var refused = await RunnerPodRelease.AcknowledgeAsync(settings, slot, client, other, RunnerVersion,
            logs.Enqueue, CancellationToken.None, Clock, retry: TimeSpan.FromMilliseconds(20));

        Assert.Equal(3, refused);
        Assert.Null(slot.ReadAcknowledgement());
        Assert.Equal(1, RunnerPodRelease.ReadyExitCode(settings, slot, logs.Enqueue));
        // Its preStop hook must not wait for a daemon that never started.
        Assert.False(RunnerPodRelease.OpenedAdmission(settings, slot));
        Assert.Contains(logs, line => line.Contains("pod release refused", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("tag", "1.2.3", "1.2.3", false, true)]
    [InlineData("other-image", "1.2.3", "1.2.3", false, true)]
    [InlineData("no-commit", "1.2.3", "1.2.3", false, true)]
    [InlineData("pinned", "0.0.0", "0.0.0", false, true)]
    [InlineData("pinned", "1.2.3", null, false, false)]
    [InlineData("pinned", "1.2.3", "1.2.2", false, false)]
    [InlineData("pinned", "1.2.3", "1.2.3", true, false)]
    public void The_release_decision_names_the_exact_release_only(
        string variant, string runnerVersion, string? serverVersion, bool acknowledged, bool permanent)
    {
        var expected = variant == "tag" ? "ghcr.io/agent-orc/agent-host:v1.2.3" : Image;
        var identity = variant switch
        {
            "other-image" => Identity() with { ImageRef = "ghcr.io/agent-orc/agent-host@sha256:" + new string('b', 64) },
            "no-commit" => Identity() with { Commit = null },
            "tag" => Identity() with { ImageRef = expected },
            _ => Identity(),
        };

        var decision = RunnerPodRelease.Decide(expected, identity, runnerVersion, serverVersion);

        Assert.Equal((acknowledged, permanent), (decision.Acknowledged, decision.Permanent));
    }

    [Fact]
    public async Task A_new_pod_enrolls_as_the_slot_the_old_pod_does_not_hold()
    {
        Enroll("a", "runner_review_a");
        Enroll("b", "runner_review_b");
        var logs = new ConcurrentQueue<string>();
        using var old = await AcquireAsync(Settings("runner-review-old"), logs);
        using var fresh = await AcquireAsync(Settings("runner-review-new"), logs);

        Assert.Equal("a", old.Name);
        Assert.Equal("b", fresh.Name);
        Assert.Equal("runner_review_a", old.Environment()["RUNNER_ID"]);
        Assert.Equal("runner_review_b", fresh.Environment()["RUNNER_ID"]);
        Assert.Equal(fresh.StateDirectory, fresh.Environment()["RUNNER_STATE_DIR"]);
        Assert.Equal(fresh.TokenFile, fresh.Environment()["RUNNER_AUTH_TOKEN_FILE"]);
        Assert.False(fresh.Environment().ContainsKey("RUNNER_SERVER_URL"));

        // A third pod waits with admission closed until a slot settles.
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunnerPodSlots.AcquireAsync(
            Settings("runner-review-third"), logs.Enqueue, stop.Token, Clock, retry: TimeSpan.FromMilliseconds(20),
            confirmation: TimeSpan.FromMilliseconds(5)));
        Assert.Contains(logs, line => line.Contains("no free runner slot", StringComparison.Ordinal)
            && line.Contains("held by runner-review-old", StringComparison.Ordinal));
        // The old pod's probe and preStop hook find its own slot by pod name.
        Assert.Equal("a", RunnerPodSlots.FindOwned(Settings("runner-review-old"))?.Name);
    }

    [Fact]
    public async Task A_slot_left_with_work_is_taken_over_before_a_free_one_and_a_restart_keeps_its_slot()
    {
        Enroll("a", "runner_coding_a");
        Enroll("b", "runner_coding_b");
        var stale = Path.Combine(_root, "slots", "b", RunnerPodSlot.OwnerFileName);
        await File.WriteAllTextAsync(stale, JsonSerializer.Serialize(
            new RunnerPodSlotOwner("runner-coding-killed", Image, PodPlane.Now - RunnerPodSlots.StaleAfter - TimeSpan.FromMinutes(1)), Json));
        Directory.CreateDirectory(Path.Combine(_root, "slots", "b", "state"));
        CodingDrainGuard.RequestDrain(Path.Combine(_root, "slots", "b", "state"));
        var logs = new ConcurrentQueue<string>();

        using (var takeover = await AcquireAsync(Settings("runner-coding-new"), logs))
        {
            Assert.Equal("b", takeover.Name);
            // The drain marker of the killed pod would stop the new daemon at once.
            Assert.Null(CodingDrainGuard.ReadRequest(takeover.StateDirectory));
        }
        using var restarted = await AcquireAsync(Settings("runner-coding-new"), logs);
        Assert.Equal("b", restarted.Name);
    }

    [Fact]
    public async Task An_old_pod_drain_lets_its_running_review_settle_under_the_original_lease()
    {
        Enroll("a", "review-runner");
        Enroll("b", "runner_review_b");
        var logs = new ConcurrentQueue<string>();
        var oldSettings = Settings("runner-review-old");
        using var oldSlot = await AcquireAsync(oldSettings, logs);
        var options = Options(oldSlot, drainTimeoutSeconds: 60);
        var state = new ReviewStateStore(options.StateDir);
        await CreateRunningReviewAsync(state);
        var plane = new PodPlane { ServerVersion = RunnerVersion, BlockReport = true };
        using var http = new HttpClient(plane) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId, usesDurableTaskServer: true, options: options);
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = new RemoteReviewDaemon(options, client, logs.Enqueue, Admitting, AdmittingBudget()) { AdmissionClock = Clock }
            .RunAsync(shutdown.Token);
        await plane.WaitForReportAsync().WaitAsync(TimeSpan.FromSeconds(30));

        // The new pod is ready on the other slot; the Deployment now stops the
        // old pod, whose preStop hook drains it.
        using var newSlot = await AcquireAsync(Settings("runner-review-new"), logs);
        Assert.Equal("b", newSlot.Name);
        var drain = RunnerPodRelease.DrainAsync(options, logs.Enqueue, CancellationToken.None);
        await WaitForAsync(() => ReviewDrainGuard.ReadDrainAcknowledgement(options.StateDir) is not null, logs);
        var claimsAtDrain = plane.ClaimAttempts;
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.False(drain.IsCompleted);
        Assert.False(run.IsCompleted);
        Assert.Equal(claimsAtDrain, plane.ClaimAttempts);

        plane.ReleaseReport();
        Assert.Equal(0, await drain.WaitAsync(TimeSpan.FromSeconds(30)));
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(claimsAtDrain, plane.ClaimAttempts);
        Assert.NotEmpty(plane.Reports);
        Assert.All(plane.Reports, report =>
        {
            Assert.Equal(("lease-1", 17L, "review-report:attempt-1:17"), (report.LeaseId, report.Fence, report.IdempotencyKey));
        });
        Assert.All(plane.Renewals, renewal => Assert.Equal(("lease-1", 17L), (renewal.LeaseId, renewal.Fence)));
        Assert.Contains(logs, line => line.Contains("review daemon drained", StringComparison.Ordinal));
        Assert.True(oldSlot.ReleaseIfSettled("review", logs.Enqueue));
        Assert.Null(oldSlot.ReadOwner());
    }

    [Fact]
    public async Task A_coding_pod_drain_returns_only_after_the_daemon_reports_no_attempts()
    {
        Enroll("a", "runner_coding_a");
        Enroll("b", "runner_coding_b");
        var logs = new ConcurrentQueue<string>();
        using var slot = await AcquireAsync(Settings("runner-coding-old"), logs);
        var options = Options(slot, role: "coding", drainTimeoutSeconds: 30);

        var drain = RunnerPodRelease.DrainAsync(options, logs.Enqueue, CancellationToken.None);
        await WaitForAsync(() => CodingDrainGuard.ReadRequest(options.StateDir) is not null, logs);
        var request = CodingDrainGuard.ReadRequest(options.StateDir)!;
        CodingDrainGuard.Acknowledge(options.StateDir, request, 1);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.False(drain.IsCompleted);

        CodingDrainGuard.Acknowledge(options.StateDir, request, 0);
        Assert.Equal(0, await drain.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void Pod_mode_needs_the_pod_name_an_absolute_slot_folder_and_two_slots()
    {
        Assert.Null(RunnerPodSettings.FromEnvironment(_ => null));
        Dictionary<string, string?> Variables(string? slots = null, string? directory = "/var/lib/agent-host/review/slots")
            => new()
            {
                [RunnerPodSettings.ReleaseImageVariable] = Image,
                [RunnerPodSettings.PodNameVariable] = "runner-review-1",
                [RunnerPodSettings.SlotsDirectoryVariable] = directory,
                [RunnerPodSettings.SlotsVariable] = slots,
            };
        var settings = RunnerPodSettings.FromEnvironment(name => Variables().GetValueOrDefault(name));
        Assert.Equal(["a", "b"], settings!.Slots);
        var withoutPod = Variables();
        withoutPod.Remove(RunnerPodSettings.PodNameVariable);
        foreach (var broken in new[] { Variables(slots: "a"), Variables(slots: "a,a"), Variables(directory: "slots"), withoutPod })
            Assert.Throws<ArgumentException>(() => RunnerPodSettings.FromEnvironment(name => broken.GetValueOrDefault(name)));
    }

    private RunnerPodSettings Settings(string pod)
        => new(pod, Image, Path.Combine(_root, "slots"), ["a", "b"]);

    private void Enroll(string slot, string runnerId)
    {
        var folder = Path.Combine(_root, "slots", slot);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, RunnerPodSlot.InstallationFileName),
            $"RUNNER_SERVER_URL=https://studio-dev.kori.internal\nRUNNER_ID={runnerId}\nRUNNER_NAME=kori-dev-{slot}\n" +
            "RUNNER_AUTH_TOKEN_FILE=/home/operator/.config/agent-host/runner.token\n");
        var token = Path.Combine(folder, RunnerPodSlot.TokenFileName);
        File.WriteAllText(token, "test-" + Guid.NewGuid().ToString("N"));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(token, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static Task<RunnerPodSlot> AcquireAsync(RunnerPodSettings settings, ConcurrentQueue<string> logs)
        => RunnerPodSlots.AcquireAsync(settings, logs.Enqueue, CancellationToken.None, Clock,
            retry: TimeSpan.FromMilliseconds(20), confirmation: TimeSpan.FromMilliseconds(5));

    /// <summary>A fixed "now" with real timers: slot staleness and admission samples read it.</summary>
    private static readonly TimeProvider Clock = new FixedClock(PodPlane.Now);

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }

    private static RunnerReleaseIdentityDto Identity() => new("v1.2.3", RunnerVersion, Commit, null, Image);

    private RunnerOptions Options(RunnerPodSlot slot, string role = "review", int drainTimeoutSeconds = 3600) => new()
    {
        ServerUrl = "http://task-server",
        RunnerId = slot.Environment()["RUNNER_ID"],
        RunnerName = slot.Environment()["RUNNER_ID"],
        Hostname = "kori-dev",
        BackendName = "test",
        Role = role,
        WorkDir = slot.WorkDirectory,
        ReviewWorkDir = _root,
        StateDir = slot.StateDirectory,
        BaseBranch = "main",
        ClaudeCliBin = "test",
        CodexCliBin = "test",
        TtlSeconds = 120,
        HeartbeatSeconds = 3600,
        HandoffLeaseTtlSeconds = 300,
        PollSeconds = 1,
        HostMaxParallelism = 1,
        IdleWatchdogMinutes = 60,
        ServerRequestTimeoutSeconds = 120,
        DrainTimeoutSeconds = drainTimeoutSeconds,
    };

    private static async Task WaitForAsync(Func<bool> condition, ConcurrentQueue<string> logs)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            while (!condition()) await Task.Delay(20, deadline.Token);
        }
        catch (OperationCanceledException exception)
        {
            throw new TimeoutException("Condition not reached. Recent logs:\n" + string.Join("\n", logs.TakeLast(40)), exception);
        }
    }

    private static HostTelemetrySample Admitting(int activeSlots, TaskServerConnectivitySnapshot? _)
        => new(PodPlane.Now, CpuPercent: 1.0, Load1: 0.0, Load5: 0.0, Load15: 0.0, MemoryUsedBytes: null,
            MemoryTotalBytes: null, SwapInBytesPerSecond: null, SwapOutBytesPerSecond: null, CpuStealPercent: null,
            IoWaitPercent: null, CpuCores: Environment.ProcessorCount, ActiveSlots: activeSlots);

    private static ReviewPlaneBudgetProbe AdmittingBudget() => new(() => 12, () => "max 100000", () => string.Empty);

    /// <summary>
    /// A review the old pod is running: a handed-off slot with a durable result
    /// whose report is still owed under lease-1, fence 17.
    /// </summary>
    private async Task CreateRunningReviewAsync(ReviewStateStore state)
    {
        var workspace = Path.Combine(_root, "review-attempt-1-f17", "repository");
        Directory.CreateDirectory(workspace);
        var slot = state.Create(Claim(), workspace);
        await File.WriteAllTextAsync(Path.Combine(slot.WorkerDirectory, "review-result.json"), JsonSerializer.Serialize(
            new DetachedReviewResult(
                new ReviewExecutionEvidence("Pass",
                    new ReviewWorkspaceProofDto("example/repository", new string('a', 40), new string('a', 40), "main",
                        false, false, new string('b', 64), "review-attempt-1-f17"),
                    [], [], []),
                null, null, PodPlane.Now), Json));
        state.Save(slot with { Phase = "handed-off" });
    }

    private static ReviewAttemptDto Attempt => new(
        "attempt-1", "subject-1", "AGT-5033", 1, "leased", "review-runner", "kori-dev", 17, PodPlane.Now,
        null, null, null, null);

    private static ReviewClaimResponse Claim()
    {
        var subject = new ReviewSubjectDto("subject-1", "AGT-5033", "run-1", "example/repository", null,
            new string('a', 40), null, "bundle", new string('b', 64), "coding-host", "policy-v1",
            new ReviewPlanDto([], []), PodPlane.Now);
        return new ReviewClaimResponse("claimed", Attempt, subject, PodPlane.Lease(17));
    }

    /// <summary>
    /// The DEV control plane as a runner pod sees it: protocol negotiation that
    /// answers a release version, and a review plane with no queued work that
    /// can hold the report of an adopted review open.
    /// </summary>
    private sealed class PodPlane : HttpMessageHandler
    {
        internal static readonly DateTime Now = new(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);

        // Far beyond any run of this test, so the held lease never expires while the review settles.
        private static readonly DateTime LeaseExpiry = new(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private readonly TaskCompletionSource _reportEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseReport = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<ReviewReportRequest> _reports = new();
        private readonly ConcurrentQueue<ReviewLeaseRenewRequest> _renewals = new();
        private int _claimAttempts;

        public volatile string? ServerVersion;
        public bool BlockReport { get; init; }
        public int ClaimAttempts => Volatile.Read(ref _claimAttempts);
        public IReadOnlyList<ReviewReportRequest> Reports => _reports.ToArray();
        public IReadOnlyList<ReviewLeaseRenewRequest> Renewals => _renewals.ToArray();
        public Task WaitForReportAsync() => _reportEntered.Task;
        public void ReleaseReport() => _releaseReport.TrySetResult();

        internal static ReviewLeaseDto Lease(long fence)
            => new("lease-1", "attempt-1", "subject-1", "review-runner", "instance-1", "kori-dev", fence, Now,
                LeaseExpiry, "active", $"review-attempt-1-f{fence}", 25000, 23);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path == "/api/v1/protocol/compatibility")
                return JsonResponse(new ProtocolCompatibilityResponse(true, new ProtocolRangeDto(
                    TaskServerProtocol.Current, TaskServerProtocol.MinimumSupported, TaskServerProtocol.MaximumSupported,
                    ServerVersion ?? "unknown", "orchestrator-monolith", ["runner", "review-runner"],
                    ["review-plane", "capability-advertisement", "orchestration-plane"])));
            if (path.EndsWith("/capabilities", StringComparison.Ordinal))
            {
                var advertisement = await ReadAsync<CapabilityAdvertisementRequest>(request);
                return JsonResponse(new RunnerCapabilitySnapshotDto(advertisement.RunnerId, "review-runner", "kori-dev",
                    advertisement.InstanceId, "test", TaskServerProtocol.Current, "active", Now, Now,
                    new RemoteHostAdmissionDto("kori-dev", "open", null, null, null, null), [], null));
            }
            if (request.Method == HttpMethod.Put && path.StartsWith("/api/v1/runners/", StringComparison.Ordinal))
            {
                var registration = await ReadAsync<RegisterRunnerRequest>(request);
                return JsonResponse(new RunnerDto(path["/api/v1/runners/".Length..], registration.Name, registration.HostId,
                    registration.InstanceId, registration.RunnerVersion, registration.ProtocolVersion, "active", Now, Now));
            }
            if (path.EndsWith("/review-claims", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _claimAttempts);
                return JsonResponse(new ReviewClaimResponse("empty", Message: "No queued review."));
            }
            if (request.Method == HttpMethod.Get && path.StartsWith("/api/v1/reviews/attempts/", StringComparison.Ordinal))
                return JsonResponse(Attempt);
            if (path.EndsWith("/lease/renew", StringComparison.Ordinal))
            {
                var renew = await ReadAsync<ReviewLeaseRenewRequest>(request);
                _renewals.Enqueue(renew);
                return JsonResponse(Lease(renew.Fence));
            }
            if (path.EndsWith("/report", StringComparison.Ordinal))
            {
                var report = await ReadAsync<ReviewReportRequest>(request);
                _reports.Enqueue(report);
                _reportEntered.TrySetResult();
                if (BlockReport) await _releaseReport.Task.WaitAsync(cancellationToken);
                return JsonResponse(new ReviewReportDto("report-1", "attempt-1", "subject-1", report.Outcome,
                    report.FailureClassification, "accepted", new string('c', 64), Now, false, "5-human-review"));
            }
            if (path.EndsWith("/cleanup", StringComparison.Ordinal))
                return JsonResponse(new ReviewCleanupResponse("cleaned", "attempt-1", Now, false));
            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent($"unexpected pod plane request: {path}"),
            };
        }

        private static async Task<T> ReadAsync<T>(HttpRequestMessage request)
            => JsonSerializer.Deserialize<T>(await request.Content!.ReadAsStringAsync(), Json)
               ?? throw new InvalidDataException($"Request body was not valid {typeof(T).Name} JSON.");

        private static HttpResponseMessage JsonResponse<T>(T value)
            => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Json)) };
    }
}
