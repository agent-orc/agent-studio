using AgentStudio.Deploy;
using AgentStudio.Gates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class GateReleaseCheckRunnerTests
{
    [Theory]
    [InlineData("checks.example", "gate.example", "checks.example")]
    [InlineData(null, "gate.example", "gate.example")]
    [InlineData("checks.example", null, "checks.example")]
    public async Task Checks_use_the_selected_host(string? checkHost, string? gateHost, string expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ReleaseChecks:SshHost"] = checkHost,
            ["RemoteGate:SshHost"] = gateHost,
            ["RemoteGate:WorkerPath"] = gateHost is null ? null : "/opt/gate/worker.dll",
        }).Build();
        var calls = 0;
        var runner = new GateReleaseCheckRunner(configuration, (file, args, _, budget, _, output) =>
        {
            Assert.Equal("ssh", file);
            Assert.Equal(expected, args[^2]);
            var shell = args[^1];
            if (++calls == 1)
            {
                Assert.Equal(TimeSpan.FromSeconds(20), budget);
                Assert.Contains("command -v flock", shell);
                Assert.Contains("command -v timeout", shell);
                Assert.Contains("command -v docker", shell);
                Assert.DoesNotContain("flock -n", shell);
            }
            else
            {
                Assert.True(shell.IndexOf("flock -n 9", StringComparison.Ordinal) <
                    shell.IndexOf("timeout --signal=KILL 20s docker info", StringComparison.Ordinal));
                Assert.True(shell.IndexOf("docker info", StringComparison.Ordinal) <
                    shell.IndexOf("docker run", StringComparison.Ordinal));
                Assert.True(budget > TimeSpan.FromSeconds(20));
                output!("{}");
            }
            return Task.FromResult(0);
        });
        Assert.Equal("{}", (await runner.LoadAsync("app.example", new(1, 1, 1), default)).Trim());
        Assert.Equal(2, calls);
        if (gateHost is not null)
        {
            var gateCalls = 0;
            var clock = new FakeTimeProvider();
            var transport = new RemoteGateTransport(configuration, NullLogger<RemoteGateTransport>.Instance,
                clock, Path.GetTempPath(), _ => { }, runProcess: (_, args, _, _, _, _) =>
                {
                    gateCalls++;
                    Assert.Equal(gateHost, args[^2]);
                    return Task.CompletedTask;
                }, runRegistry: RemoteGateRunRegistry.Disabled(clock));
            await transport.Ssh(RemoteGateOptions.Read(configuration), Path.GetTempPath(), "true",
                TimeSpan.FromSeconds(20), default);
            Assert.Equal(1, gateCalls);
        }
    }

    [Fact]
    public async Task Queued_check_gets_a_fresh_docker_probe_budget_after_the_lock()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ReleaseChecks:SshHost"] = "checks.example" }).Build();
        var firstContainer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tools = 0;
        var containers = 0;
        var runner = new GateReleaseCheckRunner(configuration, async (_, args, _, budget, ct, output) =>
        {
            if (args[^1].Contains("command -v", StringComparison.Ordinal))
            {
                tools++;
                Assert.Equal(TimeSpan.FromSeconds(20), budget);
                return 0;
            }
            if (++containers == 1)
            {
                firstContainer.SetResult();
                await releaseFirst.Task.WaitAsync(ct);
            }
            Assert.Contains("flock -n 9\n", args[^1]);
            Assert.Contains("timeout --signal=KILL 20s docker info", args[^1]);
            Assert.Equal(TimeSpan.FromSeconds(360), budget);
            output!("{}");
            return 0;
        });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = runner.LoadAsync("app.example", new(1, 1, 1), cancellation.Token);
        await firstContainer.Task.WaitAsync(cancellation.Token);
        var second = runner.LoadAsync("app.example", new(1, 1, 1), cancellation.Token);
        Assert.Equal(2, tools);
        Assert.Equal(1, containers);
        Assert.False(second.IsCompleted);
        releaseFirst.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(2, containers);
    }

    [Theory]
    [InlineData(255, 0, ReleaseCheckHostException.Unreachable)]
    [InlineData(70, 0, ReleaseCheckHostException.ToolMissing)]
    [InlineData(0, 71, ReleaseCheckHostException.DockerUnavailable)]
    [InlineData(0, 255, ReleaseCheckHostException.Unreachable)]
    public async Task Probe_failures_are_safe_and_distinct(int toolsExit, int checkExit, string message)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ReleaseChecks:SshHost"] = "checks.example" }).Build();
        var calls = 0;
        var runner = new GateReleaseCheckRunner(configuration, (_, _, _, _, _, output) =>
        {
            output?.Invoke("private remote output");
            return Task.FromResult(++calls == 1 ? toolsExit : checkExit);
        });
        var error = await Assert.ThrowsAsync<ReleaseCheckHostException>(() =>
            runner.LoadAsync("app.example", new(1, 1, 1), default));
        Assert.Equal(message, error.Message);
        Assert.Equal(toolsExit == 0 ? 2 : 1, calls);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("-option")]
    [InlineData("host;command")]
    public async Task Invalid_check_host_is_refused_before_ssh(string host)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ReleaseChecks:SshHost"] = host }).Build();
        var runner = new GateReleaseCheckRunner(configuration, (_, _, _, _, _, _) =>
            throw new InvalidOperationException("SSH must not run."));
        await Assert.ThrowsAsync<ReleaseCheckHostException>(() =>
            runner.LoadAsync("app.example", new(1, 1, 1), default));
    }
}
