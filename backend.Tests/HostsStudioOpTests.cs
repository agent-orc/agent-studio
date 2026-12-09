extern alias Runner;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;
using RDaemon = Runner::AgentRunner.RemoteRunnerDaemon;
using ROptions = Runner::AgentRunner.RunnerOptions;
using RTelemetry = AgentStudio.TaskServer.Contracts.RunnerWire.HostTelemetrySample;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4781 acceptance on a running Studio: <c>studio-op hosts</c> lists
/// kori-coding and the runner-01 roles with slots, gate and acceptance, and
/// <c>studio-op host set kori-coding --load-threshold 2</c> closes the gate of
/// the running kori-coding daemon at 4.51 load per core, the 6 December values,
/// without a restart.
/// </summary>
public sealed class HostsStudioOpTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hosts-studio-op-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    public async Task Studio_op_lists_the_hosts_and_moves_the_threshold_of_a_running_daemon()
    {
        Skip.IfNot(NodeAvailable(out var node), "node is not on PATH; skipping the studio-op hosts test.");
        var workspace = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(workspace);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = workspace,
                ["AllowedHosts"] = "*",
                ["ReviewDecisionOrchestrator:Enabled"] = "false",
            }));
        });
        factory.UseKestrel(0);
        factory.StartServer();
        var url = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
            .Addresses.First().Replace("[::]", "127.0.0.1", StringComparison.Ordinal).Replace("localhost", "127.0.0.1", StringComparison.Ordinal);
        var clock = factory.Services.GetRequiredService<TimeProvider>();

        // The runner-01 roles as their daemons register and advertise.
        await AdvertiseAsync(url, clock, "agent-runner-01-coding", "runner-01", Contract.ReviewCapabilities.CodingExecutor,
            Contract.CapabilityProtocol.CodingExecutor, 3, new Contract.ClaimLoadGateDto("closed", 4.51, 2.0, 300, null, 3,
                Contract.ClaimLoadThresholds.Bootstrap));
        await AdvertiseAsync(url, clock, "agent-runner-01-review", "runner-01", Contract.ReviewCapabilities.ReviewExecutor,
            Contract.CapabilityProtocol.ReviewExecutor, 1, new Contract.ClaimLoadGateDto("open", 1.2, 1.5, 0, null, 1,
                Contract.ClaimLoadThresholds.Bootstrap));

        // kori-coding is a real coding daemon at 4.51 load per core with the bootstrap 9.0 of runner-coding.env.
        var options = KoriOptions();
        using var runnerHttp = new HttpClient { BaseAddress = new Uri(url) };
        using var client = new RClient(runnerHttp, options.RunnerId, options: options);
        await client.EnsureCompatibleAsync(CancellationToken.None);
        var logs = new ConcurrentQueue<string>();
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var daemon = new RDaemon(options, client, logs.Enqueue, telemetryProbe: (active, _) => new RTelemetry(
            clock.GetUtcNow().UtcDateTime, 92, 4.51 * 16, 4.4 * 16, 4.0 * 16, 40_000_000_000, 64_000_000_000,
            0, 0, 0, 0, 16, active));
        var run = daemon.RunAsync(stop.Token);
        try
        {
            await WaitAsync(() => logs.Count(line => line.Contains("claim-load-gate threshold=9.00 source=bootstrap", StringComparison.Ordinal)) > 0
                && (factory.Services.GetRequiredService<AgentStudio.Review.V1ReviewExecutorRegistry>().ListCapabilitySnapshots()
                    .Any(snapshot => snapshot.RunnerId == "kori-coding" && snapshot.Telemetry?.ClaimLoadGate is not null)),
                logs, "kori-coding registered and advertised its gate");

            var before = await StudioOpAsync(node!, url, "hosts");
            Assert.True(before.Exit == 0, before.Stderr);
            output.WriteLine("$ studio-op hosts");
            output.WriteLine(before.Stdout);
            Assert.Contains("kori-coding kori-coding coding, admitting", before.Stdout, StringComparison.Ordinal);
            Assert.Contains("open since", before.Stdout, StringComparison.Ordinal);
            Assert.Contains("threshold 9.00 (bootstrap)", before.Stdout, StringComparison.Ordinal);
            Assert.Contains("agent-runner-01-coding agent-runner-01-coding coding", before.Stdout, StringComparison.Ordinal);
            Assert.Contains("4.51 per core, threshold 2.00 (bootstrap)", before.Stdout, StringComparison.Ordinal);
            Assert.Contains("agent-runner-01-review agent-runner-01-review review", before.Stdout, StringComparison.Ordinal);
            Assert.Contains("claude/claude-opus-5-5 ready", before.Stdout, StringComparison.Ordinal);

            var set = await StudioOpAsync(node!, url, "host", "set", "kori-coding", "--load-threshold", "2");
            Assert.True(set.Exit == 0, set.Stdout + set.Stderr);
            output.WriteLine("$ studio-op host set kori-coding --load-threshold 2");
            output.WriteLine(set.Stdout);

            await WaitAsync(() => logs.Any(line => line.Contains(
                "claim-load-gate closed loadPerCore=4.51 threshold=2.00 source=central", StringComparison.Ordinal)),
                logs, "the running daemon closed its gate under the central threshold");
            Assert.False(run.IsCompleted, "the daemon was not restarted");
            output.WriteLine("kori-coding daemon log:");
            foreach (var line in logs.Where(line => line.Contains("claim-load-gate", StringComparison.Ordinal)).Distinct())
                output.WriteLine(line);

            // The closing transition re-advertises at once, so hosts shows the new gate.
            await WaitAsync(() => factory.Services.GetRequiredService<AgentStudio.Review.V1ReviewExecutorRegistry>()
                    .ListCapabilitySnapshots().Single(snapshot => snapshot.RunnerId == "kori-coding")
                    .Telemetry?.ClaimLoadGate is { State: "closed", ThresholdSource: "central" },
                logs, "the closed gate in the heartbeat");
            var after = await StudioOpAsync(node!, url, "hosts");
            output.WriteLine("$ studio-op hosts");
            output.WriteLine(after.Stdout);
            Assert.Contains("4.51 per core, threshold 2.00 (central)", after.Stdout, StringComparison.Ordinal);

            var status = await StudioOpAsync(node!, url, "host", "status", "kori-coding");
            Assert.True(status.Exit == 0, status.Stdout + status.Stderr);
            Assert.Contains("kori-coding (kori-coding): held", status.Stdout, StringComparison.Ordinal);
            Assert.Contains("claim hold host-load-gate since", status.Stdout, StringComparison.Ordinal);

            var capacity = await StudioOpAsync(node!, url, "capacity");
            Assert.True(capacity.Exit == 0, capacity.Stdout + capacity.Stderr);
            Assert.Contains("claim hold kori-coding host-load-gate since", capacity.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            await stop.CancelAsync();
            try { await run.WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (OperationCanceledException) { }
        }
    }

    private static async Task AdvertiseAsync(string url, TimeProvider clock, string name, string hostId,
        string registered, string executor, int activeSlots, Contract.ClaimLoadGateDto gate)
    {
        using var http = new HttpClient { BaseAddress = new Uri(url) };
        (await http.PostAsJsonAsync("/api/clients/register", new { displayName = name, kind = "service" })).EnsureSuccessStatusCode();
        http.DefaultRequestHeaders.Add("X-Client-Id", name);
        var instance = $"{name}:1";
        (await http.PutAsJsonAsync($"/api/v1/runners/{name}", new Contract.RegisterRunnerRequest(name, hostId, instance,
            "1.0.0", Contract.TaskServerProtocol.Current, [registered]))).EnsureSuccessStatusCode();
        var now = clock.GetUtcNow().UtcDateTime;
        var probed = now.AddMinutes(-3);
        (await http.PutAsJsonAsync($"/api/v1/runners/{name}/capabilities", new Contract.CapabilityAdvertisementRequest(
            name, instance, Contract.CapabilityProtocol.CurrentSchemaVersion, now, 180, now.Ticks,
            [
                new(executor, "executor"),
                new("model-acceptance:claude:claude-opus-5-5", "model-acceptance", "ready", Identity: "claude/claude-opus-5-5",
                    CredentialObservedAt: probed),
            ],
            new Contract.HostTelemetrySnapshotDto(now, 80, gate.LoadPerCore * 16, 4, 4, 40_000_000_000, 64_000_000_000,
                0, 0, 0, 0, 16, activeSlots, ClaimLoadGate: gate with { Since = now.AddMinutes(-5) })))).EnsureSuccessStatusCode();
    }

    private ROptions KoriOptions() => new()
    {
        ServerUrl = "http://127.0.0.1",
        RunnerId = "kori-coding",
        RunnerName = "kori-coding",
        Hostname = "kori",
        BackendName = "remote-runner",
        WorkDir = Path.Combine(_root, "work"),
        StateDir = Path.Combine(_root, "state"),
        BaseBranch = "main",
        ClaudeCliBin = "claude",
        TtlSeconds = 120,
        HeartbeatSeconds = 30,
        RunTimeoutSeconds = 120,
        HostMaxParallelism = 8,
        PollSeconds = 1,
        ServerRequestTimeoutSeconds = 10,
        IdleWatchdogMinutes = 3,
        ClaimMaxLoadPerCore = 9.0,
        LoadGateSustainedSeconds = 0,
    };

    private static async Task WaitAsync(Func<bool> condition, ConcurrentQueue<string> logs, string what)
    {
        var waited = Stopwatch.StartNew();
        while (!condition())
        {
            if (waited.Elapsed > TimeSpan.FromSeconds(90))
                throw new Xunit.Sdk.XunitException($"Timed out waiting for {what}. Daemon log:{Environment.NewLine}"
                    + string.Join(Environment.NewLine, logs));
            await Task.Delay(100);
        }
    }

    private async Task<(int Exit, string Stdout, string Stderr)> StudioOpAsync(string node, string url, params string[] arguments)
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        var start = new ProcessStartInfo
        {
            FileName = node,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(Path.Combine(RepositoryRoot.Find(), "tools", "studio-op", "studio-op.mjs"));
        foreach (var argument in arguments.Append("--url").Append(url)) start.ArgumentList.Add(argument);
        // Only what the CLI needs: a home without a token file and the PATH.
        start.Environment.Clear();
        start.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "";
        start.Environment["HOME"] = home;
        start.Environment["USERPROFILE"] = home;
        if (Environment.GetEnvironmentVariable("SystemRoot") is { } systemRoot) start.Environment["SystemRoot"] = systemRoot;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("node did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await stdout, await stderr);
    }

    private static bool NodeAvailable(out string? node)
    {
        var exe = OperatingSystem.IsWindows() ? "node.exe" : "node";
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim(), exe);
            if (File.Exists(candidate))
            {
                node = candidate;
                return true;
            }
        }
        node = null;
        return false;
    }
}
