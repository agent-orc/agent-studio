extern alias Runner;

using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;

namespace AgentStudio.Tests;

public sealed partial class RemoteRunnerEndToEndTests
{
    /// <summary>
    /// AGT-5491: report admission searches the named file at the reviewed commit of the
    /// project repository. The settled report shows the refuted block with its reason, and a
    /// replay returns the same settlement.
    /// </summary>
    [Theory]
    [InlineData("usage.key", "Pass", "concerns", Contract.ReviewContentClaimPolicy.BlockRefuted)]
    [InlineData("usage.other", "ProductFailure", "block", Contract.ReviewContentClaimPolicy.MissingContent)]
    public async Task Content_block_is_checked_against_the_reviewed_commit(
        string item, string outcome, string status, string classification)
    {
        const string reviewer = "review-content-claim";
        const string instance = "review-content-claim-host:5491";
        SeedTask(TaskStates.AutoReview, TaskKey, "Content claim", "Document `usage.key` and `usage.other`.\n\n## Acceptance\n\n- The key is documented.\n- A test reads it.\n",
            cliType: "codex", model: "gpt-6-sol");
        await SeedOriginAsync();
        var repository = Path.Combine(_workspace, "origin-seed");
        await File.WriteAllTextAsync(Path.Combine(repository, "usage.md"), "# Usage\n\n**usage.key** counts tokens.\n");
        await GitAsync(repository, "add", "--all");
        await GitAsync(repository, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "delivery");
        var sha = (await GitAsync(repository, "rev-parse", "HEAD")).StdOut.Trim();
        using var factory = BuildFactory(repositoryPath: repository);
        using var http = factory.CreateClient();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true,
            plan: AgentAspectPlan("documentation-impact", "requirement-fit"), resultSha: sha);
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewer, instance, 120), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        var passing = PassingV1ReviewReport(claim, "content-claim-report");
        var request = passing with
        {
            Workspace = passing.Workspace with { ChangedPaths = ["usage.md"] },
            Outcome = "ProductFailure",
            FailureClassification = "ReviewFinding",
            Verdicts =
            [
                new Contract.ReviewVerdictDto("documentation-impact", "block",
                    Contract.ReviewContentClaimPolicy.MissingContent, "The document does not list the key.",
                    "usage.md:1", "the key") { Expected = [item], ExpectedIn = "usage.md" },
                new Contract.ReviewVerdictDto("requirement-fit", "pass", "", "The key is documented.", "usage.md:3")
                {
                    Conditions =
                    [
                        new(1, "proven", "The document counts tokens.", "file", "usage.md"),
                        new(2, "proven", "The test reads the key.", "test", "tests/UsageTests.cs::Reads_the_key"),
                    ],
                },
            ],
        };

        var response = await client.ReportReviewAsync(claim.Attempt!.AttemptId, request, CancellationToken.None);
        var replay = await client.ReportReviewAsync(claim.Attempt.AttemptId, request, CancellationToken.None);

        Assert.Equal(outcome, response.Outcome);
        Assert.Equal(outcome, replay.Outcome);
        Assert.Equal(response.FailureClassification, replay.FailureClassification);
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var verdicts = RemoteReviewSettlementJournal.Read(task.FolderPath, claim.Attempt.AttemptId).Entry!.Report.Verdicts;
        // AGT-5870: the same admission looks up the proofs of the acceptance conditions.
        Assert.Equal([("proven", "The key is documented.", null), ("open", "A test reads it.", "The delivery has no tests/UsageTests.cs.")],
            verdicts.Single(item => item.Aspect == "requirement-fit").Conditions!.Select(item => (item.State, item.Text, item.Reason)));
        var verdict = verdicts.Single(item => item.Aspect == "documentation-impact");
        Assert.Equal(status, verdict.Status);
        Assert.Equal(classification, verdict.Classification);
        Assert.Contains(status == "block"
            ? "Missing from usage.md: \"usage.other\"."
            : "\"usage.key\" is in usage.md at line 3.", verdict.Summary);
    }
}
