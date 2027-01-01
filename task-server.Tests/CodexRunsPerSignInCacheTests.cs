using AgentStudio.TaskServer;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

/// <summary>
/// AGT-5789: the standalone Task Server mirrors Studio's codex-runs-per-sign-in policy into this
/// in-memory cache. A process restart must not silently drop back to "no choice" before the
/// backend's next sync push - that gap could hand a poll more runs than the lower, still-stored
/// policy allows. The cache persists every update to disk and reloads it at construction.
/// </summary>
public sealed class CodexRunsPerSignInCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"codex-rps-cache-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void A_fresh_cache_waits_for_sync_before_resetting_the_runner()
    {
        var cache = new CodexRunsPerSignInCache();
        Assert.True(cache.ResolveForHost("any-host").Pending);
        cache.Update(new(null, new Dictionary<string, int>(), 1));
        var reset = cache.ResolveForHost("any-host");
        Assert.False(reset.Pending);
        Assert.Null(reset.Limit);
    }

    [Fact]
    public void An_update_resolves_a_host_override_then_the_global_value()
    {
        var cache = NewCache();
        cache.Update(new(5, new Dictionary<string, int> { ["forge-1"] = 2 }, 1));

        Assert.Equal(2, cache.ResolveForHost("forge-1").Limit);
        Assert.Equal(5, cache.ResolveForHost("other-host").Limit);
    }

    [Fact]
    public void A_restart_keeps_the_last_synchronized_value_instead_of_resetting_to_no_choice()
    {
        var options = NewOptions();
        var before = new CodexRunsPerSignInCache(options);
        before.Update(new(1, new Dictionary<string, int>(), 1));
        Assert.Equal(1, before.ResolveForHost("forge-1").Limit);

        // A fresh process (a restart) constructs a new, empty in-memory cache before the
        // backend's next sync push reaches it - it must still answer the last known policy,
        // not "no choice", which could admit more runs than the actually-stored limit of 1.
        var afterRestart = new CodexRunsPerSignInCache(options);
        Assert.Equal(1, afterRestart.ResolveForHost("forge-1").Limit);
    }

    [Fact]
    public void An_authoritative_reset_to_no_choice_survives_a_restart_too()
    {
        var options = NewOptions();
        var before = new CodexRunsPerSignInCache(options);
        before.Update(new(4, new Dictionary<string, int>(), 1));
        before.Update(new(null, new Dictionary<string, int>(), 2));

        var afterRestart = new CodexRunsPerSignInCache(options);
        Assert.False(afterRestart.ResolveForHost("forge-1").Pending);
        Assert.Null(afterRestart.ResolveForHost("forge-1").Limit);
    }

    [Fact]
    public void A_legacy_snapshot_accepts_version_zero_then_ignores_unversioned_pushes()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "codex-runs-per-sign-in-cache.json"),
            """{"Global":4,"HostOverrides":{"forge-1":2}}""");
        var cache = NewCache();
        Assert.Equal(2, cache.ResolveForHost("FORGE-1").Limit);

        cache.Update(new(null, new Dictionary<string, int>(), 0));
        cache.Update(new(5, new Dictionary<string, int>()));
        var reset = NewCache().ResolveForHost("forge-1");
        Assert.False(reset.Pending);
        Assert.Null(reset.Limit);
    }

    [Fact]
    public void Failed_persistence_keeps_the_last_confirmed_limit_until_retry()
    {
        var cache = NewCache();
        cache.Update(new(2, new Dictionary<string, int>(), 1));
        Directory.Delete(_root, recursive: true);
        File.WriteAllText(_root, "blocked");
        Assert.ThrowsAny<IOException>(() => cache.Update(new(null, new Dictionary<string, int>(), 2)));
        Assert.Equal(2, cache.ResolveForHost("forge-1").Limit);

        File.Delete(_root);
        cache.Update(new(null, new Dictionary<string, int>(), 2));
        var reset = NewCache().ResolveForHost("forge-1");
        Assert.False(reset.Pending);
        Assert.Null(reset.Limit);
    }

    private CodexRunsPerSignInCache NewCache() => new(NewOptions());

    private IOptions<TaskServerOptions> NewOptions() => Options.Create(new TaskServerOptions { DataDirectory = _root });
}
