extern alias Runner;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;

namespace AgentStudio.Tests;

public sealed partial class RemoteRunnerEndToEndTests
{
    /// <summary>
    /// AGT-4691, the AGT-4665 shape: the frozen plan ran requirement-fit,
    /// code-quality and documentation-impact, the model aspect for
    /// requirement-fit timed out, and the executor reported Pass with verdicts
    /// for build-tests, lint, code-quality and documentation-impact only. The
    /// report must not settle Pass (the completion gate would refuse every
    /// acceptance); it settles as retryable review infrastructure and the
    /// timeline names the missing aspect.
    /// </summary>
    [Fact]
    public async Task Pass_report_without_planned_requirement_fit_verdict_settles_as_review_infrastructure()
    {
        const string reviewer = "review-content-gap";
        const string instance = "review-content-gap-host:4691";
        SeedTask(TaskStates.AutoReview, TaskKey, "Content verdict gap", "Build and verify.",
            cliType: "codex", model: "gpt-6-sol");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var plan = AgentAspectPlan("requirement-fit") with
        {
            Commands = [.. new[] { "requirement-fit", "code-quality", "documentation-impact" }
                .SelectMany(aspect => AgentAspectPlan(aspect).Commands)],
            RequiredAspects = ["requirement-fit", "code-quality", "documentation-impact"],
        };
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, plan: plan);
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewer, instance, 120), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        var request = PassingV1ReviewReport(claim, "content-gap-report") with
        {
            Verdicts =
            [
                new Contract.ReviewVerdictDto("build-tests", "pass", "Verified", "Build and tests passed."),
                new Contract.ReviewVerdictDto("lint", "pass", "Verified", "Lint passed."),
                new Contract.ReviewVerdictDto("code-quality", "pass", "RemoteAspectVerdict", "No defects."),
                new Contract.ReviewVerdictDto("documentation-impact", "pass", "RemoteAspectVerdict", "No doc impact."),
            ],
        };

        var response = await client.ReportReviewAsync(claim.Attempt!.AttemptId, request, CancellationToken.None);

        Assert.Equal("ReviewInfra", response.Outcome);
        Assert.Equal(Contract.ContentVerdictPolicy.MissingClassification, response.FailureClassification);
        Assert.NotEqual(TaskStates.HumanReview, response.TaskState);
        Assert.NotEqual(TaskStates.Completed, response.TaskState);
        var attempt = factory.Services.GetRequiredService<AttemptAuthorityService>()
            .GetReview(claim.Attempt.AttemptId)!;
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, attempt.Outcome);
        Assert.Equal(Contract.ContentVerdictPolicy.MissingClassification, attempt.FailureClassification);
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var settled = RemoteReviewSettlementJournal.Read(task.FolderPath, claim.Attempt.AttemptId).Entry!;
        Assert.Equal("ReviewInfra", settled.Report.Outcome);
        Assert.Contains("requirement-fit", settled.Report.Summary, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(task.FolderPath, "orchestrator-follow-up.md")));

        TimelineEvent? missing = null;
        await WaitUntilAsync(() =>
            {
                var folder = factory.Services.GetRequiredService<TaskScannerService>()
                    .FindJob(TaskKey, _watchPath)!.FolderPath;
                missing = new TimelineLog(NullLogger<TimelineLog>.Instance).ReadAll(folder)
                    .SingleOrDefault(item => item.Kind == TimelineEventKinds.ReviewContentVerdictMissing);
                return missing is not null;
            },
            "evidence projection did not name the missing content aspect on the timeline",
            attempts: 400);
        Assert.Equal("requirement-fit", missing!.Details!["aspect"]);
        Assert.Equal(claim.Attempt.AttemptId, missing.RunId);
    }
}
