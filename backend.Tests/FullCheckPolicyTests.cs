using AgentStudio.Integration;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5490: which after-merge runs are a green full check, and whether one contains a delivery.</summary>
// clock-independent: the run times are record data; the policies never read the clock.
public sealed class FullCheckPolicyTests
{
    private static readonly DateTimeOffset Finished = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
    private static readonly string Delivery = new('a', 40), Other = new('b', 40), Replacement = new('c', 40), Tree = new('d', 40);

    [Theory]
    [InlineData("green", 0, true)]
    [InlineData("green", null, true)] // recorded before suite selection
    [InlineData("green", 1, false)]
    [InlineData("red", 0, false)]
    [InlineData("inconclusive", 0, false)]
    [InlineData("running", 0, false)]
    public void Only_a_green_run_that_left_out_no_suite_is_a_full_check(string status, int? omitted, bool full)
    {
        var run = Run("run-1", status, status == "running" ? null : Finished, omitted);
        TaskFullCheck[] expected = full ? [new("run-1", Tree, Finished)] : [];
        Assert.Equal(expected, PostMergeGreenRunPolicy.FullChecks([run]));
    }

    [Fact]
    public void Green_run_without_an_end_is_no_check()
        => Assert.Empty(PostMergeGreenRunPolicy.FullChecks([Run("run-1", "green", null, 0)]));

    [Fact]
    public void Green_run_whose_host_environment_was_not_proven_is_no_check()
        => Assert.Empty(PostMergeGreenRunPolicy.FullChecks([Run("run-1", "green", Finished, 0) with { HostEnvelopeUnavailable = true }]));

    [Fact]
    public void Newest_full_check_comes_first_and_a_partial_run_still_counts_as_green()
    {
        PostMergeRunRecord[] runs = [Run("old", "green", Finished, 0), Run("partial", "green", Finished.AddHours(1), 1),
            Run("red", "red", Finished.AddHours(2), 0), Run("new", "green", Finished.AddHours(3), 0)];
        Assert.Equal(["new", "partial", "old"], PostMergeGreenRunPolicy.GreenRuns(runs).Select(run => run.Id));
        Assert.Equal(["new", "old"], PostMergeGreenRunPolicy.FullChecks(runs).Select(check => check.RunId));
    }

    [Fact]
    public void Tree_contains_the_delivery_itself_or_its_published_result()
    {
        Assert.True(Contains(new(), Delivery));
        Assert.False(Contains(new()));
        Assert.True(Contains(new() { PublishedResultShas = [Other] }, Other));
        Assert.False(Contains(new() { PublishedResultShas = [Other] }));
    }

    [Fact]
    public void Tree_contains_the_delivery_when_it_has_every_current_commit()
    {
        var merged = new TaskRepositoryCommitMembership { Sha = Other, OnIntegrationBranch = true, IntegrationRule = "merged" };
        var replaced = new TaskRepositoryCommitMembership { Sha = new('e', 40), SupersededBySha = Replacement, IntegrationRule = "merged" };
        var ignored = new TaskRepositoryCommitMembership { Sha = new('f', 40), IntegrationRule = CommitIntegrationRules.Superseded };

        Assert.True(Contains(With(merged, replaced, ignored), Other, Replacement));
        Assert.False(Contains(With(merged, replaced), Other));
        Assert.False(Contains(With(merged with { OnIntegrationBranch = false }), Other));
        Assert.False(Contains(With(merged with { Sha = "not-a-sha" }), "not-a-sha"));
        // Commits that no longer count prove nothing on their own.
        Assert.False(Contains(With(ignored), ignored.Sha));
    }

    [Fact]
    public void Short_delivery_sha_is_completed_only_by_one_matching_commit()
    {
        var first = new TaskRepositoryCommitMembership { Sha = Delivery };
        var twin = new TaskRepositoryCommitMembership { Sha = new string('a', 39) + "b" };
        Assert.Equal(Delivery, DeliveryContainmentPolicy.FullDeliverySha(With(first), "aaaaaaa"));
        Assert.Equal("aaaaaaa", DeliveryContainmentPolicy.FullDeliverySha(With(first, twin), "aaaaaaa"));
        Assert.Equal("bbbbbbb", DeliveryContainmentPolicy.FullDeliverySha(With(first), "bbbbbbb"));
        Assert.Equal("aaaaaa", DeliveryContainmentPolicy.FullDeliverySha(With(first), "aaaaaa"));
        Assert.Null(DeliveryContainmentPolicy.FullDeliverySha(With(first), null));
    }

    private static bool Contains(TaskIntegrationStatus status, params string[] ancestors)
        => DeliveryContainmentPolicy.TreeContainsDelivery(status, Delivery, (sha, tree) => tree == Tree && ancestors.Contains(sha), Tree);

    private static TaskIntegrationStatus With(params TaskRepositoryCommitMembership[] commits)
        => new() { Repositories = [new() { Commits = [.. commits] }] };

    private static PostMergeRunRecord Run(string id, string status, DateTimeOffset? finished, int? omitted)
        => new(id, "Alpha", "nightly", Tree, null, null, null, 1, ["full suite"],
            finished is null ? [] : [new("full suite", status == "green" ? 0 : 1, false)], status, Finished.AddMinutes(-5), finished)
        {
            SuiteSelection = omitted is { } count ? new(["backend"], count == 0 ? [] : ["frontend"], ["fixture"]) : null,
        };
}
