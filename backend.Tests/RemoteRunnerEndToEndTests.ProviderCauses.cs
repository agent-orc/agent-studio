extern alias Runner;

using AgentStudio.Cli;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;

namespace AgentStudio.Tests;

public sealed partial class RemoteRunnerEndToEndTests
{
    [Theory]
    [InlineData(ProviderCallCauses.OutputLimitReached, ProviderCallCauses.OutputLimitReached, false)]
    [InlineData(null, ProviderCallCauses.Unknown, false)]
    [InlineData(ProviderCallCauses.SignInRejected, ProviderCallCauses.SignInRejected, true)]
    public async Task A_review_report_records_the_provider_cause_of_each_command(
        string? reported, string recorded, bool outage)
    {
        const string reviewer = "review-provider-cause";
        const string instance = "review-provider-cause-instance";
        SeedTask(TaskStates.AutoReview, TaskKey, "Provider cause", "Build and verify.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(new(reviewer, instance), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        var ledger = factory.Services.GetRequiredService<ModelSelectionLedger>();
        var health = factory.Services.GetRequiredService<ProviderRoutingHealth>();
        var route = new SelectionRoute("claude", "claude-sonnet-5", "high");
        var at = WallClockNow();
        var commands = Enumerable.Range(0, 5).Select(index =>
        {
            Assert.True(ledger.Append(new ModelSelectionEvent
            {
                Id = "review-selection-" + index, Kind = "selected", At = at, Consumer = SelectionConsumers.ReviewAspect,
                Project = ProjectName, TaskKey = TaskKey, To = new(route.CliType, route.Model, route.ThinkingLevel),
            }));
            return new Contract.ReviewCommandEvidenceDto("aspect-" + index, "code-quality", "claude", [],
                claim.Subject!.ExpectedResultSha, claim.Subject.ExpectedResultSha, new string('b', 40), at, at, 1, null,
                new string('d', 64), new string('e', 64), CliType: route.CliType,
                ModelSelection: new() { Outcome = SelectionOutcome.Primary, Route = route, Primary = route,
                    Rule = "primary", Reason = "fixture", LedgerId = "review-selection-" + index })
            { ProviderCause = reported };
        }).ToArray();

        await client.ReportReviewAsync(claim.Attempt!.AttemptId,
            InfrastructureReport(claim, reviewer, instance, "provider-cause") with { Commands = commands },
            CancellationToken.None);

        // The host also makes its own one-shot calls.
        var executed = ledger.Query().Events.Where(entry => entry.Kind == "executed"
            && entry.ExecutionId!.StartsWith("review-selection-", StringComparison.Ordinal)).ToList();
        Assert.Equal(5, executed.Count);
        Assert.All(executed, entry => Assert.Equal((outage, recorded), (entry.ProviderFailure, entry.Cause)));
        Assert.Equal(outage, health.UnavailableReason("claude") is not null);
    }
}
