using AgentStudio.Tasks;
using Xunit;

namespace AgentStudio.Tests;

public sealed class BoardReadConcurrencyGateTests
{
    [Fact]
    public void Visibility_digest_distinguishes_same_count_boards_and_ignores_order()
    {
        var first = new[] { new TaskInfo { TaskKey = "project-a::one" },
            new TaskInfo { TaskKey = "project-a::two" } };
        var other = new[] { first[0], new TaskInfo { TaskKey = "project-b::two" } };
        Assert.NotEqual(BoardReadSignatureSource.VisibleSetDigest(first),
            BoardReadSignatureSource.VisibleSetDigest(other));
        Assert.Equal(BoardReadSignatureSource.VisibleSetDigest(first),
            BoardReadSignatureSource.VisibleSetDigest(first.Reverse().ToArray()));
    }

    [Fact]
    public async Task Concurrent_readers_share_one_serialized_body()
    {
        var cache = new BoardReadConcurrencyGate();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builds = 0;
        byte[] Build()
        {
            Interlocked.Increment(ref builds);
            started.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return [1, 2, 3];
        }

        var first = cache.GetOrBuildAsync("generation-1", "tasks/grouped", Build, CancellationToken.None);
        await started.Task;
        var second = cache.GetOrBuildAsync("generation-1", "tasks/grouped", Build, CancellationToken.None);
        release.TrySetResult();
        var results = await Task.WhenAll(first, second);

        Assert.Equal(1, builds);
        Assert.Same(results[0], results[1]);
    }

    [Fact]
    public async Task Changed_generation_builds_new_body()
    {
        var cache = new BoardReadConcurrencyGate();
        var builds = 0;
        byte[] Build() => [(byte)Interlocked.Increment(ref builds)];

        Assert.Same(await cache.GetOrBuildAsync("generation-1", "tasks/grouped", Build, CancellationToken.None),
            await cache.GetOrBuildAsync("generation-1", "tasks/grouped", Build, CancellationToken.None));
        Assert.NotSame(await cache.GetOrBuildAsync("generation-1", "tasks/grouped", Build, CancellationToken.None),
            await cache.GetOrBuildAsync("generation-2", "tasks/grouped", Build, CancellationToken.None));
        Assert.Equal(2, builds);
    }

    [Fact]
    public async Task Failed_build_does_not_poison_waiting_readers()
    {
        var cache = new BoardReadConcurrencyGate();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cache.GetOrBuildAsync("generation-1", "tasks/grouped", () => throw new InvalidOperationException(), CancellationToken.None));
        Assert.Equal([1], (await cache.GetOrBuildAsync("generation-1", "tasks/grouped", () => new byte[] { 1 }, CancellationToken.None)).Bytes);
    }

    [Fact]
    public async Task Canceled_waiter_does_not_cancel_the_shared_build()
    {
        var cache = new BoardReadConcurrencyGate();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builds = 0;
        byte[] Build()
        {
            Interlocked.Increment(ref builds);
            started.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return [1];
        }
        using var canceled = new CancellationTokenSource();
        var first = cache.GetOrBuildAsync("generation-1", "tasks/grouped", Build, CancellationToken.None);
        await started.Task;
        var waiter = cache.GetOrBuildAsync("generation-1", "tasks/grouped", Build, canceled.Token);
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        release.TrySetResult();
        Assert.Equal([1], (await first).Bytes);
        Assert.Equal(1, builds);
    }

    [Fact]
    public async Task A_rebuilt_body_with_the_same_bytes_keeps_its_tag()
    {
        // An index rescan that found nothing moves the signature; the rebuilt
        // body is byte-identical, so the client's copy must still validate.
        var cache = new BoardReadConcurrencyGate();
        var before = await cache.GetOrBuildAsync("generation-1", "tasks/grouped", () => [1, 2, 3], CancellationToken.None);
        var after = await cache.GetOrBuildAsync("generation-2", "tasks/grouped", () => [1, 2, 3], CancellationToken.None);
        var changed = await cache.GetOrBuildAsync("generation-3", "tasks/grouped", () => [1, 2, 4], CancellationToken.None);

        Assert.NotSame(before, after);
        Assert.Equal(before.ETag, after.ETag);
        Assert.NotEqual(before.ETag, changed.ETag);
    }

    [Fact]
    public async Task Variants_with_identical_bytes_never_share_a_tag()
    {
        var cache = new BoardReadConcurrencyGate();
        var standard = await cache.GetOrBuildAsync("a", "tasks/grouped?fixtures=False", () => [1], CancellationToken.None);
        var fixtures = await cache.GetOrBuildAsync("b", "tasks/grouped?fixtures=True", () => [1], CancellationToken.None);
        Assert.NotEqual(standard.ETag, fixtures.ETag);
        Assert.StartsWith("\"", standard.ETag, StringComparison.Ordinal);
    }
    // ---- AGT-4798: byte budget ----------------------------------------------

    private const long MiB = 1024L * 1024;

    [Fact]
    public void Default_budget_is_64_MiB()
        => Assert.Equal(64 * MiB, new BoardReadConcurrencyGate().BudgetBytes);

    [Fact]
    public async Task Built_bodies_hold_the_byte_budget_with_large_bodies()
    {
        var cache = new BoardReadConcurrencyGate(budgetBytes: 4 * MiB);
        for (var generation = 0; generation < 10; generation++)
            await cache.GetOrBuildAsync($"generation-{generation}", "tasks/grouped",
                () => new byte[MiB], CancellationToken.None);

        Assert.InRange(cache.CachedBytes, MiB, 4 * MiB);
        Assert.Equal(3, cache.CachedBodies);
        var builds = cache.Builds;
        await cache.GetOrBuildAsync("generation-9", "tasks/grouped", () => new byte[MiB], CancellationToken.None);
        Assert.Equal(builds, cache.Builds);
        await cache.GetOrBuildAsync("generation-0", "tasks/grouped", () => new byte[MiB], CancellationToken.None);
        Assert.Equal(builds + 1, cache.Builds);
        Assert.InRange(cache.CachedBytes, MiB, 4 * MiB);
    }

    [Fact]
    public async Task The_body_read_most_recently_survives_newer_builds()
    {
        var cache = new BoardReadConcurrencyGate(budgetBytes: 4 * MiB);
        var currentBuilds = 0;
        byte[] Current()
        {
            Interlocked.Increment(ref currentBuilds);
            return new byte[MiB];
        }

        var first = await cache.GetOrBuildAsync("current", "tasks/grouped", Current, CancellationToken.None);
        for (var generation = 0; generation < 10; generation++)
        {
            await cache.GetOrBuildAsync($"generation-{generation}", "tasks/grouped",
                () => new byte[MiB], CancellationToken.None);
            Assert.Same(first, await cache.GetOrBuildAsync("current", "tasks/grouped", Current, CancellationToken.None));
        }

        Assert.Equal(1, currentBuilds);
        Assert.InRange(cache.CachedBytes, MiB, 4 * MiB);
    }

    [Fact]
    public async Task A_body_larger_than_the_budget_is_served_but_not_kept()
    {
        var cache = new BoardReadConcurrencyGate(budgetBytes: MiB);
        var body = await cache.GetOrBuildAsync("generation-1", "tasks/grouped",
            () => new byte[2 * MiB], CancellationToken.None);
        var again = await cache.GetOrBuildAsync("generation-1", "tasks/grouped",
            () => new byte[2 * MiB], CancellationToken.None);

        Assert.Equal(2 * MiB, body.Bytes.Length);
        Assert.NotSame(body, again);
        Assert.Equal(2, cache.Builds);
        Assert.Equal(0, cache.CachedBytes);
    }

    [Fact]
    public async Task A_body_whose_waiters_all_canceled_is_charged_and_can_be_evicted()
    {
        var cache = new BoardReadConcurrencyGate(budgetBytes: 4 * MiB);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] Build()
        {
            started.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return new byte[MiB];
        }
        using (var canceled = new CancellationTokenSource())
        {
            var waiter = cache.GetOrBuildAsync("orphan", "tasks/grouped", Build, canceled.Token);
            await started.Task;
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        }
        release.TrySetResult();

        Assert.True(SpinWait.SpinUntil(() => cache.CachedBodies == 1, TimeSpan.FromSeconds(10)),
            "the finished body was never charged against the budget");
        Assert.InRange(cache.CachedBytes, MiB, 2 * MiB);

        for (var generation = 0; generation < 10; generation++)
            await cache.GetOrBuildAsync($"generation-{generation}", "tasks/grouped",
                () => new byte[MiB], CancellationToken.None);
        Assert.InRange(cache.CachedBytes, MiB, 4 * MiB);
        Assert.Equal(3, cache.CachedBodies);
        var builds = cache.Builds;
        await cache.GetOrBuildAsync("orphan", "tasks/grouped", () => new byte[MiB], CancellationToken.None);
        Assert.Equal(builds + 1, cache.Builds);
    }

    [Fact]
    public async Task Small_bodies_stay_bounded_by_count()
    {
        var cache = new BoardReadConcurrencyGate();
        for (var generation = 0; generation < 40; generation++)
            await cache.GetOrBuildAsync($"generation-{generation}", "tasks/grouped", () => [1], CancellationToken.None);

        Assert.Equal(BoardReadConcurrencyGate.MaxBodies, cache.CachedBodies);
        var reading = Assert.Single(cache.CacheReadings());
        Assert.Equal("board-bodies", reading.Name);
        Assert.Equal(BoardReadConcurrencyGate.MaxBodies, reading.Entries);
        Assert.Equal(cache.CachedBytes, reading.EstimatedBytes);
    }
}
