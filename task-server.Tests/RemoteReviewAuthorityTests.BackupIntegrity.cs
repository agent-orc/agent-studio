using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class RemoteReviewAuthorityTests
{
    [Fact]
    public async Task Restore_is_blocked_while_review_attempt_authority_is_active()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var backup = await store.CreateBackupAsync(new BackupRequest("before-review-claim"), "operator", default);
        _ = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        await store.ChangeModeAsync(
            new ChangeModeRequest(TaskServerMode.Maintenance, "restore review authority test"),
            "operator",
            default);

        var conflict = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.RestoreBackupAsync(new RestoreRequest(backup.BackupId), "operator", default));

        Assert.Equal("attempt-authority-unresolved", conflict.Code);
    }

    [Fact]
    public async Task Integrity_digest_includes_review_attempt_and_fence_state()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var beforeClaim = await store.ComputeIntegrityDigestAsync(default);

        _ = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);

        Assert.NotEqual(beforeClaim, await store.ComputeIntegrityDigestAsync(default));
    }
}
