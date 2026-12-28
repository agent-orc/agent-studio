using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5474: a review that reused every tool step from verification receipts
/// skipped its preparation, and the report route refused the finished review.
/// AGT-5503: the same accepted report also proves the replay check.
/// </summary>
public sealed partial class ReviewInfrastructureRetryStrandingTests
{
    [Fact]
    public async Task Pass_with_every_tool_step_reused_and_no_preparation_evidence_is_recorded()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var attemptId = SeedReviewAttempt(factory.Services, plan: new Contract.ReviewPlanDto(
            [
                new Contract.ReviewCommandDto("verify-1", "build-tests", "git", ["status"]),
                new Contract.ReviewCommandDto("verify-2", "build-tests", "git", ["diff", "--check"]),
            ],
            ["build-tests"],
            Preparation:
            [
                new Contract.ReviewPreparationCommandDto("prepare-1", "git", ["fetch"]),
                new Contract.ReviewPreparationCommandDto("prepare-2", "git", ["gc"]),
            ],
            LibraryVersion: Contract.ReviewLibraryStepPolicy.Version));
        await RegisterReviewerAsync(http, RunnerId, Instance, "review-host");
        var claim = await PollReviewAsync(http);
        Assert.Equal(attemptId, claim.Attempt?.AttemptId);
        var route = $"/api/v1/reviews/attempts/{attemptId}/report";
        var now = _time.GetUtcNow().UtcDateTime;
        var infrastructure = ExecutorRestartedReport(claim);
        var executed = infrastructure with
        {
            IdempotencyKey = "reused-steps-report",
            Outcome = "Pass",
            FailureClassification = null,
            Summary = "All checks passed.",
            Commands = claim.Subject!.Plan.Commands.Select(command => new Contract.ReviewCommandEvidenceDto(
                command.StepId, command.Aspect, command.FileName, command.Arguments,
                ResultSha, ResultSha, infrastructure.Workspace.TreeHash, now, now, 0, null,
                new string('d', 64), new string('e', 64), LibraryStep: command.LibraryStep)).ToArray(),
            Verdicts = claim.Subject.Plan.Commands.Select(command => new Contract.ReviewVerdictDto(
                command.Aspect, "pass", "Verified", "Passed.", $"command:{command.StepId}")).ToArray(),
        };
        var reused = executed with
        {
            Commands = executed.Commands.Select(command => command with { VerifyReusedFromAttemptId = "review-earlier" }).ToArray(),
        };

        await AssertRefusedAsync(executed with { Commands = [reused.Commands[0], executed.Commands[1]] },
            """{"stepId":"prepare-1","phase":"preparation"}""");
        await AssertRefusedAsync(reused with
        {
            Commands = [reused.Commands[0], reused.Commands[1] with
            {
                LibraryStep = reused.Commands[1].LibraryStep! with { Digest = new string('0', 64) },
            }],
        }, """{"stepId":"verify-2","field":"libraryStep.digest"}""");

        using var accepted = await http.PostAsJsonAsync(route, reused);
        Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
        Assert.Equal("Pass", (await accepted.Content.ReadFromJsonAsync<Contract.ReviewReportDto>())!.Outcome);
        Assert.Equal(ReviewTerminalOutcome.Pass,
            factory.Services.GetRequiredService<AttemptAuthorityService>().GetReview(attemptId)!.Outcome);

        // AGT-5503: the server replaces the summary of this report with its gate
        // text. The replay check compares the report as the runner sent it.
        var folder = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!.FolderPath;
        var stored = RemoteReviewSettlementJournal.Read(folder, attemptId).Entry!;
        Assert.NotEqual(reused.Summary, stored.Report.Summary);
        using var replay = await http.PostAsJsonAsync(route, reused);
        Assert.True(replay.IsSuccessStatusCode, await replay.Content.ReadAsStringAsync());
        using var changed = await http.PostAsJsonAsync(route, reused with { Summary = "Another summary." });
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal("idempotency-conflict",
            (await changed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        async Task AssertRefusedAsync(Contract.ReviewReportRequest report, string detail)
        {
            using var refused = await http.PostAsJsonAsync(route, report);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            var error = await refused.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("review-step-digest-mismatch", error.GetProperty("code").GetString());
            Assert.Equal(detail, error.GetProperty("detail").GetRawText());
        }
    }
}
