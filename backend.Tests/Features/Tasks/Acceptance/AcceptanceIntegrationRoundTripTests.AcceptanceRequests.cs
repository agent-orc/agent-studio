extern alias EngineAssembly;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using AgentStudio.TestSupport;
using AgentStudio.Watcher;
using Contract = AgentStudio.TaskServer.Contracts;
using EngineOperatorLoop = EngineAssembly::AgentStudio.OrchestratorEngine.AiOperatorDecisionLoop;

using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AcceptanceIntegrationRoundTripTests
{
    /// <summary>
    /// AGT-3098 - AGT-2882: accepted with an override against its delivery
    /// evidence (run attempt lost, delivery integrated), but the merge step
    /// that marks the override never reached a pipeline record. The backstop
    /// replayed the integration, the runner refused the earlier-epoch run
    /// attempt with Error, and the card went back to Human Review six minutes
    /// after it was accepted. The recorded acceptance is the outcome.
    /// </summary>
    [Fact]
    public async Task Backstop_AcceptedWithoutRunAttempt_RecordsTheOutcomeInsteadOfFailingOnTheEarlierEpochAttempt()
    {
        var deliverySha = PublishDelivery("lost-attempt-backstop.txt", "integrated before the crash\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(deliverySha, gateRunner: gate, authorityRebuilt: true, guarded: true);
        var subject = ReviewSubjectStore.Read(Path.Combine(_watchPath, TaskStates.HumanReview, Slug))!;
        File.Delete(Path.Combine(_watchPath, TaskStates.HumanReview, Slug, PipelineExecutionLog.FileName));

        var accepted = await deps.Transitions.MoveAsync(
            Slug,
            TaskStates.Completed,
            _watchPath,
            cause: TimelineActors.Human("operator"),
            reason: "Integrated and deployed; the run attempt was lost in the epoch 2 rebuild.",
            operatorOverride: true);

        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Null(deps.Integration.ReadLatestMergeStep(completed));
        var status = deps.Integration.BuildLookup([completed])[completed.TaskKey];
        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Equal(AcceptedIntegrationRecoveryAction.Finalize,
            deps.Integration.ResolveAcceptedIntegrationRecovery(
                completed, status, () => deps.Timeline.ReadAll(completed.FolderPath)).Action);
        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            VerifyingRunner(deps, gate),
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions,
            deps.Timeline,
            deps.Pipeline);

        backstop.RunOnce();

        Assert.Equal(0, gate.Invocations);
        var kept = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, kept.State);
        var timeline = deps.Timeline.ReadAll(kept.FolderPath);
        Assert.DoesNotContain(timeline, entry => entry.Kind == TimelineEventKinds.IntegrationFailed);
        Assert.Contains(timeline, entry => entry.Kind == TimelineEventKinds.AcceptedWithoutRunAttempt
            && entry.Details?.GetValueOrDefault("subjectRunAttemptId") == subject.RunAttemptId);
        Assert.Contains(kept.IntegrationRecords, entry => entry.Classification == IntegrationRecordClasses.IntegratedVerified
            && entry.IntegrationSha == deliverySha);

        // The outcome is recorded once; the next sweep leaves the card alone.
        backstop.RunOnce();
        var again = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, again.State);
        Assert.DoesNotContain(deps.Timeline.ReadAll(again.FolderPath), entry =>
            entry.Kind == TimelineEventKinds.IntegrationFailed);
        Assert.Equal(0, gate.Invocations);
    }

    [Fact]
    public async Task AcceptHttp_DoesNotStartColdGateForPendingDelivery()
    {
        var deliverySha = PublishDelivery("cold-gate.txt", "remote work\n");
        RunGit(_repo, "checkout", "-q", "-b", "develop", "origin/develop");
        RunGit(_repo, "checkout", "-q", "main");
        var deps = Build(deliverySha);
        deps.Settings.SetBuildProfile(Project, new BuildProfile { BuildCmds = ["cd ."] });
        var gate = new BlockingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Fail,
            1,
            20,
            "CS0103: the merge does not compile",
            "backend build exit 1",
            true,
            false));

        using var factory = new TestHostFactory()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _tempDir,
                        ["WatchPaths:0:Name"] = Project,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _repo,
                        ["WatchPaths:0:RepositoryPath"] = _repo,
                        ["DeliveryChain:Guarded"] = "false",
                    });
                });
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.RemoveAll<IBuildTestGateRunner>();
                    services.RemoveAll<ProjectSettingsService>();
                    services.AddSingleton(deps.Settings);
                    services.AddSingleton<IBuildTestGateRunner>(gate);
                });
            });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        Assert.Same(gate, factory.Services.GetRequiredService<IBuildTestGateRunner>());
        Assert.True(PreDevelopBuildGate.AppliesTo(
            factory.Services.GetRequiredService<ProjectSettingsService>().Get(Project).BuildProfile));

        var queue = factory.Services.GetRequiredService<AcceptedIntegrationQueue>();
        var responseTask = client.PostAsJsonAsync(
            $"/api/tasks/{Slug}/move?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { targetState = TaskStates.Completed });
        using var acceptanceResponse = await responseTask.WaitAsync(AsyncTestDeadline);
        Assert.Equal(HttpStatusCode.Conflict, acceptanceResponse.StatusCode);
        var stillReviewed = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(Slug, _watchPath);
        Assert.NotNull(stillReviewed);
        Assert.Equal(TaskStates.HumanReview, stillReviewed!.State);
        Assert.Null(stillReviewed.Phase);
        Assert.False(queue.Reader.TryRead(out _));
        Assert.False(gate.Entered.IsCompleted);
    }

    [Theory]
    [InlineData(TaskStates.HumanReview)]
    [InlineData(TaskStates.Escalated)]
    public async Task FailureContinueHttp_ExtendsSameCardWithPinsAndTimelineEvidence(string parkedLane)
    {
        var deliverySha = PublishDelivery("continuation.txt", "pending delivery\n");
        var deps = Build(deliverySha, initialState: parkedLane);
        deps.Mutations.SetJobModel(Slug, "pinned-model", _watchPath);
        deps.Mutations.SetJobThinkingLevel(Slug, "high", _watchPath);
        var folder = Path.Combine(_watchPath, parkedLane, Slug);
        var subject = ReviewSubjectStore.Read(folder);
        Assert.NotNull(subject);
        var clock = new FakeTimeProvider(subject.CompletedAtUtc.AddMinutes(1));
        var recordedAt = clock.GetUtcNow().UtcDateTime;
        ParkedBlockerMarker.Write(folder, ParkedBlockerCatalog.Build(
            parkedLane, "Parked for an operator decision.", recordedAt)!);
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Original task direction.\n");
        File.WriteAllText(Path.Combine(folder, PipelineExecutionLog.FileName),
            JsonSerializer.Serialize(new PipelineExecutionRecord
            {
                PipelineId = PipelineCatalogue.Standard.Id,
                JobId = Slug,
                StartedAt = recordedAt,
                Steps = [new PipelineStepExecution
                {
                    StepId = "review-aspects",
                    Status = PipelineStepStatus.Failed,
                    Verdict = "block",
                    VerdictSummary = "Correct the continuation guard.",
                    CompletedAt = clock.GetUtcNow().AddSeconds(1).UtcDateTime,
                }],
            }));

        using var factory = new TestHostFactory()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _tempDir,
                        ["WatchPaths:0:Name"] = Project,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _repo,
                        ["WatchPaths:0:RepositoryPath"] = _repo,
                        ["Runner:Role"] = "test-subject",
                        ["ClaudeCli:Path"] = Path.Combine(_tempDir, "cli-not-installed"),
                    }));
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<TaskRunnerService>());
                });
            });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        // AGT-3582: the read-only check the task detail asks before it offers
        // the action agrees with the POST below.
        using var check = await client.GetAsync(
            $"/api/tasks/{Slug}/failure/continue?watchPath={Uri.EscapeDataString(_watchPath)}")
            .WaitAsync(AsyncTestDeadline);
        Assert.True(check.StatusCode == HttpStatusCode.OK, await check.Content.ReadAsStringAsync());
        using (var checkPayload = JsonDocument.Parse(await check.Content.ReadAsStringAsync()))
            Assert.True(checkPayload.RootElement.GetProperty("available").GetBoolean(), checkPayload.RootElement.ToString());

        using var response = await client.PostAsJsonAsync(
            $"/api/tasks/{Slug}/failure/continue?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { }).WaitAsync(AsyncTestDeadline);

        Assert.True(response.StatusCode == HttpStatusCode.Accepted,
            $"Expected 202 but got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("queued", payload.RootElement.GetProperty("status").GetString());
        Assert.Equal("lane-not-runnable", payload.RootElement.GetProperty("savedReason").GetString());
        var queued = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(Slug, _watchPath);
        Assert.NotNull(queued);
        Assert.Equal(TaskKey, queued!.Key);
        Assert.Equal(TaskStates.Ready, queued.State);
        Assert.Null(ParkedBlockerMarker.TryRead(queued.FolderPath));
        Assert.Equal("pinned-model", queued.Model);
        Assert.Equal("high", queued.ThinkingLevel);
        Assert.Equal("codex", queued.CliType);
        Assert.Contains("review-aspects", File.ReadAllText(Path.Combine(queued.FolderPath, "prompt-1.md")));
        Assert.Contains(factory.Services.GetRequiredService<TimelineLog>().ReadAll(queued.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationRecoveryQueued
                && entry.Details?.GetValueOrDefault("failureStage") == "review-aspects");
    }

    [Fact]
    public async Task LegacyCompletedAccept_NoTaskBranch_ReturnsToHumanReviewWithVisibleReason()
    {
        var deliverySha = PublishDelivery("orphaned-delivery.txt", "fenced work\n");
        var deps = Build(
            deliverySha,
            backgroundIntegration: true,
            writeReviewSubject: false);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        File.WriteAllText(
            Path.Combine(reviewed.FolderPath, "status.md"),
            "# Status\n\n- Result: Success\n");

        // Reproduce the 09 August incident: the old accept path moved the card
        // before the queued worker discovered that task/<slug> did not exist.
        var legacyAccept = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, legacyAccept.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;

        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!,
            deps.Merge,
            deps.Scanner,
            deps.Mutations,
            deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance,
            deps.Transitions,
            deps.Timeline);
        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project,
            Slug,
            completed.FolderPath,
            _watchPath,
            "develop",
            IntegrationStrategies.DirectMerge));

        Assert.Equal(MergeIntoIntegrationOutcome.NoTaskBranch, result.Outcome);
        var returned = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(returned);
        Assert.Equal(TaskStates.HumanReview, returned!.State);
        Assert.Null(returned.Phase);
        var integration = deps.Integration.BuildLookup([returned])[returned.TaskKey];
        Assert.Equal(IntegrationStatuses.ConflictSkipped, integration.Status);
        Assert.Equal(AcceptedIntegrationFailureCodes.NoTaskBranch, integration.Failure?.Code);
        Assert.Equal("No task branch", integration.Failure?.Label);
        Assert.False(integration.Failure?.RebaseRecoveryAvailable);
        var status = File.ReadAllText(Path.Combine(returned.FolderPath, "status.md"));
        Assert.Contains("## Acceptance integration", status);
        Assert.Contains("- Outcome: `NoTaskBranch`", status);
        Assert.Contains("task/remote-delivery", status);
    }
}
