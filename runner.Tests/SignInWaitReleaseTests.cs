using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Contracts.RunnerWire;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5481: the daemon reports the sign-in wait of its worker with the lease
/// heartbeat. When the wait expires, it gives the card back and frees the slot.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class SignInWaitReleaseTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] HomeVariables = ["HOME", "CODEX_HOME"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sign-in-wait-{Guid.NewGuid():N}");
    private readonly string?[] _homes = HomeVariables.Select(Environment.GetEnvironmentVariable).ToArray();

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task An_expired_wait_is_reported_and_then_gives_back_the_card_with_its_follow_up()
    {
        PlatformGate.LinuxOnly("the detached worker result is verified through /proc");
        var origin = Path.Combine(_root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed"));
        // The worker finds no Codex sign-in in this home, so it waits.
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        Environment.SetEnvironmentVariable("HOME", home);
        Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(home, ".codex"));

        var options = Options(origin);
        var server = new WaitingTaskServer(options);
        using var http = new HttpClient(server)
        {
            BaseAddress = new Uri(options.ServerUrl),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        using var client = new TaskServerClient(http, options.RunnerId, options: options);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var logs = new ConcurrentQueue<string>();
        var daemonTask = new RemoteRunnerDaemon(options, client, logs.Enqueue).RunAsync(stop.Token);
        Process? worker = null;
        try
        {
            var wait = await WithinAsync(server.Waiting.Task, logs);
            Assert.Equal(RunCapacityWaitReasons.CodexSignInRequired, wait.Reason);

            // The worker writes this result after ten minutes; see CarWorkerExecutionTests.
            var slot = Assert.Single(new RunnerStateStore(options.StateDir).LoadAll());
            Assert.Equal(600, DurableAgentProcess.TryReadSpec(slot.WorkerDirectory)!.SignInWaitLimitSeconds);
            worker = Process.GetProcessById(slot.ProcessId!.Value);
            var result = Path.Combine(slot.WorkerDirectory, "result.json");
            await File.WriteAllTextAsync(result + ".tmp", JsonSerializer.Serialize(new DetachedJobResult(
                125, "", "No free provider sign-in after 10 minutes: codex-sign-in-required", false, DateTime.UnixEpoch,
                LaunchFailed: true, RunnerFailureReason: RunCapacityWaitReasons.Expired), Json));
            File.Move(result + ".tmp", result);

            var release = await WithinAsync(server.Released.Task, logs);
            Assert.Equal(RunCapacityWaitReasons.Expired, release.Outcome);
            Assert.Contains("codex-sign-in-required", release.Detail, StringComparison.Ordinal);
            // The follow-up of the card was not consumed.
            Assert.DoesNotContain(server.Renewals, renewal => renewal.StartedPromptSha256 is not null);
            // The slot is free: the daemon asks for the next card.
            await WithinAsync(server.ClaimedAgain.Task, logs);
            Assert.Empty(new RunnerStateStore(options.StateDir).LoadAll());
        }
        finally
        {
            await stop.CancelAsync();
            try { await daemonTask.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { }
            if (worker is { HasExited: false }) worker.Kill(entireProcessTree: true);
        }
    }

    private static async Task<T> WithinAsync<T>(Task<T> task, ConcurrentQueue<string> logs)
    {
        try { return await task.WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (TimeoutException)
        {
            throw new Xunit.Sdk.XunitException("The expected request never arrived. Daemon journal:\n" + string.Join("\n", logs));
        }
    }

    private RunnerOptions Options(string origin) => new()
    {
        ServerUrl = "http://task-server",
        RunnerId = "sign-in-wait-runner",
        RunnerName = "Sign-in wait runner",
        Hostname = "fixture-host",
        BackendName = "fake-task-server",
        GitRemote = origin,
        GitPushRemote = origin,
        WorkDir = Path.Combine(_root, "work"),
        StateDir = Path.Combine(_root, "state"),
        BaseBranch = "main",
        CliType = CliSelection.CodexCli,
        CodexCliBin = CarStubCli.Write(Path.Combine(_root, "stubs"), "exit 1"),
        TtlSeconds = 120,
        HeartbeatSeconds = 1,
        RunTimeoutSeconds = 120,
        HostMaxParallelism = 1,
        // The load of the test host must not close the claim.
        ClaimMaxLoadPerCore = 1000,
        PollSeconds = 1,
        ServerRequestTimeoutSeconds = 5,
        IdleWatchdogMinutes = 5,
    };

    private async Task CreateOriginAsync(string origin, string seed)
    {
        Directory.CreateDirectory(_root);
        await GitAsync(_root, "init", "--bare", origin);
        await GitAsync(_root, "init", "-b", "main", seed);
        await File.WriteAllTextAsync(Path.Combine(seed, "README.md"), "seed\n");
        await GitAsync(seed, "add", "README.md");
        await GitAsync(seed, "-c", "user.name=Runner Test", "-c", "user.email=runner@example.invalid", "commit", "-m", "seed");
        await GitAsync(seed, "push", origin, "main");
        await GitAsync(origin, "symbolic-ref", "HEAD", "refs/heads/main");
    }

    private static async Task GitAsync(string workingDirectory, params string[] arguments)
    {
        var result = await ProcessRunner.RunAsync("git", arguments, workingDirectory, ct: CancellationToken.None);
        Assert.True(result.Success, $"git {string.Join(' ', arguments)} failed: {result.StdErr}");
    }

    public void Dispose()
    {
        for (var index = 0; index < HomeVariables.Length; index++)
            Environment.SetEnvironmentVariable(HomeVariables[index], _homes[index]);
        ResilientDirectory.TryDelete(_root);
    }

    private sealed class WaitingTaskServer(RunnerOptions options) : HttpMessageHandler
    {
        private readonly RunLeaseInfoDto _lease = new("AGT-SIGN-IN-WAIT", options.RunnerId, options.RunnerName,
            options.Hostname, Environment.ProcessId, options.BackendName, "lease-sign-in-wait", 3, DateTime.UnixEpoch,
            NeverExpires, "attempt-sign-in-wait", 1);
        private static readonly DateTime NeverExpires = DateTime.MaxValue.ToUniversalTime().AddYears(-1);
        private int _claims;

        public TaskCompletionSource<RunCapacityWaitDto> Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<RunLeaseReleaseRequest> Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ClaimedAgain { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<RunLeaseHeartbeatRequest> Renewals { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            if (path == $"/api/tasks/{_lease.TaskKey}/files/prompt.md")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Deliver the result.") };
            object response = path switch
            {
                "/api/clients/register" => new ClientRegisterResponse("fixture-client", options.RunnerName, "service"),
                "/api/clients/fixture-client/runner-git-capability" => new { },
                "/api/runner/project-chat/claim" => new RemoteChatWorkClaimResponse(RemoteChatWorkClaimStatuses.Empty),
                "/api/runner/claim" => Claim(),
                "/api/runner/lease/renew" => Renew(JsonSerializer.Deserialize<RunLeaseHeartbeatRequest>(body, Json)!),
                "/api/runner/logs" => new LogIngestResponse(_lease.TaskKey, 0),
                "/api/runner/artifacts/limits" => new ArtifactTransferLimitsResponse(
                    25L * 1024 * 1024, 18L * 1024 * 1024, 100L * 1024 * 1024),
                "/api/runner/lease/release" => Release(JsonSerializer.Deserialize<RunLeaseReleaseRequest>(body, Json)!),
                _ => throw new InvalidOperationException($"Unexpected fake Task Server request: {request.Method} {path}"),
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(response, Json)),
            };
        }

        private RunnerClaimResponse Claim()
        {
            if (Interlocked.Increment(ref _claims) == 1)
                return new RunnerClaimResponse(RunnerClaimStatus.Claimed, _lease.TaskKey, _lease.TaskKey, "Fixture project",
                    _lease, RunSpec: new RunSpecDto(CliType: CliSelection.CodexCli, FollowUp: new FollowUpDeliveryDto(
                        "Continue.", "continue", FollowUpPromptDigest.Compute("Continue."), DateTime.UnixEpoch, "operator", ClaimId: "claim-1")));
            if (Released.Task.IsCompleted) ClaimedAgain.TrySetResult(true);
            return new RunnerClaimResponse(RunnerClaimStatus.Empty);
        }

        private RunLeaseResponse Renew(RunLeaseHeartbeatRequest request)
        {
            Renewals.Enqueue(request);
            if (request.CapacityWait is { } wait) Waiting.TrySetResult(wait);
            return new RunLeaseResponse("Renewed", true, _lease with { ExpiresAt = NeverExpires });
        }

        private RunLeaseResponse Release(RunLeaseReleaseRequest request)
        {
            Released.TrySetResult(request);
            return new RunLeaseResponse("Released", false, _lease);
        }
    }
}
