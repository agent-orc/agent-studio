using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class TaskServerStoreTests
{
    /// <summary>AGT-4784: the runner gets the project's co-author with the claim, like other project settings.</summary>
    [Fact]
    public async Task Claim_carries_the_project_commit_co_author_and_none_after_it_is_cleared()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var settings = await store.SetCommitCoAuthorAsync(project.ProjectId,
            new SetCommitCoAuthorRequest(" Robin Owner ", "4242+robin@users.noreply.github.com"), "owner", default);
        var expected = new CommitCoAuthor("Robin Owner", "4242+robin@users.noreply.github.com");
        Assert.Equal(expected, settings.CommitCoAuthor);

        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);

        Assert.Equal("claimed", claim.Status);
        Assert.Equal(expected, claim.CommitCoAuthor);
        var cleared = await store.SetCommitCoAuthorAsync(project.ProjectId, new SetCommitCoAuthorRequest("", " "),
            "owner", default);
        Assert.Null(cleared.CommitCoAuthor);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SetCommitCoAuthorAsync(project.ProjectId,
            new SetCommitCoAuthorRequest("Robin", null), "owner", default));
    }
}
