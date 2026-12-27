using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

/// <summary>
/// AGT-5474: a review that reused every tool step from verification receipts
/// skipped its preparation, and the server refused the finished review.
/// </summary>
public sealed partial class RemoteReviewAuthorityTests
{
    [Fact]
    public async Task Pass_with_every_tool_step_reused_and_no_preparation_evidence_is_recorded()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        await using var factory = new PrincipalAuthenticationTestBase.PrincipalFactory(
            temp.Path, new Dictionary<string, string?>(), clock: null);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add(TaskServerProtocol.HeaderName, TaskServerProtocol.Current.ToString());
        http.DefaultRequestHeaders.Add("X-Client-Id", "review-a");
        var store = factory.Services.GetRequiredService<TaskServerStore>();
        await SeedReviewSubjectAsync(store, plan: new ReviewPlanDto(
            [
                new ReviewCommandDto("verify-1", "build-tests", "git", ["status"]),
                new ReviewCommandDto("verify-2", "build-tests", "git", ["diff", "--check"]),
            ],
            ["build-tests"],
            Preparation:
            [
                new ReviewPreparationCommandDto("prepare-1", "git", ["fetch"]),
                new ReviewPreparationCommandDto("prepare-2", "git", ["gc"]),
            ],
            LibraryVersion: ReviewLibraryStepPolicy.Version));
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        Assert.Equal("claimed", claim.Status);
        var route = $"/api/v1/reviews/attempts/{claim.Attempt!.AttemptId}/report";
        var executed = PassingReport(claim) with
        {
            Verdicts = claim.Subject!.Plan.Commands.Select(command => new ReviewVerdictDto(
                command.Aspect, "pass", "Verified", "Passed.", $"command:{command.StepId}")).ToArray(),
        };
        var tools = executed.Commands.Where(command => command.Phase == "verification").ToArray();
        var reused = executed with
        {
            Commands = tools.Select(command => command with { VerifyReusedFromAttemptId = "review-earlier" }).ToArray(),
        };

        await AssertRefusedAsync(executed with { Commands = tools }, """{"stepId":"prepare-1","phase":"preparation"}""");
        await AssertRefusedAsync(reused with
        {
            Commands = [reused.Commands[0], reused.Commands[1] with
            {
                LibraryStep = reused.Commands[1].LibraryStep! with { Digest = new string('0', 64) },
            }],
        }, """{"stepId":"verify-2","field":"libraryStep.digest"}""");

        using var accepted = await http.PostAsJsonAsync(route, reused);
        Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
        var report = (await accepted.Content.ReadFromJsonAsync<ReviewReportDto>())!;
        Assert.Equal("Pass", report.Outcome);
        Assert.Null(report.FailureClassification);

        async Task AssertRefusedAsync(ReviewReportRequest request, string detail)
        {
            using var refused = await http.PostAsJsonAsync(route, request);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            var error = await refused.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("review-step-digest-mismatch", error.GetProperty("code").GetString());
            Assert.Equal(detail, error.GetProperty("detail").GetRawText());
        }
    }
}
