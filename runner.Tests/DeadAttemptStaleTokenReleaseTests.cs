using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5306: the lease endpoint answers <c>StaleToken</c> for a stale fence, an
/// authority epoch mismatch, or a superseded (operator-revoked) attempt. On
/// 21.12.2026 kori-coding exited at startup more than 30 times because the
/// release of the revoked AGT-5227 run never counted as settled.
/// </summary>
public sealed class DeadAttemptStaleTokenReleaseTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly DateTime AcquiredAt = new(2026, 12, 21, 1, 41, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"dead-attempt-stale-token-{Guid.NewGuid():N}");

    [Theory]
    [InlineData("Released", true)]
    [InlineData("NotHeld", true)]
    [InlineData("Expired", true)]
    [InlineData("NotFound", true)]
    [InlineData("AlreadyReleased", true)]
    [InlineData("Superseded", true)]
    [InlineData("StaleFence", true)]
    [InlineData("StaleToken", true)]
    [InlineData("Invalid", false)]
    [InlineData("InvalidState", false)]
    [InlineData(null, false)]
    public void Release_outcome_settles_only_when_the_runner_holds_nothing(string? outcome, bool settled)
        => Assert.Equal(settled, RemoteTaskRunner.IsSettledRelease(outcome));

    [Theory]
    [InlineData("StaleToken", true)]
    [InlineData("Superseded", true)]
    [InlineData("StaleFence", true)]
    [InlineData("AuthorityEpochMismatch", true)]
    [InlineData("SubjectMismatch", true)]
    [InlineData("InvalidState", false)]
    [InlineData("ProxyOriginTimeout", false)]
    [InlineData(null, false)]
    public void Finalization_refusal_is_displaced_only_for_a_moved_authority(string? code, bool displaced)
        => Assert.Equal(displaced, RemoteTaskRunner.IsDisplacedCompletion(code));

    [Fact]
    public async Task Startup_purges_a_dead_attempt_whose_release_answers_StaleToken_and_the_daemon_continues()
    {
        var options = Options();
        var lease = Lease(options);
        new RunnerStateStore(options.StateDir).Create(
            lease.TaskKey, lease, Path.Combine(options.WorkDir, "missing-worktree"));
        var server = new StartupServer(lease, ReleaseAnswer.StaleToken);
        var logs = new ConcurrentQueue<string>();
        using var client = Client(server, options);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = Daemon(options, client, logs).RunAsync(stop.Token);

        // The daemon only polls for claims after startup reconciliation succeeded.
        await server.ClaimPolled.Task.WaitAsync(stop.Token);
        Assert.False(run.IsFaulted, run.Exception?.ToString());

        await stop.CancelAsync();
        try { await run.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        Assert.Contains(logs, line => line.StartsWith("authenticated daemon ", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("coding-slot-reconciliation scope=startup", StringComparison.Ordinal)
                                      && line.Contains($"attempt={lease.AttemptId}", StringComparison.Ordinal)
                                      && line.Contains("outcome=purged", StringComparison.Ordinal));
        Assert.Equal(1, server.Releases);
        Assert.Empty(new RunnerStateStore(options.StateDir).LoadAll());
    }

    [Fact]
    public async Task Startup_release_transport_failure_retains_the_dead_attempt_and_fails_closed()
    {
        var options = Options();
        var lease = Lease(options);
        new RunnerStateStore(options.StateDir).Create(
            lease.TaskKey, lease, Path.Combine(options.WorkDir, "missing-worktree"));
        var server = new StartupServer(lease, ReleaseAnswer.TransportFailure);
        var logs = new ConcurrentQueue<string>();
        using var client = Client(server, options);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Daemon(options, client, logs).RunAsync(stop.Token));

        Assert.Contains("could not be released", failure.Message);
        Assert.Contains("fail-closed", failure.Message);
        Assert.Contains(logs, line => line.Contains("outcome=retained reason=release-failed", StringComparison.Ordinal));
        Assert.Equal(3, server.Releases);
        Assert.False(server.ClaimPolled.Task.IsCompleted);
        Assert.Equal(lease.AttemptId, Assert.Single(new RunnerStateStore(options.StateDir).LoadAll()).AttemptId);
    }

    private RunnerOptions Options() => new()
    {
        ServerUrl = "http://task-server",
        RunnerId = "stale-token-runner",
        RunnerName = "Stale token runner",
        Hostname = "fixture-host",
        BackendName = "fake-task-server",
        GitRemote = Path.Combine(_root, "unused-origin.git"),
        GitPushRemote = Path.Combine(_root, "unused-origin.git"),
        WorkDir = Path.Combine(_root, "work"),
        StateDir = Path.Combine(_root, "state"),
        BaseBranch = "main",
        ClaudeCliBin = "claude-not-started",
        TtlSeconds = 120,
        HeartbeatSeconds = 30,
        RunTimeoutSeconds = 10,
        HostMaxParallelism = 1,
        PollSeconds = 1,
        ServerRequestTimeoutSeconds = 2,
        IdleWatchdogMinutes = 1,
    };

    private static RunLeaseInfoDto Lease(RunnerOptions options) => new(
        "AGT-5227",
        options.RunnerId,
        options.RunnerName,
        options.Hostname,
        Environment.ProcessId,
        options.BackendName,
        "lease-revoked",
        4,
        AcquiredAt,
        AcquiredAt.AddMinutes(2),
        "run_19c4efea9ff347649ef34a7d15a0d452",
        2);

    // The persisted lease stays inside its deadline for the whole test, so the
    // startup authority-deadline watch never races the release under test.
    private static RemoteRunnerDaemon Daemon(
        RunnerOptions options, TaskServerClient client, ConcurrentQueue<string> logs)
        => new(options, client, logs.Enqueue) { AuthorityClock = new FakeTimeProvider(AcquiredAt) };

    private static TaskServerClient Client(HttpMessageHandler handler, RunnerOptions options)
    {
        var http = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri(options.ServerUrl),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        return new TaskServerClient(http, options.RunnerId, options: options);
    }

    private enum ReleaseAnswer
    {
        StaleToken,
        TransportFailure,
    }

    private sealed class StartupServer(RunLeaseInfoDto lease, ReleaseAnswer release) : HttpMessageHandler
    {
        private int _releases;

        public int Releases => Volatile.Read(ref _releases);

        public TaskCompletionSource ClaimPolled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path == "/api/runner/lease/release")
            {
                Interlocked.Increment(ref _releases);
                if (release == ReleaseAnswer.TransportFailure)
                    throw new HttpRequestException("Connection refused (task-server:8080)");
                // The shape RunLeaseService answers for a superseded or revoked attempt.
                return Task.FromResult(Respond(new RunLeaseResponse(
                    "StaleToken", false, null, "The operator revoked this run.")));
            }
            if (path == "/api/runner/claim")
                ClaimPolled.TrySetResult();
            object response = path switch
            {
                "/api/clients/register" => new ClientRegisterResponse(
                    "stale-token-client",
                    "Stale token runner",
                    "service"),
                "/api/clients/stale-token-client/runner-git-capability" => new { },
                "/api/runner/project-chat/claim" => new RemoteChatWorkClaimResponse(
                    RemoteChatWorkClaimStatuses.Empty),
                "/api/runner/claim" => new RunnerClaimResponse(RunnerClaimStatus.Empty),
                "/api/runner/lease/renew" => new RunLeaseResponse("Renewed", true, lease),
                _ => throw new InvalidOperationException(
                    $"Unexpected fake Task Server request: {request.Method} {path}"),
            };
            return Task.FromResult(Respond(response));
        }

        private static HttpResponseMessage Respond(object response)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(response, Json),
                    Encoding.UTF8,
                    "application/json"),
            };
    }

    public void Dispose() => ResilientDirectory.TryDelete(_root);
}
