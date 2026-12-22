using System.Net;
using System.Text;
using System.Text.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5333: a role adapter returns to work without a person after a short
/// Task Server outage at start (D9) or a surviving adapter of a killed host
/// agent (D10). A real release or protocol mismatch still holds the role.
/// </summary>
public sealed class HostAdapterStartupTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"host-adapter-startup-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(HostAdapterExitCodes.CompatibilityHeld, true)]
    [InlineData(HostAdapterExitCodes.TaskServerUnavailable, false)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(130, false)]
    public void Supervisor_holds_only_a_compatibility_refusal_until_a_host_agent_restart(int exitCode, bool held)
        => Assert.Equal(held, HostAdapterExitCodes.HoldsUntilHostRestart(exitCode));

    [Theory]
    [InlineData(426, true)]
    [InlineData(502, false)]
    [InlineData(503, false)]
    [InlineData(404, false)]
    [InlineData(401, false)]
    public void Only_HTTP_426_is_a_compatibility_refusal(int status, bool refusal)
        => Assert.Equal(refusal, HostAdapterExitCodes.IsCompatibilityRefusal(new TaskServerException(status, "answer")));

    [Fact]
    public async Task Server_unreachable_for_a_minute_at_start_is_retried_until_negotiation_succeeds()
    {
        // The real backoff schedule decides how many attempts one minute takes;
        // the test only skips the waiting.
        var simulated = TimeSpan.Zero;
        var server = new CompatibilityServer(() => simulated < TimeSpan.FromMinutes(1) ? Outage.Unreachable : Outage.None);
        using var client = Client(server);
        var logs = new List<string>();

        await HostAdapterStartup.EnsureCompatibleWithRetryAsync(
            client.EnsureCompatibleAsync, pollSeconds: 5, logs.Add, CancellationToken.None,
            attempt =>
            {
                simulated += TaskServerConnectivityMonitor.RetryDelay(5, attempt);
                return TimeSpan.Zero;
            });

        Assert.True(simulated >= TimeSpan.FromMinutes(1));
        Assert.True(server.Calls > 2);
        Assert.Equal("1.2.3", client.ServerVersion);
        Assert.Contains(logs, line => line.Contains("protocol negotiation succeeded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Proxy_503_at_start_is_retried()
    {
        var failures = 3;
        var server = new CompatibilityServer(() => failures-- > 0 ? Outage.BadGateway : Outage.None);
        using var client = Client(server);

        await HostAdapterStartup.EnsureCompatibleWithRetryAsync(
            client.EnsureCompatibleAsync, 1, _ => { }, CancellationToken.None, _ => TimeSpan.Zero);

        Assert.Equal(4, server.Calls);
    }

    [Fact]
    public async Task A_version_mismatch_is_not_retried_and_exits_with_the_held_code()
    {
        var server = new CompatibilityServer(() => Outage.Unsupported);
        using var client = Client(server);

        var refusal = await Assert.ThrowsAsync<TaskServerException>(() =>
            HostAdapterStartup.EnsureCompatibleWithRetryAsync(
                client.EnsureCompatibleAsync, 1, _ => { }, CancellationToken.None, _ => TimeSpan.Zero));

        Assert.Equal(1, server.Calls);
        Assert.True(HostAdapterExitCodes.IsCompatibilityRefusal(refusal));
        Assert.True(HostAdapterExitCodes.HoldsUntilHostRestart(HostAdapterExitCodes.CompatibilityHeld));
    }

    [Fact]
    public async Task A_client_error_is_not_retried()
    {
        var server = new CompatibilityServer(() => Outage.Unauthorized);
        using var client = Client(server);

        var refusal = await Assert.ThrowsAsync<TaskServerException>(() =>
            HostAdapterStartup.EnsureCompatibleWithRetryAsync(
                client.EnsureCompatibleAsync, 1, _ => { }, CancellationToken.None, _ => TimeSpan.Zero));

        Assert.Equal(401, refusal.StatusCode);
        Assert.Equal(1, server.Calls);
        Assert.False(HostAdapterExitCodes.IsCompatibilityRefusal(refusal));
    }

    [Fact]
    public async Task A_replacement_adapter_waits_for_the_leftover_adapter_lock_instead_of_exiting()
    {
        var path = Path.Combine(_root, "state", "host-coding-adapter.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var leftover = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var logs = new List<string>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var acquire = HostAdapterStartup.AcquireAdapterLockAsync(
            path, line => { lock (logs) logs.Add(line); }, timeout.Token, TimeSpan.FromMilliseconds(20));
        await Task.Delay(TimeSpan.FromMilliseconds(300), timeout.Token);
        Assert.False(acquire.IsCompleted, "the replacement must not run beside the leftover adapter");
        lock (logs) Assert.Contains(logs, line => line.Contains("waiting for it to exit", StringComparison.Ordinal));

        await leftover.DisposeAsync();
        await using var held = await acquire.WaitAsync(timeout.Token);

        Assert.True(held.CanWrite);
        lock (logs) Assert.Contains(logs, line => line.Contains("lock acquired after waiting", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Shutdown_while_waiting_for_the_adapter_lock_cancels_the_wait()
    {
        var path = Path.Combine(_root, "state", "host-review-adapter.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var leftover = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var shutdown = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            HostAdapterStartup.AcquireAdapterLockAsync(path, _ => { }, shutdown.Token, TimeSpan.FromMilliseconds(20)));
    }

    private TaskServerClient Client(HttpMessageHandler handler)
    {
        var options = new RunnerOptions
        {
            ServerUrl = "http://task-server",
            RunnerId = "adapter-start",
            RunnerName = "Adapter start",
            Hostname = "fixture-host",
            BackendName = "fake-task-server",
            WorkDir = Path.Combine(_root, "work"),
            StateDir = Path.Combine(_root, "state"),
            BaseBranch = "main",
            Role = "coding",
        };
        var http = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri(options.ServerUrl),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        return new TaskServerClient(http, options.RunnerId, options: options);
    }

    private enum Outage
    {
        None,
        Unreachable,
        BadGateway,
        Unsupported,
        Unauthorized,
    }

    private sealed class CompatibilityServer(Func<Outage> state) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/api/v1/protocol/compatibility", request.RequestUri?.AbsolutePath);
            Interlocked.Increment(ref _calls);
            return state() switch
            {
                Outage.Unreachable => throw new HttpRequestException("Connection refused (task-server:8080)"),
                Outage.BadGateway => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("upstream unavailable"),
                }),
                Outage.Unauthorized => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("{}"),
                }),
                Outage.Unsupported => Task.FromResult(Respond(new ProtocolCompatibilityResponse(false, Range(),
                    "Client protocol 1 is outside the supported range."))),
                _ => Task.FromResult(Respond(new ProtocolCompatibilityResponse(true, Range()))),
            };
        }

        private static ProtocolRangeDto Range() => new(
            TaskServerProtocol.Current, TaskServerProtocol.MinimumSupported, TaskServerProtocol.MaximumSupported,
            "1.2.3", "orchestrator-monolith", ["runner"], ["coding-plane"]);

        private static HttpResponseMessage Respond(object body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json"),
        };
    }

    public void Dispose() => ResilientDirectory.TryDelete(_root);
}
