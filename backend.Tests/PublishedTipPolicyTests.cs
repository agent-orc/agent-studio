using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5691: which published tip an acceptance under the claim gate may use.</summary>
public sealed class PublishedTipPolicyTests
{
    [Fact]
    public void An_acceptance_without_a_preparation_asks_the_remote()
        => Assert.Equal(PublishedTipSource.Remote, PublishedTipPolicy.Decide(null, "develop"));

    [Theory]
    [InlineData("develop", true, nameof(PublishedTipSource.LastFetch))]
    [InlineData("develop", false, nameof(PublishedTipSource.Unavailable))]
    [InlineData("release", true, nameof(PublishedTipSource.Remote))]
    [InlineData("release", false, nameof(PublishedTipSource.Remote))]
    [InlineData("Develop", true, nameof(PublishedTipSource.Remote))]
    public void A_preparation_counts_only_for_its_own_branch(string fetchedBranch, bool fetched, string expected)
        => Assert.Equal(expected, PublishedTipPolicy.Decide(new PreparedPublication(fetchedBranch, fetched), "develop").ToString());
}
