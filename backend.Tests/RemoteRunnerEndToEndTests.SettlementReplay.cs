extern alias Runner;

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;

namespace AgentStudio.Tests;

public sealed partial class RemoteRunnerEndToEndTests
{
    [Fact]
    public async Task Large_bounded_review_report_replays_with_the_same_key_but_rejects_changed_payload()
    {
        const string reviewer = "bounded-report-reviewer";
        const string instance = "bounded-report-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Bounded report replay", "Build and verify.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewer, instance, 120), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);

        var bytes = new byte[1024 * 1024];
        Array.Fill(bytes, (byte)'x');
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var report = PassingV1ReviewReport(claim, "bounded-report-replay") with
        {
            Artifacts = [new Contract.ReviewArtifactEvidenceDto(
                "stdout", "text/plain", digest, bytes.Length, Convert.ToBase64String(bytes))],
        };
        var first = await ReportReviewUntilSettledAsync(http, claim.Attempt!.AttemptId, report, CancellationToken.None);
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var journal = RemoteReviewSettlementJournal.Read(task.FolderPath, claim.Attempt.AttemptId);
        Assert.Equal(RemoteReviewSettlementReadStatus.Ready, journal.Status);
        Assert.Null(Assert.Single(journal.Entry!.Report.Artifacts).ContentBase64);
        Assert.InRange(new FileInfo(RemoteReviewSettlementJournal.PathFor(task.FolderPath, claim.Attempt.AttemptId)).Length,
            1, RemoteReviewSettlementJournal.MaximumFileBytes);

        var replay = await ReportReviewUntilSettledAsync(http, claim.Attempt.AttemptId, report, CancellationToken.None);
        Assert.Equal(first.ReportId, replay.ReportId);
        Assert.Equal(Contract.ReviewEvidenceProjectionStatus.Duplicate, replay.EvidenceProjection);

        using var conflict = await http.PostAsJsonAsync($"/api/v1/reviews/attempts/{claim.Attempt.AttemptId}/report",
            report with { Summary = "A different report under the same key." });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("idempotency-conflict", (await conflict.Content.ReadFromJsonAsync<Contract.ApiError>())!.Code);
    }

    [Fact]
    public async Task Settled_pass_review_records_its_change_size_and_a_replay_keeps_it()
    {
        // AGT-4660: the runner sends changed paths only when an aspect blocks,
        // so the server measures the delivery size on every settled review.
        const string reviewer = "change-size-reviewer";
        const string instance = "change-size-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Change size on pass", "Build and verify.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewer, instance, 120), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        var report = PassingV1ReviewReport(claim, "change-size-pass");

        await client.ReportReviewAsync(claim.Attempt!.AttemptId, report, CancellationToken.None);
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var settled = RemoteReviewSettlementJournal.Read(task.FolderPath, claim.Attempt.AttemptId).Entry!;

        Assert.Equal("Pass", settled.Report.Outcome);
        var size = Assert.IsType<RemoteReviewChangeSize>(settled.ChangeSize);
        Assert.Equal(claim.Subject!.ExpectedResultSha, size.ResultSha);
        // The seeded result SHA exists in no repository: the size is recorded
        // as unavailable with its reason instead of being left out.
        Assert.Equal(RemoteReviewChangeSize.UnavailableSource, size.Source);
        Assert.False(string.IsNullOrWhiteSpace(size.Reason));

        await client.ReportReviewAsync(claim.Attempt.AttemptId, report, CancellationToken.None);
        var replayed = RemoteReviewSettlementJournal.Read(task.FolderPath, claim.Attempt.AttemptId).Entry!;
        Assert.Equal(size, replayed.ChangeSize);
    }

}
