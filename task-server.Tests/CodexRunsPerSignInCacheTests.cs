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
    public void A_fresh_cache_with_no_storage_has_no_choice()
    {
        var cache = new CodexRunsPerSignInCache();
        Assert.Null(cache.ResolveForHost("any-host"));
    }

    [Fact]
    public void An_update_resolves_a_host_override_then_the_global_value()
    {
        var cache = NewCache();
        cache.Update(5, new Dictionary<string, int> { ["forge-1"] = 2 });

        Assert.Equal(2, cache.ResolveForHost("forge-1"));
        Assert.Equal(5, cache.ResolveForHost("other-host"));
    }

    [Fact]
    public void A_restart_keeps_the_last_synchronized_value_instead_of_resetting_to_no_choice()
    {
        var options = NewOptions();
        var before = new CodexRunsPerSignInCache(options);
        before.Update(1, new Dictionary<string, int>());
        Assert.Equal(1, before.ResolveForHost("forge-1"));

        // A fresh process (a restart) constructs a new, empty in-memory cache before the
        // backend's next sync push reaches it - it must still answer the last known policy,
        // not "no choice", which could admit more runs than the actually-stored limit of 1.
        var afterRestart = new CodexRunsPerSignInCache(options);
        Assert.Equal(1, afterRestart.ResolveForHost("forge-1"));
    }

    [Fact]
    public void An_authoritative_reset_to_no_choice_survives_a_restart_too()
    {
        var options = NewOptions();
        var before = new CodexRunsPerSignInCache(options);
        before.Update(4, new Dictionary<string, int>());
        before.Update(null, new Dictionary<string, int>());

        var afterRestart = new CodexRunsPerSignInCache(options);
        Assert.Null(afterRestart.ResolveForHost("forge-1"));
    }

    private CodexRunsPerSignInCache NewCache() => new(NewOptions());

    private IOptions<TaskServerOptions> NewOptions() => Options.Create(new TaskServerOptions { DataDirectory = _root });
}
