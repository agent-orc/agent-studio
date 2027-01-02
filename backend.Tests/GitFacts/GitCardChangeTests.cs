using AgentStudio.Git;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>The base of a card's change, from commit parents alone (AGT-5861).</summary>
public sealed class GitCardChangeTests
{
    private readonly GitRepositoryFactCatalog _catalog = new();
    private readonly List<GitFactWork> _misses = [];

    [Fact]
    public void A_linear_chain_starts_at_the_parent_of_its_oldest_commit()
    {
        Add("a1", "d0"); Add("a2", "a1");
        var change = Resolve("a1", "a2")!;
        Assert.True(change.IsNet);
        Assert.Equal((Sha("d0"), Sha("a2")), (change.BaseSha, change.HeadSha));
        Assert.IsType<GitRangeDiffWork>(change.DiffWork(_catalog));
    }

    [Fact]
    public void One_commit_reuses_its_own_diff_object()
    {
        Add("a1", "d0");
        Assert.Equal(new GitCommitDiffWork(Sha("a1")), Resolve("a1")!.DiffWork(_catalog));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Two_joins_start_at_the_develop_commit_of_the_newest_join(bool joinsListed)
    {
        Add("a1", "d0"); Add("b1", "a1", "d1"); Add("a2", "b1"); Add("b2", "a2", "d2"); Add("a3", "b2");
        var change = joinsListed ? Resolve("a1", "b1", "a2", "b2", "a3")! : Resolve("a1", "a2", "a3")!;
        Assert.Equal((Sha("d2"), Sha("a3"), true), (change.BaseSha, change.HeadSha, change.IsNet));
    }

    [Fact]
    public void A_merge_into_develop_is_compared_with_develop()
    {
        Add("a1", "d0"); Add("c1", "d5", "a1");
        Assert.Equal(Sha("d5"), Resolve("a1", "c1")!.BaseSha);
        Assert.Equal(Sha("d5"), Resolve("c1")!.BaseSha);
    }

    [Fact]
    public void A_second_round_from_develop_sums_the_card_commits_without_merges()
    {
        // Round one landed with c1; round two starts from develop after it.
        Add("a1", "d0"); Add("c1", "d1", "a1"); Add("a2", "c1");
        var change = Resolve("a1", "a2")!;
        Assert.False(change.IsNet);
        Assert.Equal([Sha("a1"), Sha("a2")], change.Commits);
        Assert.Null(change.BaseSha);
    }

    [Fact]
    public void An_unknown_commit_is_asked_for_and_not_guessed()
    {
        Add("a2", "d9"); Add("a1", "d0");
        Assert.Null(Resolve("a1", "a2"));
        Assert.Equal([new GitCommitWork(Sha("d9"))], _misses);
    }

    [Fact]
    public void A_repair_landing_counts_only_for_the_delivery_it_was_written_for()
    {
        Add("a1", "d0"); Add("a2", "a1"); Add("e1", "d7");
        var record = new TaskIntegrationRecord
        {
            Id = TaskIntegrationRecord.SupersedingRepairPrefix + "x",
            Classification = IntegrationRecordClasses.IntegratedVerified,
            SourceSha = Sha("a1"), IntegrationSha = Sha("e1"), IntegrationBranch = "develop",
            Evidence = TaskIntegrationRecord.SupersedingRepairEvidence("AGT-2", "Gate build passed."),
        };
        var landed = GitCardChange.Resolve(Card(["a1"], record), [], _catalog, _misses)!;
        Assert.Equal((Sha("d7"), Sha("e1"), "AGT-2"), (landed.BaseSha, landed.HeadSha, landed.Landed!.RepairCardKey));

        var later = GitCardChange.Resolve(Card(["a1", "a2"], record), [], _catalog, _misses)!;
        Assert.Equal((Sha("a2"), null), (later.HeadSha, later.Landed));
    }

    private GitCardChange? Resolve(params string[] chain) => GitCardChange.Resolve(Card(chain), [], _catalog, _misses);

    private static TaskInfo Card(string[] chain, params TaskIntegrationRecord[] records) => new()
    {
        Id = "agt-1",
        Commits = chain.Select(name => new TaskCommitInfo { Sha = Sha(name) }).ToList(),
        IntegrationRecords = [.. records],
    };

    private void Add(string name, params string[] parents)
        => _catalog.AddCommit(new GitCommitFact(Sha(name), Sha(name)[..7], parents.Select(Sha).ToList(), "tree",
            DateTime.UnixEpoch, "Author", name, new Dictionary<string, string>(), []));

    private static string Sha(string name) => name + new string('0', 40 - name.Length);
}
