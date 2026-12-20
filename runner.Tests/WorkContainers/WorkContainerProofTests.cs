using System.Text.Json;
using AgentRunner.WorkContainers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests.WorkContainers;

public sealed class WorkContainerProofTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"wc-proof-{Guid.NewGuid():N}");
    private const string Host = "pilot-test";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Isolated_proof_separates_samples_and_runs_drills_without_publishing_host_verdict(bool baselineSucceeds)
    {
        if (!OperatingSystem.IsLinux()) return;
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "source.git");
        await Git("init", "--bare", source);
        var tree = await Git("--git-dir", source, "mktree");
        var sha = await Git("--git-dir", source, "-c", "user.name=Proof", "-c", "user.email=proof@example.invalid",
            "commit-tree", tree, "-m", "proof");
        await Git("--git-dir", source, "update-ref", "HEAD", sha);
        var options = Options(source, sha);
        var settings = Settings(options);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));

        WorkContainerExecutorTests.FakeRuntime runtime = null!;
        runtime = new()
        {
            ImagePresent = false,
            OnPull = () => runtime.ImagePresent = true,
            OnWait = async (container, token) =>
            {
                if (container.Contains("grant-holder", StringComparison.Ordinal)) await Task.Delay(Timeout.Infinite, token);
                return container.Contains("sha-mismatch", StringComparison.Ordinal) ? 86 : 0;
            },
            OnLogs = container => SampleLog(container, sha, clock.GetUtcNow()),
        };

        var exit = await WorkContainerProof.RunAsync(options with { GateScript = baselineSucceeds ? "sleep 0.05" : "exit 7" }, settings, runtime,
            TextWriter.Null, deadline.Token, clock, readMemory: () => new HostMemory(56L << 30, 62L << 30));

        Assert.True(exit == (baselineSucceeds ? 0 : 1),
            await File.ReadAllTextAsync(Path.Combine(options.ReportDirectory, "proof.md")));
        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(options.ReportDirectory, "proof.json")));
        var root = report.RootElement;
        var samples = root.GetProperty("samples").EnumerateArray().ToArray();
        Assert.Equal(5, samples.Length);
        Assert.Equal(10485760, samples[0].GetProperty("idleMemoryBytes").GetInt64());
        Assert.Equal(10485760, samples[1].GetProperty("idleMemoryBytes").GetInt64());
        Assert.Equal(JsonValueKind.Null, samples[2].GetProperty("idleMemoryBytes").ValueKind);
        Assert.Equal(2, samples[1].GetProperty("gitMs").GetDouble());
        Assert.Equal(5, samples[4].GetProperty("dotnetMs").GetDouble());
        Assert.Equal(-10, root.GetProperty("preparationDelta").GetProperty("warmMinusColdPreparationMs").GetDouble());
        var evidence = root.GetProperty("evidence");
        Assert.True(evidence.GetProperty("imagePullCold").GetBoolean());
        Assert.Equal(3, evidence.GetProperty("overBudgetDeniedBeforeRuntime").GetInt32());
        Assert.Equal(0, evidence.GetProperty("resurrections").GetInt32());
        Assert.Equal(1, evidence.GetProperty("container").GetProperty("warmCacheHitRate").GetDouble());
        Assert.True(root.GetProperty("shaGuard").GetProperty("passed").GetBoolean());
        Assert.Equal(baselineSucceeds, root.GetProperty("verdict").GetProperty("go").GetBoolean());
        Assert.Contains(root.GetProperty("verdict").GetProperty("checks").EnumerateArray(), check =>
            check.GetProperty("name").GetString() == "startup and preparation samples" && check.GetProperty("passed").GetBoolean());
        Assert.Single(runtime.Calls.Where(call => call.StartsWith("pull ", StringComparison.Ordinal)));
        Assert.Empty(runtime.Containers);
        Assert.Empty(runtime.Volumes);
        Assert.False(File.Exists(Path.Combine(options.VerdictDirectory!, WorkContainerCanaryVerdict.FileName)));
    }

    [Fact]
    public async Task Already_local_pin_fails_before_pull_and_retains_report()
    {
        var options = Options(Path.Combine(_root, "source.git"), WorkContainerPolicyTests.Sha);
        var runtime = new WorkContainerExecutorTests.FakeRuntime();

        var exit = await WorkContainerProof.RunAsync(options, Settings(options), runtime, TextWriter.Null, default);

        Assert.Equal(1, exit);
        Assert.Single(runtime.Calls);
        Assert.Contains("already present", await File.ReadAllTextAsync(Path.Combine(options.ReportDirectory, "proof.md")));
        Assert.False(File.Exists(Path.Combine(options.VerdictDirectory!, WorkContainerCanaryVerdict.FileName)));
    }

    [Fact]
    public async Task Empty_entry_runs_without_materializing_or_invoking_project_preparation()
    {
        if (!OperatingSystem.IsLinux()) return;
        Directory.CreateDirectory(_root);
        var attempt = WorkContainerPolicyTests.Attempt() with
        {
            Role = "gate", RepositorySource = "", Command = ["/bin/sh", "-c", "echo ready; exit 7"],
        };
        var settings = WorkContainerPolicyTests.Settings();
        var plan = WorkContainerLaunchPlanner.Plan(attempt, WorkContainerPolicyTests.Digest,
            new WorkContainerLimits(4, 2L << 30, 128), settings);
        Assert.DoesNotContain(plan.Mounts, mount => mount.Type == "bind");
        var result = await ProcessRunner.RunAsync("/bin/sh",
            ["-c", WorkContainerLaunchPlanner.EntryScript, "agent-work", .. attempt.Command], _root,
            environment: WorkContainerLaunchPlanner.CheckoutEnvironment(attempt, "")
                .ToDictionary(pair => pair.Key, pair => (string?)pair.Value));

        Assert.Equal(7, result.ExitCode);
        Assert.Contains("AGENT_PHASE first-command\nready\nAGENT_PHASE exit 7", result.StdOut);
        Assert.DoesNotContain("materialize", result.StdOut);
    }

    private WorkContainerProofOptions Options(string source, string sha)
        => new(Host, WorkContainerPolicyTests.Digest, source, sha, $"{Host}-cold", 2, 1, 4,
            Path.Combine(_root, "report"), "true", false, Path.Combine(_root, "host-verdict"), $"{Host}-warm");

    private static WorkContainerSettings Settings(WorkContainerProofOptions options) => WorkContainerPolicyTests.Settings() with
    {
        ProfileMaxHalfCores = 4,
        StateDirectory = Path.Combine(options.ReportDirectory, "state"),
    };

    private static string SampleLog(string container, string sha, DateTimeOffset now)
    {
        string Line(string value, int ms = 0) => $"{now.AddMilliseconds(ms):O} {value}";
        if (container.Contains("sha-mismatch", StringComparison.Ordinal)) return Line("AGENT_SHA_MISMATCH");
        var measuredAttempt = container.Contains("-proof-", StringComparison.Ordinal);
        var empty = container.Contains("-empty-", StringComparison.Ordinal);
        var warm = container.Contains("project-warm", StringComparison.Ordinal) || container.Contains("proof-002", StringComparison.Ordinal);
        var lines = new List<string>();
        if (empty)
        {
            lines.Add(Line("PILOT memory-current 10485760", 10));
            lines.Add(Line("PILOT cpu-max 200000 100000", 10));
        }
        else
        {
            // The fake runtime does no checkout work. Its measured attempts must
            // have zero materialization time when compared with real git processes.
            // The separate readiness samples retain the synthetic durations.
            var checkoutMs = measuredAttempt ? 25 : 0;
            lines.Add(Line("AGENT_PHASE materialize", checkoutMs));
            lines.Add(Line("AGENT_SHA_VERIFIED " + sha, checkoutMs));
            lines.AddRange(WorkContainerLaunchPlanner.SeedNames.Select(key => Line($"AGENT_CACHE {key} {(warm ? "hit" : "miss")}", checkoutMs)));
            lines.Add(Line("AGENT_ALLOCATED_BYTES checkout 1000", checkoutMs));
        }
        if (container.Contains("-project-", StringComparison.Ordinal))
        {
            lines.Add(Line("AGENT_PHASE prepare", 1));
            lines.Add(Line("AGENT_PHASE prepare-finished", warm ? 11 : 21));
            lines.Add(Line("AGENT_ALLOCATED_BYTES prepared 2000"));
            lines.Add(Line("AGENT_ALLOCATED_BYTES dependency-cache 1000"));
        }
        lines.Add(Line("AGENT_PHASE first-command", 25));
        lines.Add(Line("PILOT git-ns 2000000", measuredAttempt ? 25 : 27));
        lines.Add(Line("PILOT dotnet-ns 5000000", measuredAttempt ? 25 : 32));
        lines.Add(Line("AGENT_PHASE exit 0", measuredAttempt ? 25 : 33));
        return string.Join('\n', lines);
    }

    private async Task<string> Git(params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, _root, stdin: "");
        Assert.True(result.Success, result.StdErr);
        return result.StdOut.Trim();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
