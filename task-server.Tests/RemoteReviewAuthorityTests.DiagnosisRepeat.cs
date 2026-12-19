using AgentStudio.TaskServer.Contracts;
using Xunit;
using TaskStates = AgentStudio.Shared.TaskStates;

namespace TaskServer.Tests;

public sealed partial class RemoteReviewAuthorityTests
{
    [Theory]
    [InlineData("Product.Tests.First", null, TaskStates.AutoReview)]
    [InlineData("Product.Tests.First", "Product.Tests.First", TaskStates.Ready)]
    [InlineData("Product.Tests.First", "Product.Tests.Other", TaskStates.AutoReview)]
    [InlineData("", "", TaskStates.Escalated)]
    [InlineData("Product.Tests.First", "Product.Tests.First", TaskStates.Ready, true)]
    public async Task Incomplete_diagnosis_retries_until_the_same_test_set_recurs(
        string firstTest, string? secondTest, string expectedState, bool repairedTarget = false)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new("verify-12", "build-tests", "dotnet", ["test"],
                CompareToBaseline: true, BaselineMode: ReviewBaselineModes.TestFailures)],
            ["build-tests"], IntegrationRef: "refs/heads/develop");
        var subject = await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claimRequest = new ReviewClaimRequest("review-a", "instance-a");
        var first = await store.ClaimReviewAsync(claimRequest, "review-a", default);
        var firstReport = await store.ReportReviewAsync(first.Attempt!.AttemptId,
            IncompleteDiagnosisReport(first, firstTest, "First grade reason.", repairedTarget), "review-a", default);
        Assert.Equal("DiagnosisEvidenceInvalid", firstReport.FailureClassification);
        Assert.True(firstReport.RetryScheduled);

        // A restart between the grades must retain the first grade for the same SHA.
        store = Store(temp.Path);
        await store.InitializeAsync();
        var second = await store.ClaimReviewAsync(claimRequest, "review-a", default);
        Assert.Equal(subject.SubjectId, second.Subject?.SubjectId);
        Assert.Equal(first.Attempt.AttemptNumber + 1, second.Attempt!.AttemptNumber);
        if (secondTest is null) return;

        var secondRequest = IncompleteDiagnosisReport(second, secondTest, "Second grade reason.", repairedTarget);
        var secondReport = await store.ReportReviewAsync(second.Attempt.AttemptId, secondRequest, "review-a", default);
        Assert.Equal("ReviewInfra", secondReport.Outcome);
        Assert.Equal("DiagnosisEvidenceInvalid", secondReport.FailureClassification);
        Assert.Equal(expectedState, secondReport.TaskState);
        Assert.Equal(expectedState == TaskStates.AutoReview, secondReport.RetryScheduled);

        if (expectedState == TaskStates.AutoReview)
        {
            var third = await store.ClaimReviewAsync(claimRequest, "review-a", default);
            Assert.Equal(subject.SubjectId, third.Subject?.SubjectId);
            Assert.Equal(second.Attempt.AttemptNumber + 1, third.Attempt!.AttemptNumber);
            return;
        }

        // Failed workspace cleanup must neither admit a successor nor change the grade.
        var lease = second.Lease!;
        var cleanup = new ReviewCleanupRequest(lease.ExecutorId, lease.InstanceId, lease.LeaseId,
            lease.Fence, $"cleanup:{second.Attempt.AttemptId}", WorkspaceRemoved: expectedState == TaskStates.Escalated);
        Assert.False((await store.CleanupReviewAsync(second.Attempt.AttemptId, cleanup, "review-a", default)).RetryScheduled);
        Assert.False((await store.CleanupReviewAsync(second.Attempt.AttemptId, cleanup, "review-a", default)).RetryScheduled);
        Assert.Equal(secondReport, await store.ReportReviewAsync(second.Attempt.AttemptId, secondRequest, "review-a", default));
        Assert.Null((await store.ClaimReviewAsync(claimRequest, "review-a", default)).Attempt);

        var workspace = Assert.Single(await store.ListWorkspacesAsync(default));
        var project = Assert.Single(await store.ListProjectsAsync(workspace.WorkspaceId, default));
        Assert.Equal(expectedState, (await store.GetTaskAsync(project.ProjectId, subject.TaskId, default))?.State);
        var feedback = await store.GetSteeringFeedbackAsync(project.ProjectId, subject.TaskId, default);
        Assert.Equal(2, feedback!.History.Count(receipt => receipt.Kind == "review"));
        Assert.Contains(first.Attempt.AttemptId, secondReport.Summary);
        Assert.Contains(second.Attempt.AttemptId, secondReport.Summary);
        if (expectedState == TaskStates.Ready)
        {
            var claim = await store.ClaimAsync(new("coding-" + subject.TaskId, "instance-" + subject.TaskId), "coding", default);
            var prompt = Assert.IsType<ContinuationIntentProjection>(claim.ContinuationIntent).Prompt;
            Assert.Contains(firstTest, prompt);
            Assert.Contains("dotnet test", prompt);
            Assert.Contains(first.Attempt.AttemptId, prompt);
            Assert.Contains(second.Attempt.AttemptId, prompt);
            Assert.Equal(subject.ResultRef, claim.ContinuationBaseRef);
            Assert.Equal(subject.ExpectedResultSha, claim.ContinuationBaseSha);
        }
        else
        {
            Assert.Contains("First grade reason.", secondReport.Summary);
            Assert.Contains("Second grade reason.", secondReport.Summary);
            var reason = Assert.Single(feedback.History, receipt => receipt.AttemptId == second.Attempt.AttemptId).Reason;
            Assert.Contains("First grade reason.", reason);
            Assert.Empty(await store.ListContinuationIntentsAsync(project.ProjectId, subject.TaskId, default));
        }
    }

    private static ReviewReportRequest IncompleteDiagnosisReport(ReviewClaimResponse claim,
        string test, string reason, bool repairedTarget)
    {
        var request = PassingReport(claim);
        string[] tests = test.Length == 0 ? [] : [test];
        var target = new string('c', 40);
        var candidate = request.Commands[0] with
        {
            ExitCode = 1, BaselineSha = target, BaselineExitCode = repairedTarget ? 0 : 1,
            InitialFailures = tests, NewFailures = tests, PreExistingFailures = [], RetryPerformed = true,
            Diagnosis = new(DeliveryFailureDiagnosis.Product, 1, [reason]),
        };
        var repeat = candidate with
        {
            Phase = "clean-repeat", WorkspaceRole = "clean-repeat",
            InitialFailures = repairedTarget ? [test, "Product.Tests.OldBase"] : tests,
        };
        IReadOnlyList<ReviewCommandEvidenceDto> commands = [candidate, repeat];
        if (repairedTarget)
        {
            var merged = candidate with
            {
                Phase = "target-merge", WorkspaceRole = "target-merge", TreeBefore = new string('d', 40),
            };
            commands = [candidate,
                candidate with
                {
                    Phase = ReviewCachedBaselinePolicy.Phase, WorkspaceRole = "baseline-target", HeadBefore = target,
                    ExitCode = 0, InitialFailures = [], NewFailures = [], Diagnosis = null,
                },
                repeat, merged, merged with { WorkspaceRole = "target-merge-repeat" }];
        }

        return request with
        {
            Outcome = test.Length == 0 ? "ReviewInfra" : "ProductFailure",
            FailureClassification = test.Length == 0 ? "DiagnosisEvidenceInvalid" : DeliveryFailureDiagnosis.Product,
            Summary = reason,
            Commands = commands,
            Verdicts = [new("build-tests", "block", DeliveryFailureDiagnosis.Product, reason, "command:verify-12")],
        };
    }
}
