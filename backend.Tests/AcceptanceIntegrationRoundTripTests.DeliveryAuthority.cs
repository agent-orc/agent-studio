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
    [Fact]
    public async Task AcceptRemoteDelivery_DoesNotMergePendingDelivery()
    {
        Assert.Equal(
            IntegrationStatuses.PendingTag,
            TaskMutationService.NormalizeTagId("integration:pending"));

        var deliverySha = PublishDelivery("delivery.txt", "remote work\n");
        var deps = Build(deliverySha);

        var outcome = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, "main").Code);

        var reviewed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(reviewed);
        Assert.Equal(TaskStates.HumanReview, reviewed!.State);
        Assert.Contains(reviewed.Tags, IntegrationStatuses.IsPendingTag);

        var mergeStep = deps.Pipeline.Read(reviewed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Pending, mergeStep!.Status);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RemoteSimulation_GreenSettledEnvelope_IntegratesBeforeHumanReview_AndAcceptanceIsIdempotent()
    {
        var deliverySha = PublishDelivery("remote-immediate.txt", "remote work\n");
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview);
        var autoReview = deps.Scanner.FindJob(Slug, _watchPath)!;
        var decision = RemoteDeliveryIntegrationPolicy.Decide(
            hasSettledResultEnvelope: true,
            reviewOutcome: "Pass",
            new AgentStudio.TaskServer.Contracts.ReviewPlanDto(
                [new AgentStudio.TaskServer.Contracts.ReviewCommandDto(
                    "verify",
                    "build-tests",
                    "git",
                    ["status", "--short"])],
                ["build-tests"]),
            [new AgentStudio.TaskServer.Contracts.ReviewVerdictDto(
                "build-tests",
                "pass",
                "GatePassed",
                "Remote build and tests passed.")]);
        Assert.True(decision.ShouldIntegrate);

        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            deps.Merge,
            deps.Scanner,
            deps.Provenance,
            deps.Pipeline,
            deps.Timeline,
            AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            deps.Authority);
        var result = await coordinator.EnqueueAsync(new RemoteDeliveryIntegrationRequest(
            Project,
            autoReview.Id,
            autoReview.FolderPath,
            autoReview.WatchPath,
            "develop",
            IntegrationStrategies.DirectMerge,
            PipelineTypes.Task,
            ReviewSubjectStore.Read(autoReview.FolderPath)!.CompletedAtUtc));

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        var integratedBeforeReview = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.AutoReview, integratedBeforeReview.State);
        // AGT-2849: the merge landed in the local develop; the origin push is the
        // next, separately backstopped step, so the honest verdict until then is
        // merged-locally rather than a claim that the delivery is integrated.
        Assert.Equal(
            IntegrationStatuses.MergedLocally,
            Assert.Single(deps.Integration.BuildLookup([integratedBeforeReview]).Values).Status);
        // Integrate-on-delivery records its start as well as its outcome, so the
        // integration span is read from the ledger pair, not from the merge step.
        var ledger = deps.Timeline.ReadAll(integratedBeforeReview.FolderPath);
        var started = Assert.Single(ledger, entry => entry.Kind == TimelineEventKinds.IntegrationStarted);
        var succeeded = Assert.Single(ledger, entry => entry.Kind == TimelineEventKinds.IntegrationSucceeded);
        Assert.Equal(RemoteDeliveryIntegrationCoordinator.PreHumanReviewStage, started.Details!["stage"]);
        Assert.Equal("develop", started.Details["integrationBranch"]);
        Assert.Equal(RemoteDeliveryIntegrationCoordinator.PreHumanReviewStage, succeeded.Details!["stage"]);
        Assert.True(started.Ts <= succeeded.Ts);

        var moved = await deps.Transitions.MoveAsync(
            Slug,
            TaskStates.HumanReview,
            _watchPath,
            suppressProductExecution: true,
            expectedSourceState: TaskStates.AutoReview);
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        var humanReview = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, humanReview.State);
        Assert.Equal(
            IntegrationStatuses.MergedLocally,
            Assert.Single(deps.Integration.BuildLookup([humanReview]).Values).Status);

        var developBeforeAcceptance = Git(_repo, "rev-parse", "develop").Out.Trim();
        var mergeStepBeforeAcceptance = deps.Pipeline.Read(humanReview.FolderPath)!.Steps.Single(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        var accepted = await deps.Transitions.MoveAsync(
            Slug,
            TaskStates.Completed,
            _watchPath);

        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, completed.State);
        Assert.NotNull(completed.CompletionClaim);
        Assert.Equal("pass", completed.CompletionClaim.ContentStatus);
        Assert.Equal("requirement-fit", completed.CompletionClaim.ContentAspect);
        Assert.False(CompletionContentPolicy.NeedsHistoricalReview(completed.CompletionClaim, completed.Mode));
        Assert.Equal(developBeforeAcceptance, Git(_repo, "rev-parse", "develop").Out.Trim());
        var mergeStepAfterAcceptance = deps.Pipeline.Read(completed.FolderPath)!.Steps.Single(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.Equal(mergeStepBeforeAcceptance.Status, mergeStepAfterAcceptance.Status);
        Assert.Equal(mergeStepBeforeAcceptance.Verdict, mergeStepAfterAcceptance.Verdict);
        Assert.Equal(mergeStepBeforeAcceptance.CompletedAt, mergeStepAfterAcceptance.CompletedAt);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task UnresolvedImmediateIntegration_AutomaticallyStartsSteerRoundBeforeHumanReview()
    {
        var deliverySha = PublishDelivery("shared.txt", "delivery version\n");
        RunGit(_repo, "checkout", "-q", "-b", "develop", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "develop version\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "develop edits shared");
        // AGT-2996: the integration lane follows origin, so the conflicting
        // develop commit must be published for the conflict to be real.
        RunGit(_repo, "push", "-q", "origin", "develop");
        RunGit(_repo, "checkout", "-q", "main");
        var deps = Build(
            deliverySha,
            backgroundIntegration: true,
            initialState: TaskStates.AutoReview);
        var autoReview = deps.Scanner.FindJob(Slug, _watchPath)!;
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            deps.Merge,
            deps.Scanner,
            deps.Provenance,
            deps.Pipeline,
            deps.Timeline,
            AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            deps.Authority);
        var reviewedSubject = ReviewSubjectStore.Read(autoReview.FolderPath)!;

        var immediate = await coordinator.EnqueueAsync(new RemoteDeliveryIntegrationRequest(
            Project,
            autoReview.Id,
            autoReview.FolderPath,
            autoReview.WatchPath,
            "develop",
            IntegrationStrategies.DirectMerge,
            PipelineTypes.Task,
            reviewedSubject.CompletedAtUtc));
        Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, immediate.Outcome);
        var queued = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Ready, queued.State);
        Assert.Equal(ContinueModes.Steer, queued.PendingIntent?.Mode);
        Assert.Equal(
            IntegrationAgentRoundService.AttributionAmbiguousReason,
            queued.PendingIntent?.SavedReason);
        Assert.Contains("direct merge", queued.PendingIntent?.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("agent-studio-integration-preparation.json", queued.PendingIntent?.Prompt, StringComparison.Ordinal);
        Assert.Contains("git diff --check", queued.PendingIntent?.Prompt, StringComparison.Ordinal);
        Assert.Contains("shared.txt", queued.PendingIntent?.Prompt, StringComparison.Ordinal);
        Assert.Contains("one-to-one", queued.PendingIntent?.Prompt, StringComparison.OrdinalIgnoreCase);
        var recoveryRound = Assert.Single(
            deps.Timeline.ReadAll(queued.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationRecoveryQueued
                     && entry.Summary.Contains("Automatically started a new agent round", StringComparison.Ordinal));
        Assert.Equal(
            IntegrationRecoveryBudget.DeliveryChainId(reviewedSubject),
            recoveryRound.Details![IntegrationRecoveryBudget.DeliveryChainIdKey]);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task CardinalityAmbiguity_AutomaticallyRequeuesWithSteerNote()
    {
        var deliverySha = PublishDelivery("cardinality.txt", "delivery version\n");
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview);
        var job = deps.Scanner.FindJob(Slug, _watchPath)!;
        var request = new RemoteDeliveryIntegrationRequest(
            Project,
            job.Id,
            job.FolderPath,
            job.WatchPath,
            "develop",
            IntegrationStrategies.DirectMerge,
            PipelineTypes.Task,
            DateTimeOffset.UtcNow);
        var result = MergeIntoIntegrationResult.RequiresAgentRound(
            [],
            "Mechanical rebase changed the delivery commit cardinality; refusing ambiguous SHA attribution.");

        var started = await AgentRounds(deps).TryStartAsync(request, result);

        Assert.True(started.Started, started.Reason);
        var queued = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Ready, queued.State);
        Assert.Equal(ContinueModes.Steer, queued.PendingIntent?.Mode);
        Assert.Contains("agent-studio-integration-preparation.json", queued.PendingIntent?.Prompt, StringComparison.Ordinal);
        Assert.Contains("git diff --check", queued.PendingIntent?.Prompt, StringComparison.Ordinal);
        Assert.Contains("one-to-one", queued.PendingIntent?.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("do not squash, split, drop, or combine", queued.PendingIntent?.Prompt, StringComparison.OrdinalIgnoreCase);
        var queuedLedger = deps.Timeline.ReadAll(queued.FolderPath);
        Assert.Contains(
            "Automatically started a new agent round to preserve unambiguous delivery SHA attribution.",
            queuedLedger.Select(entry => entry.Summary));
        Assert.Contains(
            "Automatic integration recovery",
            File.ReadAllText(Path.Combine(queued.FolderPath, "prompt.md")),
            StringComparison.Ordinal);
        // The requeue names its cause on the lane row itself.
        var laneChange = Assert.Single(queuedLedger, entry => entry.Kind == TimelineEventKinds.LaneChanged);
        Assert.Equal(TaskStates.Ready, laneChange.Details!["to"]);
        Assert.Equal(LaneChangeCauses.IntegrationRecovery, laneChange.Details![LaneChangeCauses.DetailKey]);
        Assert.Equal(
            MergeIntoIntegrationOutcome.AgentRoundRequired.ToString(),
            laneChange.Details![LaneChangeCauses.DetailQualifierKey]);
    }

    [Fact]
    public async Task IntegrationConflict_WithRecoveryBudgetSpent_StaysParkedWithExactReason()
    {
        var deliverySha = PublishDelivery("budget-spent.txt", "delivery version\n");
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview);
        var job = deps.Scanner.FindJob(Slug, _watchPath)!;
        var subject = ReviewSubjectStore.Read(job.FolderPath)!;
        var deliveryChainId = IntegrationRecoveryBudget.DeliveryChainId(subject);
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            deps.Timeline.Append(
                job.FolderPath,
                TimelineEventKinds.IntegrationRecoveryQueued,
                TimelineActors.System,
                $"Automatic integration recovery {attempt}.",
                details: new Dictionary<string, string>
                {
                    ["automatic"] = "true",
                    ["attemptEpoch"] = attempt.ToString(
                        System.Globalization.CultureInfo.InvariantCulture),
                    [IntegrationRecoveryBudget.DeliveryChainIdKey] = deliveryChainId,
                });
        }
        var request = new RemoteDeliveryIntegrationRequest(
            Project,
            job.Id,
            job.FolderPath,
            job.WatchPath,
            "develop",
            IntegrationStrategies.DirectMerge,
            PipelineTypes.Task,
            DateTimeOffset.UtcNow);
        var result = MergeIntoIntegrationResult.RequiresAgentRound(
            ["budget-spent.txt"],
            "Merge into develop conflicted.");

        var started = await AgentRounds(deps).TryStartAsync(request, result);

        Assert.False(started.Started);
        Assert.True(started.BudgetExhausted);
        Assert.Equal(2, started.BudgetUsed);
        Assert.Equal(2, started.BudgetLimit);
        Assert.StartsWith(
            "automatic recovery budget used: 2/2 for this card on develop. Conflicting files: budget-spent.txt.",
            started.Reason);
        Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
    }

    [Fact]
    public async Task Accept_StaleSubjectCannotBypassAttemptCheckWhenOldDeliveryIsAlreadyIntegrated()
    {
        var deliverySha = PublishDelivery("stale.txt", "superseded remote work\n");
        RunGit(_repo, "checkout", "-q", "-b", "develop", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "-m", "integrate stale delivery", deliverySha);
        RunGit(_repo, "checkout", "-q", "main");
        var deps = Build(deliverySha);
        var staleSubject = ReviewSubjectStore.Read(
            Path.Combine(_watchPath, TaskStates.HumanReview, Slug));
        Assert.NotNull(staleSubject);

        var currentRun = deps.Authority.AcquireRun(
            TaskKey,
            "PROJ-FIXTURE",
            staleSubject!.RunAttemptId,
            "local",
            "host-local",
            60,
            "claim-current").RunAttempt;
        Assert.NotNull(currentRun);

        var outcome = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
        Assert.Contains("delivery brief version is missing", outcome.Message);
        Assert.NotEqual(staleSubject.RunAttemptId, currentRun!.AttemptId);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(reviewed);
        Assert.Equal(TaskStates.HumanReview, reviewed!.State);
        Assert.Null(reviewed.Phase);
    }

    /// <summary>
    /// AGT-3076 - AGT-3042 and three siblings were integrated and deployed,
    /// but the rebuilt authority store had lost their RunAttempts. Without an
    /// override the refusal is a 409 that names the missing run attempt, not
    /// the content gaps that are only its symptoms.
    /// </summary>
    [Fact]
    public async Task Accept_RunAttemptLostFromRebuiltAuthorityStore_WithoutOverride_IsRefusedWithTheReason()
    {
        var deliverySha = PublishDelivery("lost-attempt.txt", "integrated before the crash\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var deps = Build(deliverySha, authorityRebuilt: true, guarded: true);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(IntegrationStatuses.Integrated, deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey].Status);

        var refused = await deps.Transitions.MoveAsync(
            Slug, TaskStates.Completed, _watchPath, cause: TimelineActors.Human("operator"));

        Assert.Equal(MoveJobStatus.IntegrationFailed, refused.Status);
        Assert.StartsWith(AcceptanceAttemptLineagePolicy.MissingRunAttemptRefusal, refused.Message);
        Assert.Contains("(2)", refused.Message);
        Assert.Contains("operator override", refused.Message);
        var stillReviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, stillReviewed.State);
        Assert.Null(stillReviewed.CompletionClaim);
        Assert.DoesNotContain(deps.Timeline.ReadAll(stillReviewed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.AcceptedWithoutRunAttempt);
    }

    /// <summary>
    /// AGT-3076 - the same card accepted with a written override completes and
    /// says in its timeline that no run attempt was available, next to the
    /// delivery evidence the acceptance rests on.
    /// </summary>
    [Fact]
    public async Task Accept_RunAttemptLostFromRebuiltAuthorityStore_WithOverride_RecordsDeliveryEvidence()
    {
        var deliverySha = PublishDelivery("lost-attempt-override.txt", "integrated before the crash\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var deps = Build(deliverySha, authorityRebuilt: true, guarded: true);
        const string reason = "Integrated and deployed; the run attempt was lost in the epoch 2 rebuild.";

        var accepted = await deps.Transitions.MoveAsync(
            Slug,
            TaskStates.Completed,
            _watchPath,
            cause: TimelineActors.Human("operator"),
            reason: reason,
            operatorOverride: true);

        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, completed.State);
        Assert.Equal(CompletionClaimBases.OperatorOverride, completed.CompletionClaim?.Basis);
        Assert.Equal(reason, completed.CompletionClaim?.Reason);
        Assert.Equal(deliverySha, completed.CompletionClaim?.ResultSha);
        Assert.Contains("No run attempt was available", completed.CompletionClaim?.Evidence);
        var recorded = Assert.Single(deps.Timeline.ReadAll(completed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.AcceptedWithoutRunAttempt);
        Assert.Contains("No run attempt was available", recorded.Summary);
        Assert.Contains("authority epoch 2", recorded.Summary);
        var details = recorded.Details!;
        Assert.Equal(reason, details["reason"]);
        Assert.Equal("2", details["authorityEpoch"]);
        Assert.Equal(IntegrationStatuses.Integrated, details["integrationStatus"]);
        Assert.Equal(deliverySha, details["resultSha"]);
        Assert.Contains(DeliveryRef, details["deliveryRef"]);
        Assert.Contains(deliverySha, details["commits"]);
        Assert.False(string.IsNullOrWhiteSpace(details["subjectRunAttemptId"]));
    }

    /// <summary>
    /// AGT-3076 - the HTTP contract the operator hit: 409 with a typed code
    /// instead of 500, the card detail says why an override is needed, and
    /// the override is accepted. AGT-3096 - the core-first detail reads the
    /// same gap from <c>/details/overview</c>, not only the legacy detail.
    /// </summary>
    [Fact]
    public async Task AcceptHttp_RunAttemptLostFromRebuiltAuthorityStore_Answers409ThenAcceptsOverride()
    {
        var deliverySha = PublishDelivery("lost-attempt-http.txt", "integrated before the crash\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var deps = Build(deliverySha, authorityRebuilt: true, guarded: true);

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
                        ["DeliveryChain:Guarded"] = "true",
                    });
                });
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.RemoveAll<ProjectSettingsService>();
                    services.AddSingleton(deps.Settings);
                    services.RemoveAll<AttemptAuthorityService>();
                    services.AddSingleton(deps.Authority);
                });
            });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var query = $"?watchPath={Uri.EscapeDataString(_watchPath)}";
        var route = $"/api/tasks/{Slug}/move{query}";

        using (var detail = await client.GetAsync($"/api/tasks/{Slug}{query}").WaitAsync(AsyncTestDeadline))
        {
            Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
            using var body = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
            var gap = body.RootElement.GetProperty("info").GetProperty("acceptanceAttemptGap");
            Assert.Equal(2, gap.GetProperty("authorityEpoch").GetInt64());
            Assert.Equal(deliverySha, gap.GetProperty("resultSha").GetString());
            Assert.StartsWith(AcceptanceAttemptLineagePolicy.MissingRunAttemptRefusal,
                gap.GetProperty("reason").GetString());
        }

        var projectId = factory.Services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>()
            .FindByStorageLocation(_watchPath)!.Id;
        using (var overview = await ReadOverviewAsync(client, projectId))
        {
            var gap = overview.RootElement.GetProperty("data").GetProperty("acceptanceAttemptGap");
            Assert.Equal(2, gap.GetProperty("authorityEpoch").GetInt64());
            Assert.Equal(deliverySha, gap.GetProperty("resultSha").GetString());
            Assert.False(string.IsNullOrWhiteSpace(gap.GetProperty("subjectRunAttemptId").GetString()));
            Assert.StartsWith(AcceptanceAttemptLineagePolicy.MissingRunAttemptRefusal,
                gap.GetProperty("reason").GetString());
        }

        using (var refused = await client.PostAsJsonAsync(route,
                   new { targetState = TaskStates.Completed }).WaitAsync(AsyncTestDeadline))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            using var body = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
            Assert.Equal("run-attempt-missing", body.RootElement.GetProperty("code").GetString());
            Assert.Contains("no run attempt in the current authority epoch",
                body.RootElement.GetProperty("error").GetString());
        }
        var refusedCard = factory.Services.GetRequiredService<TaskScannerService>().FindJob(Slug, _watchPath)!;
        Assert.Contains(factory.Services.GetRequiredService<TimelineLog>().ReadAll(refusedCard.FolderPath),
            entry => entry.Kind == TimelineEventKinds.OwnerMoveRefused
                && entry.Summary.Contains("no run attempt in the current authority epoch"));

        using var accepted = await client.PostAsJsonAsync(route, new
        {
            targetState = TaskStates.Completed,
            operatorOverride = true,
            reason = "Integrated and deployed; the run attempt was lost in the epoch 2 rebuild.",
        }).WaitAsync(AsyncTestDeadline);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var completed = factory.Services.GetRequiredService<TaskScannerService>().FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, completed.State);
        Assert.Contains(factory.Services.GetRequiredService<TimelineLog>().ReadAll(completed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.AcceptedWithoutRunAttempt);
        // An accepted card is no longer in Human Review; the gap is gone.
        using (var overview = await ReadOverviewAsync(client, projectId))
            Assert.Equal(JsonValueKind.Null,
                overview.RootElement.GetProperty("data").GetProperty("acceptanceAttemptGap").ValueKind);
    }

    /// <summary>The core-first overview read; the task index hydrates lazily and answers 202 until then.</summary>
    private static async Task<JsonDocument> ReadOverviewAsync(HttpClient client, string projectId)
    {
        var url = $"/api/tasks/{Slug}/details/overview?project={Uri.EscapeDataString(projectId)}";
        var waited = Stopwatch.StartNew();
        while (true)
        {
            using var response = await client.GetAsync(url).WaitAsync(AsyncTestDeadline);
            if (response.StatusCode == HttpStatusCode.OK)
                return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(response.StatusCode == HttpStatusCode.Accepted && waited.Elapsed < AsyncTestDeadline,
                $"overview answered {(int)response.StatusCode}");
            await Task.Delay(50);
        }
    }

    /// <summary>
    /// AGT-3098 - AGT-2886 and seven siblings: the override acceptance of a
    /// card with a lost run attempt and an unknown delivery brief version came
    /// back two seconds later as <c>delivery-verdict-stale</c>. The delivery
    /// chain reconciler read the card after the lane write and before the
    /// claim write, saw a Completed card without a claim, and reopened it.
    /// Here the reconciler runs inside that window, on the first card update
    /// the acceptance publishes after its lane landed.
    /// </summary>
    [Fact]
    public async Task OverrideAccept_LostRunAttemptAndUnknownBriefVersion_ReconcilerDuringAcceptanceKeepsItCompleted()
    {
        var deliverySha = PublishDelivery("lost-attempt-reconcile.txt", "integrated before the crash\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var deps = Build(deliverySha, authorityRebuilt: true, guarded: true);
        var reconciler = new DeliveryChainReconciler(deps.Scanner, deps.Integration, deps.Transitions,
            deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance);
        var movedDuringAcceptance = new List<int>();
        deps.Notifier.TaskUpdated += _ =>
        {
            if (movedDuringAcceptance.Count > 0
                || deps.Scanner.FindJob(Slug, _watchPath)?.State != TaskStates.Completed) return;
            movedDuringAcceptance.Add(reconciler.RunOnceAsync().GetAwaiter().GetResult());
        };
        const string reason = "Integrated and deployed; the run attempt was lost in the epoch 2 rebuild.";

        var accepted = await deps.Transitions.MoveAsync(
            Slug,
            TaskStates.Completed,
            _watchPath,
            cause: TimelineActors.Human("operator"),
            reason: reason,
            operatorOverride: true);

        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        // The reconciler did run inside the acceptance, and moved nothing.
        Assert.Equal([0], movedDuringAcceptance);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, completed.State);
        Assert.Equal(CompletionClaimBases.OperatorOverride, completed.CompletionClaim?.Basis);
        Assert.Equal(deliverySha, completed.CompletionClaim?.ResultSha);
        var timeline = deps.Timeline.ReadAll(completed.FolderPath);
        Assert.Contains(timeline, entry => entry.Kind == TimelineEventKinds.AcceptedWithoutRunAttempt);
        var contentOverride = Assert.Single(timeline,
            entry => entry.Kind == TimelineEventKinds.CompletionContentOverridden);
        Assert.Equal("unknown", contentOverride.Details!["deliveryBriefVersion"]);

        // A later pass leaves the acceptance alone as well.
        Assert.Equal(0, await reconciler.RunOnceAsync());
        var settled = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, settled.State);
        Assert.DoesNotContain(deps.Timeline.ReadAll(settled.FolderPath), entry =>
            entry.Kind == TimelineEventKinds.LaneChanged
            && entry.Details?.GetValueOrDefault(LaneChangeCauses.DetailKey)
                == LaneChangeCauses.AcceptanceIntegrationFailed);
    }
}
