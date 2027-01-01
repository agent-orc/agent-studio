using AgentStudio.CliHosting;
using CodingAgentRunner;
using CodingAgentRunner.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TaskCleanContextStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "task-clean-context-store-tests",
        Guid.NewGuid().ToString("N"));

    private string StoreRoot => Path.Combine(_root, "store");

    [Fact]
    public void ResolveRoot_UsesUserProfileOnWindowsAndXdgStateOnLinux()
    {
        Assert.Equal(
            "C:\\Users\\runner\\.atp\\clean-context",
            TaskCleanContextStore.ResolveRoot(
                CleanContextHostPlatform.Windows,
                "C:\\Users\\runner",
                rootOverride: null,
                xdgStateHome: null));
        Assert.Equal(
            "/srv/runner-state/agent-studio/clean-context",
            TaskCleanContextStore.ResolveRoot(
                CleanContextHostPlatform.Unix,
                "/home/runner",
                rootOverride: null,
                xdgStateHome: "/srv/runner-state"));
        Assert.Equal(
            "/home/runner/.local/state/agent-studio/clean-context",
            TaskCleanContextStore.ResolveRoot(
                CleanContextHostPlatform.Unix,
                "/home/runner",
                rootOverride: null,
                xdgStateHome: null));
    }

    [Fact]
    public void Acquire_ReusesOneTaskHomeAndKeepsDifferentTasksIsolated()
    {
        var userHome = NewUserHome();
        Write(Path.Combine(userHome, ".codex", "auth.json"), "old-auth");
        Write(Path.Combine(userHome, ".codex", "config.toml"), "base-config");

        using var first = TaskCleanContextStore.Acquire("codex", "project::task-a", userHome, StoreRoot);
        Write(Path.Combine(first.HomePath, "sessions", "rollout.jsonl"), "session");
        first.Dispose();

        using var reopened = TaskCleanContextStore.Acquire("codex", "project::task-a", userHome, StoreRoot);
        using var other = TaskCleanContextStore.Acquire("codex", "project::task-b", userHome, StoreRoot);

        Assert.True(reopened.Reused);
        Assert.Equal(first.HomePath, reopened.HomePath);
        Assert.True(File.Exists(Path.Combine(reopened.HomePath, "sessions", "rollout.jsonl")));
        Assert.NotEqual(reopened.HomePath, other.HomePath);
        Assert.False(File.Exists(Path.Combine(other.HomePath, "sessions", "rollout.jsonl")));
    }

    [Fact]
    public void Acquire_RequiresTheMatchingMarkerBeforeAdoptingExistingState()
    {
        var userHome = NewUserHome();
        var home = TaskCleanContextStore.ResolveTaskHome(StoreRoot, "codex", "project::task-a");
        Directory.CreateDirectory(home);
        Write(Path.Combine(home, "sessions", "foreign.jsonl"), "foreign");

        var error = Assert.Throws<InvalidDataException>(() =>
            TaskCleanContextStore.Acquire("codex", "project::task-a", userHome, StoreRoot));

        Assert.Contains("refusing to adopt", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(home, "sessions", "foreign.jsonl")));
    }

    [Fact]
    public void CredentialIsSharedButBaseConfigRemainsAnIsolatedSnapshot()
    {
        var userHome = NewUserHome();
        var sourceAuth = Path.Combine(userHome, ".codex", "auth.json");
        var sourceConfig = Path.Combine(userHome, ".codex", "config.toml");
        Write(sourceAuth, "old-auth");
        Write(sourceConfig, "base-config");

        using var lease = TaskCleanContextStore.Acquire("codex", "project::task", userHome, StoreRoot);
        File.WriteAllText(Path.Combine(lease.HomePath, "auth.json"), "refreshed-auth");
        File.WriteAllText(Path.Combine(lease.HomePath, "config.toml"), "task-config");

        Assert.Equal("refreshed-auth", File.ReadAllText(sourceAuth));
        Assert.Equal("base-config", File.ReadAllText(sourceConfig));
    }

    [Fact]
    public void Reacquire_links_a_credential_that_appeared_after_the_home_was_created()
    {
        var userHome = NewUserHome();
        var created = new DateTimeOffset(2026, 10, 15, 9, 0, 0, TimeSpan.Zero);
        Write(Path.Combine(userHome, ".codex", "config.toml"), "base-config");

        using (var first = TaskCleanContextStore.Acquire(
            "codex", "provider-auth-probe", userHome, StoreRoot, nowUtc: created))
        {
            Assert.False(File.Exists(Path.Combine(first.HomePath, "auth.json")));
            Assert.DoesNotContain(first.SeededFiles, seed => seed.SharedCredential);
        }

        var sourceAuth = Path.Combine(userHome, ".codex", "auth.json");
        Write(sourceAuth, "first-login");
        Write(Path.Combine(userHome, ".codex", "config.toml"), "changed-base-config");

        using var reused = TaskCleanContextStore.Acquire(
            "codex", "provider-auth-probe", userHome, StoreRoot, nowUtc: created.AddDays(2));

        Assert.True(reused.Reused);
        var credential = Assert.Single(reused.SeededFiles, seed => seed.SharedCredential);
        Assert.NotEqual(CleanContextSeedMethod.Existing, credential.Method);
        Assert.Equal("first-login", File.ReadAllText(Path.Combine(reused.HomePath, "auth.json")));
        Assert.Equal("base-config", File.ReadAllText(Path.Combine(reused.HomePath, "config.toml")));

        File.WriteAllText(Path.Combine(reused.HomePath, "auth.json"), "refreshed-in-probe");
        Assert.Equal("refreshed-in-probe", File.ReadAllText(sourceAuth));
    }

    [Fact]
    public void Reacquire_replaces_a_dangling_credential_link_and_keeps_a_live_one()
    {
        var userHome = NewUserHome();
        var now = new DateTimeOffset(2026, 10, 17, 9, 0, 0, TimeSpan.Zero);
        var sourceAuth = Path.Combine(userHome, ".claude", ".credentials.json");
        Write(sourceAuth, "claude-login");

        string home;
        using (var first = TaskCleanContextStore.Acquire(
            "claude", "provider-auth-probe", userHome, StoreRoot, nowUtc: now))
        {
            home = first.HomePath;
        }

        var destination = Path.Combine(home, ".credentials.json");
        File.Delete(destination);
        File.CreateSymbolicLink(destination, Path.Combine(_root, "removed", ".credentials.json"));
        Assert.False(new FileInfo(destination).ResolveLinkTarget(returnFinalTarget: true)!.Exists);

        using (var repaired = TaskCleanContextStore.Acquire(
            "claude", "provider-auth-probe", userHome, StoreRoot, nowUtc: now.AddMinutes(5)))
        {
            Assert.Equal("claude-login", File.ReadAllText(destination));
            Assert.Contains(repaired.SeededFiles,
                seed => seed.SharedCredential && seed.Method != CleanContextSeedMethod.Existing);
        }

        using var stable = TaskCleanContextStore.Acquire(
            "claude", "provider-auth-probe", userHome, StoreRoot, nowUtc: now.AddMinutes(10));

        var credential = Assert.Single(stable.SeededFiles, seed => seed.SharedCredential);
        Assert.Equal(CleanContextSeedMethod.Existing, credential.Method);
        Assert.Equal("claude-login", File.ReadAllText(destination));
    }

    [Fact]
    public void Car_review_lease_releases_its_seed_link_before_the_agent_starts()
    {
        var source = Path.Combine(NewUserHome(), ".codex");
        var auth = Path.Combine(source, "auth.json");
        Write(auth, "{}");
        var runner = new CliRunner(new CliOptions { CodexPath = "fixture" });
        using var review = runner.Get("codex").AcquireCleanContext(source);
        var link = Path.Combine(review.TempHome, "auth.json");
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(0, Stat(-100, auth, 0, 4, out var seeded));
            Assert.Equal(2u, seeded.Links);
        }
        TaskCleanContextStore.BindCodexCredential(source, review.TempHome);
        Assert.Equal(auth, new FileInfo(link).LinkTarget);
        AssertSingleLink(auth);
    }

    [Fact]
    public void Codex_replaces_a_legacy_hard_link_and_shares_an_atomic_refresh_through_any_home()
    {
        var userHome = NewUserHome();
        var canonical = Path.Combine(userHome, ".codex", "auth.json");
        Write(canonical, "initial");
        using var first = TaskCleanContextStore.Acquire("codex", "first", userHome, StoreRoot);
        var old = Path.Combine(first.HomePath, "auth.json");
        File.Delete(old);
        TaskCleanContextStore.CreateHardLink(canonical, old);
        using var reopened = TaskCleanContextStore.Acquire("codex", "first", userHome, StoreRoot);
        using var second = TaskCleanContextStore.Acquire("codex", "second", userHome, StoreRoot);
        using var probe = TaskCleanContextStore.Acquire("codex", "probe", userHome, StoreRoot);
        foreach (var lease in new[] { reopened, second, probe })
            Assert.Equal(canonical, new FileInfo(Path.Combine(lease.HomePath, "auth.json")).LinkTarget);
        AssertSingleLink(canonical);
        var target = File.ResolveLinkTarget(old, true)!.FullName;
        Write(target + ".next", "renewed");
        File.Move(target + ".next", target, overwrite: true);
        Assert.Equal("renewed", File.ReadAllText(canonical));
        Assert.Equal("renewed", File.ReadAllText(Path.Combine(second.HomePath, "auth.json")));
    }

    private static void AssertSingleLink(string path)
    {
        if (!OperatingSystem.IsLinux()) return;
        // Linux statx with AT_FDCWD and STATX_NLINK reports the source inode's link count.
        Assert.Equal(0, Stat(-100, path, 0, 4, out var metadata));
        Assert.Equal(1u, metadata.Links);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 256)]
    private struct StatMetadata
    {
        [System.Runtime.InteropServices.FieldOffset(16)] public uint Links;
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "statx")]
    private static extern int Stat(int directory, string path, int flags, uint mask, out StatMetadata result);

    [Fact]
    public void Codex_link_failure_names_the_link_and_keeps_the_credential_intact()
    {
        var userHome = NewUserHome();
        var canonical = Path.Combine(userHome, ".codex", "auth.json");
        Write(canonical, "fixture");
        using var lease = TaskCleanContextStore.Acquire("codex", "blocked", userHome, StoreRoot);
        var destination = Path.Combine(lease.HomePath, "auth.json");
        File.Delete(destination);
        Directory.CreateDirectory(destination);
        var error = Assert.Throws<IOException>(() =>
            TaskCleanContextStore.Acquire("codex", "blocked", userHome, StoreRoot));
        Assert.Contains("auth.json symbolic link", error.Message);
        Assert.Equal("fixture", File.ReadAllText(canonical));
    }

    [Fact]
    public void Atomic_native_refresh_reaches_all_open_homes_before_drained_rebind()
    {
        var userHome = NewUserHome();
        var canonical = Path.Combine(userHome, ".codex", "auth.json");
        Write(canonical, "old-auth");
        var homes = new List<string>();
        for (var index = 0; index < 3; index++)
        {
            using var lease = TaskCleanContextStore.Acquire("codex", $"task-{index}", userHome, StoreRoot);
            homes.Add(lease.HomePath);
        }
        var replacement = canonical + ".next";
        Write(replacement, "new-auth");
        File.Move(replacement, canonical, overwrite: true);
        Assert.All(homes, home => Assert.Equal("new-auth", File.ReadAllText(Path.Combine(home, "auth.json"))));

        Assert.Throws<InvalidOperationException>(() => TaskCleanContextStore.RebindProviderCredential(
            "codex", userHome, StoreRoot, () => false));
        var result = TaskCleanContextStore.RebindProviderCredential(
            "codex", userHome, StoreRoot, () => true);
        Assert.Equal(3, result);
        Assert.All(homes, home => Assert.Equal("new-auth", File.ReadAllText(Path.Combine(home, "auth.json"))));
    }

    [Fact]
    public void Rename_during_rebind_requires_retry_before_reporting_convergence()
    {
        var userHome = NewUserHome();
        var canonical = Path.Combine(userHome, ".codex", "auth.json");
        Write(canonical, "first-generation");
        var homes = new List<string>();
        for (var index = 0; index < 4; index++)
        {
            using var lease = TaskCleanContextStore.Acquire("codex", $"race-{index}", userHome, StoreRoot);
            homes.Add(lease.HomePath);
        }

        var checks = 0;
        Assert.Throws<InvalidOperationException>(() => TaskCleanContextStore.RebindProviderCredential(
            "codex", userHome, StoreRoot, () =>
            {
                if (++checks == 3)
                {
                    var replacement = canonical + ".next";
                    Write(replacement, "second-generation");
                    File.Move(replacement, canonical, overwrite: true);
                }
                return true;
            }));

        Assert.Equal(4, TaskCleanContextStore.RebindProviderCredential(
            "codex", userHome, StoreRoot, () => true));
        Assert.All(homes, home => Assert.Equal("second-generation",
            File.ReadAllText(Path.Combine(home, "auth.json"))));
    }

    [Fact]
    public void Cleanup_DeletesOnlyExpiredHomesAndStaleIncompleteDirectories()
    {
        var userHome = NewUserHome();
        var baseline = new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero);
        using var expired = TaskCleanContextStore.Acquire(
            "codex",
            "project::expired",
            userHome,
            StoreRoot,
            baseline,
            TimeSpan.FromDays(30));
        using var current = TaskCleanContextStore.Acquire(
            "codex",
            "project::current",
            userHome,
            StoreRoot,
            baseline.AddDays(8),
            TimeSpan.FromDays(30));
        var incomplete = Path.Combine(StoreRoot, "codex", new string('f', 64));
        Directory.CreateDirectory(incomplete);
        Directory.SetLastWriteTimeUtc(incomplete, baseline.UtcDateTime);

        var result = TaskCleanContextStore.Cleanup(
            StoreRoot,
            baseline.AddDays(8),
            TimeSpan.FromDays(7));

        Assert.Equal(3, result.Scanned);
        Assert.Equal(2, result.Deleted);
        Assert.Empty(result.FailedPaths);
        Assert.False(Directory.Exists(expired.HomePath));
        Assert.False(Directory.Exists(incomplete));
        Assert.True(Directory.Exists(current.HomePath));
    }

    private string NewUserHome()
    {
        var path = Path.Combine(_root, "users", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* test cleanup is best-effort */ }
    }
}
