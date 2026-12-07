using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

public sealed partial class ReviewInfrastructureRetryStrandingTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Rollback_preserves_pending_mandatory_review_and_unrelated_claims()
    {
        const string unrelatedTask = "AGT-UNRELATED";
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime, unrelatedTask);
        InitReviewRepository();
        WriteReviewInventory();
        var policy = Path.Combine(_watchPath, ReviewBaseChecks.InventoryPath);
        var mandatoryPolicy = File.ReadAllBytes(policy);
        string pending;
        using (var old = BuildFactory(readerVersion: 1, readLog: new PlanReadLog()))
        {
            ConfigureReviewRepository(old.Services);
            pending = SeedReviewAttempt(old.Services);
            using var http = old.CreateClient();
            http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            await RegisterReviewerAsync(http, RunnerId, Instance, "review-host");

            var held = await PollReviewAsync(http);
            Assert.Equal(Contract.ReviewClaimEmptyReasons.PlanReaderIncompatible, held.Reason);
            Assert.Null(held.Lease);

            _time.Advance(TimeSpan.FromSeconds(1));
            var unrelated = SeedReviewAttempt(old.Services, unrelatedTask, Plan(CliTypes.Codex, null));
            var unrelatedClaim = await PollReviewAsync(http);
            Assert.Equal(unrelated, unrelatedClaim.Attempt?.AttemptId);
            Assert.NotNull(unrelatedClaim.Lease);
            var attempt = old.Services.GetRequiredService<AttemptAuthorityService>().GetReview(pending)!;
            Assert.Equal(AttemptLifecycleState.Pending, attempt.State);
            Assert.Null(attempt.Lease);
        }

        using var upgraded = BuildFactory();
        using var reviewer = upgraded.CreateClient();
        reviewer.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await RegisterReviewerAsync(reviewer, RunnerId, Instance, "review-host");
        var claim = await PollReviewAsync(reviewer);
        Assert.Equal(pending, claim.Attempt?.AttemptId);
        var plan = claim.Subject!.Plan;
        var required = Assert.Single(plan.Commands, command => command.RequiredTests is not null);
        Assert.Equal(["Example.ContractTests"], required.RequiredTests!.Classes);

        // Roll back the writer while the capable host drains its frozen plan.
        File.WriteAllText(policy, """[{"suite":"backend-routine","paths":["*"],"category":"ReviewBase"}]""");
        var report = ExecutorRestartedReport(claim) with
        {
            IdempotencyKey = "rollout-missing-mandatory-receipt",
            Outcome = "Pass",
            FailureClassification = null,
            Summary = "Command exited successfully without a mandatory test receipt.",
            Verdicts = plan.RequiredAspects.Select(aspect =>
                new Contract.ReviewVerdictDto(aspect, "pass", "pass", "Passed.")).ToArray(),
        };
        using var response = await reviewer.PostAsJsonAsync($"/api/v1/reviews/attempts/{pending}/report", report);
        response.EnsureSuccessStatusCode();
        var settled = (await response.Content.ReadFromJsonAsync<Contract.ReviewReportDto>())!;
        Assert.Equal(Contract.ReviewRequiredTestPolicy.Incomplete, settled.FailureClassification);
        var stored = upgraded.Services.GetRequiredService<AttemptAuthorityService>().GetReview(pending)!;
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, stored.Outcome);
        var retained = Assert.Single(stored.Subject.Plan!.Commands, command => command.RequiredTests is not null);
        Assert.Equal(JsonSerializer.Serialize(required), JsonSerializer.Serialize(retained));

        var evidence = Environment.GetEnvironmentVariable("RUNTIME_ROLLOUT_REVIEW_EVIDENCE");
        if (evidence is not null)
            File.WriteAllText(evidence, JsonSerializer.Serialize(new
            {
                oldReaderVersion = 1,
                currentReaderVersion = ReviewBaseChecks.ReaderVersion,
                binarySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(ReviewBaseChecks).Assembly.Location))),
                mandatoryPolicySha256 = Convert.ToHexString(SHA256.HashData(mandatoryPolicy)),
                rollbackPolicySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(policy))),
                required,
                settled.FailureClassification,
            }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
