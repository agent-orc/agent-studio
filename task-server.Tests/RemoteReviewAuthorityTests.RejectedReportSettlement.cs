using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace TaskServer.Tests;

/// <summary>
/// AGT-5336 (AGT-5324): a report the server refused for good left the attempt
/// leased, and after the lease time the same attempt was claimed and the whole
/// review ran again. The runner now settles it with a short ReviewInfra report
/// that carries no evidence, and the server keeps its class.
/// </summary>
public sealed partial class RemoteReviewAuthorityTests
{
    [Theory]
    [InlineData("ReportRejected")]
    [InlineData("ReportDeliveryExhausted")]
    public async Task A_settled_rejected_report_frees_the_lease_and_is_not_claimed_again(string classification)
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var first = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        Assert.Equal("claimed", first.Status);
        var passing = PassingReport(first);
        var settlement = passing with
        {
            IdempotencyKey = $"review-report-settlement:{first.Attempt!.AttemptId}:{first.Lease!.Fence}",
            Outcome = "ReviewInfra",
            FailureClassification = classification,
            Summary = "The server refused the review report for good (status=422, code=invalid-report): bad verdict.",
            Workspace = passing.Workspace with { TreeHash = "unknown" },
            Commands = [],
            Artifacts = [],
            Verdicts = [],
        };

        var report = await store.ReportReviewAsync(first.Attempt.AttemptId, settlement, "review-a", default);

        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal(classification, report.FailureClassification);
        Assert.True(report.RetryScheduled);
        Assert.Equal("4-auto-review", (await TaskAsync(store, subject.TaskId)).State);
        Assert.Equal("reported", (await store.GetReviewAttemptAsync(first.Attempt.AttemptId, default))!.Status);

        clock.Advance(TimeSpan.FromHours(1));
        var next = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        Assert.Equal("claimed", next.Status);
        Assert.NotEqual(first.Attempt.AttemptId, next.Attempt!.AttemptId);
        Assert.Equal(first.Attempt.AttemptNumber + 1, next.Attempt.AttemptNumber);
        Assert.Equal("reported", (await store.GetReviewAttemptAsync(first.Attempt.AttemptId, default))!.Status);
    }
}
