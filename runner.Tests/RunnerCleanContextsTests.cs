using System.Diagnostics;
using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;
using Xunit;
using Xunit.Abstractions;

namespace AgentRunner.Tests;

public sealed class RunnerCleanContextsTests(ITestOutputHelper output) : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 3, 10, 0, TimeSpan.Zero);
    private readonly string _fixture = Path.Combine(Path.GetTempPath(), "clean-context-sweep-" + Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(_fixture, "clean-context");
    private string User => Path.Combine(_fixture, "user");

    [Fact]
    public async Task Managed_Claude_homes_never_fork_the_native_credential_and_remove_old_copies()
    {
        var source = Path.Combine(User, ".claude", ".credentials.json");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "{}");
        using var old = TaskCleanContextStore.Acquire("claude", "old-run", User, Root);
        using var oldManaged = TaskCleanContextStore.Acquire("claude", "old-run", User, Root, runnerManaged: true);
        var homes = await Task.WhenAll(new[] { "first-run", "second-run" }.Select(key => Task.Run(() =>
        {
            using var lease = TaskCleanContextStore.Acquire("claude", key, User, Root, runnerManaged: true);
            return lease.HomePath;
        })));
        foreach (var home in homes.Append(oldManaged.HomePath))
        {
            var credential = new FileInfo(Path.Combine(home, ".credentials.json"));
            Assert.False(credential.Exists);
            Assert.Null(credential.LinkTarget);
        }
        Assert.Equal("{}", File.ReadAllText(source));
    }

    private TaskCleanContextLease Seed(string key, string provider, int bytes, DateTimeOffset used, bool runnerManaged = false)
    {
        var lease = TaskCleanContextStore.Acquire(provider, key, User, Root, used,
            retention: TimeSpan.FromDays(100), runnerManaged: runnerManaged);
        File.WriteAllBytes(Path.Combine(lease.HomePath, "fixture-rollout"), new byte[bytes]);
        return lease;
    }

    [Fact]
    public void Sweep_expires_after_ninety_idle_days_keeps_active_work_and_reports_usage()
    {
        if (!OperatingSystem.IsLinux()) return;
        var account = Path.Combine(User, ".codex", "auth.json");
        Directory.CreateDirectory(Path.GetDirectoryName(account)!);
        var placeholder = Guid.NewGuid().ToByteArray();
        File.WriteAllBytes(account, placeholder);
        var active = new RunnerStateStore(Path.Combine(_fixture, "state"));
        var lease = new RunLeaseInfoDto("AGT-3", "runner", "runner", "host", 0, "test", "lease", 1,
            Now.UtcDateTime, Now.UtcDateTime.AddMinutes(5));
        active.Create("AGT-3", lease, Path.Combine(_fixture, "worktree"));
        using var recent = Seed("AGT-1", "codex", 1024, Now.AddDays(-2));
        using var withinWindow = Seed("AGT-2", "claude", 2048, Now.AddDays(-89));
        using var running = Seed("AGT-3", "codex", 4096, Now.AddDays(-91));
        using var expired = Seed("AGT-4", "claude", 8192, Now.AddDays(-91));
        using var open = Seed("AGT-5", "codex", 16384, Now.AddDays(-90));
        Assert.Contains(recent.SeededFiles, seeded => seeded.Method == CleanContextSeedMethod.SymbolicLink);

        var sweeper = new RunnerCleanContexts(Root, active.LoadAll, _ => { });
        var before = TaskCleanContextStore.Inventory(Root);
        var beforeBytes = before.Sum(home => RunnerPreparationCopies.Measure(new DirectoryInfo(home.Path)));
        Assert.Equal(5, before.Count);

        sweeper.Sweep(Now, default);

        Assert.True(Directory.Exists(recent.HomePath));
        Assert.True(Directory.Exists(withinWindow.HomePath));
        Assert.False(Directory.Exists(expired.HomePath));
        Assert.True(Directory.Exists(running.HomePath));
        Assert.True(Directory.Exists(open.HomePath));
        Assert.True(File.ReadAllBytes(account).SequenceEqual(placeholder), "The fixture account file must survive unchanged.");
        var after = Assert.IsType<CleanContextUsage>(sweeper.Usage);
        Assert.Equal(4, after.Count);
        Assert.True(after.Bytes < beforeBytes);
        output.WriteLine($"Clean contexts before: {before.Count} homes, {beforeBytes} bytes. After: {after.Count} homes, {after.Bytes} bytes.");

        var sampler = new HostTelemetrySampler(probe: FixedHostFilesystemProbe.Healthy, cleanContextUsage: () => after);
        var disk = Assert.Single(sampler.SampleNow(1).Filesystems!, disk => disk.Purpose == "clean-context");
        Assert.Equal(after.Bytes, disk.OwnedBytes!["clean-context (4 homes)"]);
    }

    [Theory]
    [InlineData("codex", "CODEX_HOME")]
    [InlineData("claude", "CLAUDE_CONFIG_DIR")]
    public async Task Process_environment_protects_an_expired_context_until_exit(string provider, string variable)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var expired = Seed("AGT-1", provider, 16, Now.AddDays(-91));
        var start = new ProcessStartInfo("/bin/sleep", "120") { UseShellExecute = false };
        start.Environment[variable] = expired.HomePath;
        using var child = Process.Start(start)!;
        var sweeper = new RunnerCleanContexts(Root, () => [], _ => { });

        try
        {
            sweeper.Sweep(Now, default);
            Assert.True(Directory.Exists(expired.HomePath));
        }
        finally
        {
            child.Kill();
            await child.WaitForExitAsync();
        }
        sweeper.Sweep(Now, default);
        Assert.False(Directory.Exists(expired.HomePath));
    }

    [Fact]
    public void Launch_reservation_protects_a_context_before_the_provider_starts()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var pending = Seed("AGT-1", "codex", 16, Now.AddDays(-91), runnerManaged: true);
        var sweeper = new RunnerCleanContexts(Root, () => [], _ => { });
        sweeper.Sweep(Now, default);
        Assert.True(Directory.Exists(pending.HomePath));
    }

    [Fact]
    public void Finished_auth_probe_releases_the_stripe_for_an_expired_task_home()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string provider = "codex";
        var probes = new ProviderAuthProbeContexts(
            cli => TaskCleanContextStore.Acquire(cli, ProviderAuthProbe.CleanContextIdentity, User, Root,
                nowUtc: Now.AddDays(-91), runnerManaged: true), _ => { });
        var sweeper = new RunnerCleanContexts(Root, () => [], _ => { });
        using var probe = probes.Acquire(provider);
        Assert.NotNull(probe);
        var stripe = Path.GetFileName(probe.HomePath)[..2];
        var key = Enumerable.Range(1, 4096).Select(index => $"probe-stripe-task-{index}").First(task =>
            Path.GetFileName(TaskCleanContextStore.ResolveTaskHome(Root, provider, task))
                .StartsWith(stripe, StringComparison.Ordinal));
        using var expired = Seed(key, provider, 16, Now.AddDays(-91));
        using var overlappingProbe = probes.Acquire(provider);
        Assert.NotNull(overlappingProbe);
        probe.Dispose();
        sweeper.Sweep(Now, default);
        Assert.True(Directory.Exists(expired.HomePath));

        overlappingProbe.Dispose();
        sweeper.Sweep(Now, default);
        Assert.False(Directory.Exists(expired.HomePath));
        Assert.True(Directory.Exists(probe.HomePath));
    }

    [Fact]
    public void Sweep_skips_linked_roots_and_homes_and_unlinks_nested_links()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var expired = Seed("AGT-1", "codex", 16, Now.AddDays(-91));
        var outside = Directory.CreateDirectory(Path.Combine(_fixture, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep"), "untouched");
        Directory.CreateSymbolicLink(Path.Combine(Root, "claude"), outside);
        Directory.CreateSymbolicLink(TaskCleanContextStore.ResolveTaskHome(Root, "codex", "AGT-2"), outside);
        Directory.CreateSymbolicLink(Path.Combine(expired.HomePath, "outside"), outside);
        var linkedRoot = Path.Combine(_fixture, "linked-root");
        Directory.CreateSymbolicLink(linkedRoot, Root);
        RunnerCleanContexts Sweep(string root) => new(root, () => [], _ => { });

        Sweep(linkedRoot).Sweep(Now, default);
        Assert.True(Directory.Exists(expired.HomePath));
        Sweep(Root).Sweep(Now, default);
        Assert.False(Directory.Exists(expired.HomePath));
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(outside, "keep")));
    }

    private TaskCleanContextLease SeedCodexWithCatalog(string key, string sessionId, bool runnerManaged = false)
    {
        var account = Path.Combine(User, ".codex", "auth.json");
        Directory.CreateDirectory(Path.GetDirectoryName(account)!);
        if (!File.Exists(account)) File.WriteAllText(account, "account");
        File.WriteAllText(Path.Combine(User, ".codex", "config.toml"), "model = \"fixture\"");
        var lease = Seed(key, "codex", 16, Now, runnerManaged);
        foreach (var file in new[]
        {
            Path.Combine("sessions", "2026", "12", "22", $"rollout-2026-12-22T08-47-16-{sessionId}.jsonl"),
            Path.Combine("cache", "remote_plugin_catalog", "catalog.json"),
            Path.Combine("cache", "codex_apps_tools", "tools.json"),
            Path.Combine("plugins", "cache", "openai-curated-remote", "plugin.json"),
        })
        {
            var path = Path.Combine(lease.HomePath, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[1024]);
        }
        return lease;
    }

    [Fact]
    public void Prune_removes_the_codex_catalog_and_keeps_session_sign_in_and_configuration()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string session = "01a29cee-f4dc-7501-9f99-5c555b439261";
        using var seeded = SeedCodexWithCatalog("AGT-1", session);
        var home = seeded.HomePath;
        // Leftover of a pass that stopped between rename and delete.
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(
            Path.Combine(home, "plugins.pruning-0123")).FullName, "plugin.json"), "{}");
        using var claudeLease = Seed("AGT-2", "claude", 16, Now);
        var claude = claudeLease.HomePath;
        Directory.CreateDirectory(Path.Combine(claude, "cache"));
        var logs = new List<string>();

        new RunnerCleanContexts(Root, () => [], logs.Add).PruneRegenerable(RunnerCleanContexts.PruneBudget, default);

        Assert.Equal([TaskCleanContextStore.MarkerFileName, "auth.json", "config.toml", "fixture-rollout", "sessions"],
            Directory.EnumerateFileSystemEntries(home).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal));
        Assert.Equal("account", File.ReadAllText(Path.Combine(home, "auth.json")));
        Assert.True(MechanicalSessionContinuation.SessionExists(home, session));
        Assert.True(Directory.Exists(Path.Combine(claude, "cache")));
        Assert.Contains(logs, line => line.StartsWith("clean-context-pruned homes=1 ", StringComparison.Ordinal));

        // The continued session reopens the same home with its rollout.
        using var continued = TaskCleanContextStore.Acquire("codex", "AGT-1", User, Root, runnerManaged: true);
        Assert.True(continued.Reused);
        Assert.Equal(home, continued.HomePath);
        Assert.True(MechanicalSessionContinuation.SessionExists(continued.HomePath, session));
    }

    [Fact]
    public void Prune_leaves_a_context_in_use_untouched()
    {
        if (!OperatingSystem.IsLinux()) return;
        var running = SeedCodexWithCatalog("AGT-1", "session-running", runnerManaged: true);
        using var reserved = SeedCodexWithCatalog("AGT-2", "session-reserved");
        using var linkedLease = SeedCodexWithCatalog("AGT-3", "session-linked");
        var linked = linkedLease.HomePath;
        var outside = Directory.CreateDirectory(Path.Combine(_fixture, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep"), "untouched");
        Directory.Delete(Path.Combine(linked, "cache"), recursive: true);
        Directory.CreateSymbolicLink(Path.Combine(linked, "cache"), outside);
        var state = new RunnerStateStore(Path.Combine(_fixture, "state"));
        state.Create("AGT-2", new RunLeaseInfoDto("AGT-2", "runner", "runner", "host", 0, "test", "lease", 1,
            Now.UtcDateTime, Now.UtcDateTime.AddMinutes(5)), Path.Combine(_fixture, "worktree"));
        var sweeper = new RunnerCleanContexts(Root, state.LoadAll, _ => { });

        sweeper.PruneRegenerable(RunnerCleanContexts.PruneBudget, default);

        Assert.True(Directory.Exists(Path.Combine(running.HomePath, "cache", "remote_plugin_catalog")));
        Assert.True(Directory.Exists(Path.Combine(reserved.HomePath, "cache", "remote_plugin_catalog")));
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(outside, "keep")));
        Assert.True(Directory.Exists(Path.Combine(linked, "cache")));
        Assert.False(Directory.Exists(Path.Combine(linked, "plugins")));

        running.Dispose();
        sweeper.PruneRegenerable(RunnerCleanContexts.PruneBudget, default);
        Assert.False(Directory.Exists(Path.Combine(running.HomePath, "cache")));
        Assert.False(Directory.Exists(Path.Combine(running.HomePath, "plugins")));
        Assert.True(MechanicalSessionContinuation.SessionExists(running.HomePath, "session-running"));
    }

    [Fact]
    public void Prune_stops_between_homes_when_its_time_is_up()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var seeded = SeedCodexWithCatalog("AGT-1", "session");
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();

        new RunnerCleanContexts(Root, () => [], _ => { }).PruneRegenerable(RunnerCleanContexts.PruneBudget, stopped.Token);

        Assert.True(Directory.Exists(Path.Combine(seeded.HomePath, "cache")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_fixture)) Directory.Delete(_fixture, recursive: true);
    }
}
