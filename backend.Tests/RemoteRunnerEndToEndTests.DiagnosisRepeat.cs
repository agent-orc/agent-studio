extern alias Runner;

using System.Net.Http.Json;
using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.Shared;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;

namespace AgentStudio.Tests;

public sealed partial class RemoteRunnerEndToEndTests
{
    [Theory]
    [InlineData("Product.Tests.Broken", "Product.Tests.Broken", TaskStates.Ready)]
    [InlineData(null, null, TaskStates.Escalated)]
    [InlineData("Product.Tests.First", "Product.Tests.Second", TaskStates.Escalated, "Product.Tests.Third")]
    public async Task Repeated_invalid_diagnosis_stops_admission_on_the_file_backed_review_plane(
        string? firstTest, string? secondTest, string expectedState, string? thirdTest = null)
    {
        const string reviewer = "review-diagnosis";
        const string instance = "review-diagnosis-instance";
        const string step = "verify-1";
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated diagnosis", "Build and verify.");

        var now = WallClockNow();
        using var factory = BuildFactory(authorityNow: () => now);
        using var http = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
        settings.SetBuildProfile(ProjectName, new BuildProfile { TestCmds = ["dotnet test"] });
        settings.SetTestingStrategy(ProjectName, TestingStrategies.Strict);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, plan: new(
            [new(step, "build-tests", "dotnet", ["test"], CompareToBaseline: true,
                BaselineMode: Contract.ReviewBaselineModes.TestFailures)],
            ["build-tests"], IntegrationRef: "refs/heads/develop"));
        using var registration = await http.PutAsJsonAsync($"/api/v1/runners/{reviewer}",
            new Contract.RegisterRunnerRequest(reviewer, "review-host", instance, "1.0.0",
                Contract.TaskServerProtocol.Current, [.. ReviewExecutorCapabilities, Contract.CapabilityProtocol.DotNet]));
        registration.EnsureSuccessStatusCode();
        var registered = (await registration.Content.ReadFromJsonAsync<Contract.RunnerDto>())!;
        using var advertisement = await http.PutAsJsonAsync($"/api/v1/runners/{reviewer}/capabilities",
            new Contract.CapabilityAdvertisementRequest(reviewer, instance,
                Contract.CapabilityProtocol.CurrentSchemaVersion, registered.LastSeenAt, 300, 1,
                [new(Contract.ReviewCapabilities.CodexCheckoutRead, "review", "ready"),
                 new(Contract.CapabilityProtocol.DotNet, "toolchain", "ready")]));
        advertisement.EnsureSuccessStatusCode();
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var claimRequest = new Contract.ReviewClaimRequest(reviewer, instance);

        async Task<Contract.ReviewReportDto> ReportAsync(
            Contract.ReviewClaimResponse claim, string reason, string? failedTest)
        {
            var report = PassingV1ReviewReport(claim, $"report:{claim.Attempt!.AttemptId}");
            IReadOnlyList<Contract.ReviewCommandEvidenceDto> commands = [];
            if (failedTest is not null)
            {
                var planned = Assert.Single(claim.Subject!.Plan.Commands.Where(command => command.CompareToBaseline
                    && command.BaselineMode == Contract.ReviewBaselineModes.TestFailures));
                var candidate = new Contract.ReviewCommandEvidenceDto(planned.StepId, planned.Aspect,
                    planned.FileName, planned.Arguments, claim.Subject.ExpectedResultSha,
                    claim.Subject.ExpectedResultSha, report.Workspace.TreeHash, now, now, 1, null,
                    new string('d', 64), new string('e', 64), BaselineSha: new string('c', 40),
                    BaselineExitCode: 0, RetryPerformed: true,
                    NewFailures: [failedTest], PreExistingFailures: [], InitialFailures: [failedTest],
                    Diagnosis: new(Contract.DeliveryFailureDiagnosis.Product, 1, [reason]),
                    LibraryStep: planned.LibraryStep);
                commands = [candidate, candidate with
                {
                    Phase = "clean-repeat", WorkspaceRole = "clean-repeat",
                    InitialFailures = [failedTest, "Product.Tests.RepeatOnly"],
                }];
            }

            return await client.ReportReviewAsync(claim.Attempt.AttemptId, report with
            {
                Outcome = "ReviewInfra",
                FailureClassification = "DiagnosisEvidenceInvalid",
                Summary = reason,
                Commands = commands,
            }, CancellationToken.None);
        }

        var first = await client.ClaimReviewAsync(claimRequest, CancellationToken.None);
        Assert.Equal("claimed", first.Status);
        Assert.True((await ReportAsync(first, "First grade reason.", firstTest)).RetryScheduled);
        now = now.Add(AttemptAuthorityService.ReviewInfrastructureRetryBackoff[0]).AddSeconds(1);
        Assert.Equal(1, scheduler.RunOnce());
        var second = await client.ClaimReviewAsync(claimRequest, CancellationToken.None);
        Assert.True(second.Status == "claimed",
            $"{second.Status}: {second.Reason} {second.Message} [{string.Join(", ", second.MissingCapabilities ?? [])}]");
        var terminal = await ReportAsync(second, "Second grade reason.", secondTest);
        var finalAttemptId = second.Attempt!.AttemptId;
        if (thirdTest is not null)
        {
            Assert.True(terminal.RetryScheduled);
            var retry = Assert.Single(authority.ScheduledReviewInfrastructureRetries());
            Assert.Equal(2, retry.RetryNumber);
            Assert.Equal(now.Add(AttemptAuthorityService.ReviewInfrastructureRetryBackoff[1]), retry.DueAtUtc);
            now = retry.DueAtUtc.AddSeconds(1);
            Assert.Equal(1, scheduler.RunOnce());
            var third = await client.ClaimReviewAsync(claimRequest, CancellationToken.None);
            Assert.Equal("claimed", third.Status);
            Assert.Equal(first.Subject!.ExpectedResultSha, third.Subject!.ExpectedResultSha);
            terminal = await ReportAsync(third, "Third grade reason.", thirdTest);
            finalAttemptId = third.Attempt!.AttemptId;
        }

        Assert.Equal(expectedState, terminal.TaskState);
        Assert.Equal("DiagnosisEvidenceInvalid", terminal.FailureClassification);
        Assert.False(terminal.RetryScheduled);
        Assert.False(authority.HasReviewInfrastructureRetryBudget(finalAttemptId));
        Assert.False(authority.ScheduleReviewInfrastructureRetry(finalAttemptId, "Late retry").Accepted);
        Assert.Equal(0, scheduler.RunOnce());
        Assert.Empty(authority.ScheduledReviewInfrastructureRetries());
        Assert.Equal(thirdTest is null ? 2 : 3, authority.GetTaskProjection(TaskKey).ReviewAttempts.Count);
        if (thirdTest is not null) return;

        Assert.Contains(first.Attempt!.AttemptId, terminal.Summary);
        Assert.Contains(second.Attempt.AttemptId, terminal.Summary);
        if (firstTest is not null)
        {
            var prompt = await File.ReadAllTextAsync(Path.Combine(_watchPath, TaskStates.Ready, TaskKey,
                "orchestrator-follow-up.md"));
            Assert.Contains(firstTest, prompt);
            Assert.Contains("dotnet test", prompt);
            Assert.DoesNotContain("Product.Tests.RepeatOnly", prompt);
        }
        else
        {
            Assert.Contains("First grade reason.", terminal.Summary);
            Assert.Contains("Second grade reason.", terminal.Summary);
        }
    }
}
