using AgentStudio.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4798: the shared parts of the byte-budgeted API caches. The budgets are
/// configurable, the entry estimate walks the stored value, and the LRU evicts
/// by bytes as well as by count.
/// </summary>
public sealed class ApiCacheBudgetTests
{
    private const long MiB = 1024L * 1024;

    [Fact]
    public void Budgets_default_to_the_card_values_and_read_configuration_in_MiB()
    {
        Assert.Equal(new ApiCacheBudgets(64 * MiB, 64 * MiB, 64 * MiB, 128 * MiB), ApiCacheBudgets.From(null));
        Assert.Equal(320 * MiB, ApiCacheBudgets.Default.TotalBytes);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ApiMemory:CacheBudgets:GitShaRangeMiB"] = "32",
            ["ApiMemory:CacheBudgets:GitHeadKeyedMiB"] = "0",
            ["ApiMemory:CacheBudgets:BoardBodiesMiB"] = "-1",
            ["ApiMemory:CacheBudgets:SearchTaskTextMiB"] = "lots",
        }).Build();

        Assert.Equal(new ApiCacheBudgets(32 * MiB, 0, 64 * MiB, 128 * MiB), ApiCacheBudgets.From(config));
    }

    [Fact]
    public void Entry_size_counts_strings_arrays_and_the_text_inside_records()
    {
        Assert.Equal(22 + 2 * 1000, CacheEntrySize.Of(new string('x', 1000)));
        Assert.Equal(24 + 4096, CacheEntrySize.Of(new byte[4096]));
        Assert.Equal(24 + 4 * 100, CacheEntrySize.Of(new int[100]));

        var commits = Enumerable.Range(0, 10)
            .Select(index => new GitCommitInfo($"{index:x40}", $"{index:x7}", DateTime.UnixEpoch, "Author", "Subject",
                1, 2, 3, new string('b', 10_000) + index))
            .ToList();
        Assert.InRange(CacheEntrySize.Of(commits), 10 * 20_000, 10 * 22_000);

        var map = new Dictionary<string, IReadOnlyList<string>>
        {
            ["a"] = [new string('a', 5_000)],
            ["b"] = [new string('b', 5_000)],
        };
        Assert.InRange(CacheEntrySize.Of(map), 20_000, 22_000);
    }

    [Fact]
    public void Entry_size_counts_a_shared_object_once_and_ends_on_cycles_and_delegates()
    {
        var text = new string('s', 10_000);
        Assert.InRange(CacheEntrySize.Of(Enumerable.Repeat(text, 50).ToList()), 20_000, 23_000);

        var node = new Node { Text = text };
        node.Next = node;
        Assert.InRange(CacheEntrySize.Of(node), 20_000, 20_100);

        var captured = new string('c', 1_000_000);
        Func<int> callback = () => captured.Length;
        Assert.True(CacheEntrySize.Of(new Holder(callback)) < 1_000);
    }

    [Fact]
    public void Lru_holds_its_byte_budget_and_evicts_the_least_recently_read_entry()
    {
        var lru = new ByteBudgetLru<string>("test", "Tests", budgetBytes: 1000, "fixed");
        lru.Set("kept", "k", 300);
        for (var index = 0; index < 10; index++)
        {
            lru.Set($"entry-{index}", "v", 300);
            Assert.True(lru.TryGet("kept", out _));
            Assert.InRange(lru.Bytes, 300, 1000);
        }

        Assert.Equal(3, lru.Count);
        Assert.False(lru.TryGet("entry-0", out _));
        Assert.True(lru.TryGet("entry-9", out _));
        Assert.Equal(new ApiCacheReading("test", "Tests", 3, 900, 1000, "fixed"), lru.Reading());
    }

    [Fact]
    public void Lru_does_not_keep_an_entry_above_its_entry_limit_and_drops_the_old_value()
    {
        var lru = new ByteBudgetLru<string>("test", "Tests", budgetBytes: 1000, "fixed", maxEntryBytes: 400);
        lru.Set("key", "old", 100);

        Assert.False(lru.Set("key", "new", 500));
        Assert.False(lru.TryGet("key", out _));
        Assert.Equal(0, lru.Bytes);
    }

    [Fact]
    public void Lru_count_limit_and_removal_keep_the_byte_total()
    {
        var lru = new ByteBudgetLru<string>("test", "Tests", budgetBytes: 10_000, "fixed", maxEntries: 2);
        lru.Set("a", "a", 10);
        lru.Set("b", "b", 20);
        lru.Set("c", "c", 30);
        Assert.Equal(2, lru.Count);
        Assert.Equal(50, lru.Bytes);

        Assert.Equal(1, lru.RemoveWhere(key => key == "b"));
        Assert.Equal(30, lru.Bytes);
        lru.Clear();
        Assert.Equal(0, lru.Bytes);
    }

    private sealed class Node
    {
        public string? Text { get; init; }
        public Node? Next { get; set; }
    }

    private sealed record Holder(Func<int> Callback);
}
