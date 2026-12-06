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

/// <summary>
/// Integration-before-review regression coverage. Remote deliveries are fenced
/// by <c>logs/review-subject.json</c>; immediate integration consumes that exact
/// ref and SHA, while acceptance validates current lineage, Git ancestry, and
/// exact-tree gate evidence.
/// </summary>
public sealed partial class AcceptanceIntegrationRoundTripTests : IDisposable
{
    // Generous on purpose: several call sites wait on a WebApplicationFactory's
    // first HTTP round trip, which JITs and spins up the whole app in-process.
    // Under CPU contention (e.g. two backend suites running concurrently) that
    // startup alone can eat tens of seconds, so a short fixed budget flakes
    // under load even though the awaited condition is genuinely reached.
    private static readonly TimeSpan AsyncTestDeadline = TimeSpan.FromSeconds(120);
    private const string Project = "Fixture";
    private const string Slug = "remote-delivery";
    private const string TaskKey = "AGT-2227";
    private const string DeliveryRef = "runner/agent-runner-01/AGT-2227";
    // Exact-tree evidence is independent of wall-clock recency in these fixtures.
    private static readonly DateTime VerificationFixtureAtUtc = DateTime.UnixEpoch.AddDays(1);

    private readonly string _tempDir;
    private readonly string _watchPath;
    private readonly string _repo;
    private readonly string _origin;

    public AcceptanceIntegrationRoundTripTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "accept-integration-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_tempDir, "project-store");
        _repo = Path.Combine(_tempDir, "repo");
        _origin = Path.Combine(_tempDir, "origin.git");
        Directory.CreateDirectory(_tempDir);
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(_watchPath, state));
        // No test here simulates a power loss. Card, settings and attempt
        // authority writes stay atomic but skip their fsyncs, a third of the
        // class on a loaded runner (AGT-3567).
        AgentStudio.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();

        // Built once per test process; each test starts from a copy (AGT-3419).
        GitRepositoryTemplate.CopyTo("acceptance-integration:repo-and-origin:v2",
            SeedRepositoryAndOrigin, ("repo", _repo), ("origin.git", _origin));
    }

    private static void SeedRepositoryAndOrigin(string root)
    {
        var repo = Path.Combine(root, "repo");
        var origin = Path.Combine(root, "origin.git");
        RunGit(root, "init", "--bare", "-q", "--initial-branch=main", origin);
        RunGit(root, "init", "-q", "-b", "main", repo);
        RunGit(repo, "config", "user.email", "test@example.com");
        RunGit(repo, "config", "user.name", "test");
        // Commit, merge and fetch here, the product's included, start no
        // automatic maintenance child, and a push ends without the receiving
        // side's gc --auto child (AGT-3567).
        RunGit(repo, "config", "maintenance.auto", "false");
        RunGit(root, $"--git-dir={origin}", "config", "receive.autoGc", "false");
        File.WriteAllText(Path.Combine(repo, "shared.txt"), "base\n");
        RunGit(repo, "add", "-A");
        RunGit(repo, "commit", "-q", "-m", "seed");
        RunGit(repo, "remote", "add", "origin", origin);
        RunGit(repo, "push", "-q", "-u", "origin", "main");
        RunGit(repo, "remote", "set-head", "origin", "main");
        RunGit(repo, "checkout", "-q", "-b", "develop");
        RunGit(repo, "push", "-q", "-u", "origin", "develop");
        RunGit(repo, "checkout", "-q", "main");
        RunGit(repo, "branch", "-D", "develop");
    }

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

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Stale_delivery_verdict_requests_a_fresh_review_and_records_the_handoff()
    {
        var deliverySha = PublishDelivery("stale-handoff.txt", "new delivery\n");
        var deps = Build(deliverySha, guarded: true);
        var previous = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt;
        Assert.NotNull(previous);
        var reviewLifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(deps.Merge, deps.Scanner,
            deps.Provenance, deps.Pipeline, deps.Timeline, AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, deps.Authority);
        var stranding = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            reviewLifecycle, null!, null!, deps.Settings, deps.Pipeline, null!,
            deps.Transitions, null!, null!, null!, null!, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance, coordinator);
        var reconciler = new DeliveryChainReconciler(deps.Scanner, deps.Integration,
            deps.Transitions, deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance,
            stranding: stranding, timeline: deps.Timeline);

        Assert.Equal(1, await reconciler.RunOnceAsync());

        await WaitUntilAsync(() => deps.Timeline.ReadAll(
            deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath)
            .Any(entry => entry.Kind == TimelineEventKinds.DeliveryReviewRequested));

        var returned = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.AutoReview, returned.State);
        var requested = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt;
        Assert.NotNull(requested);
        Assert.NotEqual(previous.AttemptId, requested.AttemptId);
        Assert.Equal(AttemptLifecycleState.Pending, requested.State);
        Assert.Equal(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha,
            GitService.IntegrationLaneRef("develop")).Code);
        var timeline = deps.Timeline.ReadAll(returned.FolderPath).ToArray();
        var integratedAt = Array.FindIndex(timeline, entry => entry.Kind == TimelineEventKinds.IntegrationSucceeded);
        var reviewedAt = Array.FindIndex(timeline, entry => entry.Kind == TimelineEventKinds.DeliveryReviewRequested);
        Assert.True(integratedAt >= 0 && reviewedAt > integratedAt);
        Assert.Contains(deps.Timeline.ReadAll(returned.FolderPath),
            entry => entry.Kind == TimelineEventKinds.DeliveryReviewRequested);

        // A restarted reconciler sees the durable lane change but the review
        // phase prevents a second integration or ReviewAttempt.
        var restarted = new DeliveryChainReconciler(deps.Scanner, deps.Integration,
            deps.Transitions, deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance,
            stranding: stranding, timeline: deps.Timeline);
        Assert.Equal(0, await restarted.RunOnceAsync());
        Assert.Equal(requested.AttemptId,
            deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId);
    }

    /// <summary>
    /// AGT-3621 - newcomer playthrough H5: the delivery chain promoted an
    /// integrated card with a stale-verdict park and its Auto Review phase
    /// `integrating` still set. Nobody accepted it, yet the backstop read the
    /// phase as an interrupted acceptance and moved it to Accepted.
    /// </summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Promotion_waits_for_a_person_and_is_not_accepted_by_the_backstop()
    {
        var deliverySha = PublishDelivery("promotion.txt", "integrated delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var deps = Build(deliverySha, guarded: true, initialState: TaskStates.AutoReview);
        var integrating = deps.Scanner.FindJob(Slug, _watchPath)!;
        deps.Mutations.SetJobPhase(integrating.FolderPath, LifecyclePhases.Integrating);
        var reconciler = new DeliveryChainReconciler(deps.Scanner, deps.Integration,
            deps.Transitions, deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance,
            timeline: deps.Timeline);

        Assert.Equal(1, await reconciler.RunOnceAsync());

        var promoted = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, promoted.State);
        Assert.Null(promoted.Phase);
        Assert.NotNull(promoted.ParkedBlocker);
        Assert.Equal(LaneChangeCauses.Promoted, promoted.ParkedBlocker!.Cause);
        Assert.Equal(DeliveryChainReasons.Integrated, promoted.ParkedBlocker.CauseDetail);
        Assert.Equal(DeliveryChainReconciler.PromotionReason, promoted.ParkedBlocker.Reason);
        Assert.DoesNotContain(deps.Timeline.ReadAll(promoted.FolderPath), entry =>
            entry.Kind == TimelineEventKinds.LaneChanged
            && entry.Details?.GetValueOrDefault(LaneChangeCauses.DetailQualifierKey) == DeliveryChainReasons.VerdictStale);

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner, deps.Settings, deps.Merge, deps.Integration, deps.Mutations, deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance, deps.Transitions, deps.Timeline);
        backstop.RunOnce();

        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
    }

    /// <summary>
    /// AGT-3621 - a card promoted before the fix still carries the phase and the
    /// stale-verdict park. The backstop clears the phase and leaves the verdict
    /// to a person instead of accepting the card.
    /// </summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    public void Backstop_clears_a_promotion_phase_instead_of_accepting_the_card()
    {
        var deliverySha = PublishDelivery("leaked-phase.txt", "integrated delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var deps = Build(deliverySha, guarded: true, initialState: TaskStates.AutoReview);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.HumanReview, _watchPath,
            cause: TimelineActors.System, reason: "delivery-verdict-stale: Integrate the current delivery and repeat review.",
            transitionCause: LaneChangeCauses.AcceptanceIntegrationFailed,
            transitionDetail: DeliveryChainReasons.VerdictStale).Status);
        card = deps.Scanner.FindJob(Slug, _watchPath)!;
        // The pre-fix promotion left this phase behind.
        deps.Mutations.SetJobPhase(card.FolderPath, LifecyclePhases.Integrating);
        Assert.True(AcceptedIntegrationBackstopPolicy.CarriesPromotionPhase(deps.Scanner.FindJob(Slug, _watchPath)!));

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner, deps.Settings, deps.Merge, deps.Integration, deps.Mutations, deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance, deps.Transitions, deps.Timeline);

        Assert.Equal(0, backstop.RunOnce());
        var waiting = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, waiting.State);
        Assert.Null(waiting.Phase);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Stale_delivery_verdict_queues_a_merge_round_when_current_delivery_conflicts()
    {
        var deliverySha = PublishDelivery("shared.txt", "delivery version\n");
        RunGit(_repo, "checkout", "-q", "-b", "develop", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "develop version\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "develop edits shared");
        RunGit(_repo, "push", "-q", "origin", "develop");
        RunGit(_repo, "checkout", "-q", "main");
        var deps = Build(deliverySha, guarded: true);
        var reviewLifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(deps.Merge, deps.Scanner,
            deps.Provenance, deps.Pipeline, deps.Timeline, AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, deps.Authority);
        var stranding = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            reviewLifecycle, null!, null!, deps.Settings, deps.Pipeline, null!,
            deps.Transitions, null!, null!, null!, null!, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance, coordinator);
        var reconciler = new DeliveryChainReconciler(deps.Scanner, deps.Integration,
            deps.Transitions, deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance,
            stranding: stranding, timeline: deps.Timeline);

        Assert.Equal(1, await reconciler.RunOnceAsync());

        // Promotion to Ready precedes the recovery event. Wait for the handoff
        // evidence as well, so the assertion does not race the background turn.
        await WaitUntilAsync(() =>
        {
            var current = deps.Scanner.FindJob(Slug, _watchPath);
            return current?.State == TaskStates.Ready
                && deps.Timeline.ReadAll(current.FolderPath)
                    .Any(entry => entry.Kind == TimelineEventKinds.IntegrationRecoveryQueued);
        });

        var queued = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Ready, queued.State);
        Assert.Equal(ContinueModes.Steer, queued.PendingIntent?.Mode);
        Assert.Contains(deps.Timeline.ReadAll(queued.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationRecoveryQueued);
        Assert.DoesNotContain(deps.Timeline.ReadAll(queued.FolderPath),
            entry => entry.Kind == TimelineEventKinds.DeliveryReviewRequested);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Stale_integration_gate_does_not_delay_another_card_in_the_same_pass()
    {
        var deliverySha = PublishDelivery("blocked-stale.txt", "new delivery\n");
        var gate = new BlockingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 20, string.Empty, "passed", true, false));
        var deps = Build(deliverySha, gateRunner: gate, guarded: true);
        var integratedSha = Git(_repo, "rev-parse", "origin/develop").Out.Trim();
        const string secondId = "already-integrated";
        var secondFolder = Path.Combine(_watchPath, TaskStates.AutoReview, secondId);
        Directory.CreateDirectory(secondFolder);
        File.WriteAllText(Path.Combine(secondFolder, "task.json"), JsonSerializer.Serialize(new
        {
            id = secondId, key = "AGT-INTEGRATED", title = "Already integrated",
            state = TaskStates.AutoReview, order = 2, agent = "codex", mode = TaskModes.Coding,
            phase = LifecyclePhases.Integrating,
            projectName = Project, integrationBranch = "develop", codeActivityDetected = true,
            commit = Commit(integratedSha), commits = new[] { Commit(integratedSha) },
        }));
        deps.Scanner.InvalidateCache();
        var second = deps.Scanner.FindJob(secondId, _watchPath)!;
        Assert.Equal(IntegrationStatuses.Integrated,
            deps.Integration.BuildLookup([second])[second.TaskKey].Status);
        var reviewLifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(deps.Merge, deps.Scanner,
            deps.Provenance, deps.Pipeline, deps.Timeline, AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, deps.Authority);
        var stranding = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            reviewLifecycle, null!, null!, deps.Settings, deps.Pipeline, null!,
            deps.Transitions, null!, null!, null!, null!, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance, coordinator);
        var reconciler = new DeliveryChainReconciler(deps.Scanner, deps.Integration,
            deps.Transitions, deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance,
            stranding: stranding, timeline: deps.Timeline);

        try
        {
            Assert.Equal(2, await reconciler.RunOnceAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            await gate.Entered.WaitAsync(AsyncTestDeadline);
            Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(secondId, _watchPath)!.State);
            Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
            Assert.Equal(0, await reconciler.RunOnceAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        }
        finally { gate.Release(); }
        await WaitUntilAsync(() => deps.Timeline.ReadAll(deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath)
            .Any(entry => entry.Kind == TimelineEventKinds.DeliveryReviewRequested));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Engine_delivery_chain_application_returns_while_stale_integration_gate_is_blocked()
    {
        var deliverySha = PublishDelivery("engine-stale.txt", "new delivery\n");
        var gate = new BlockingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 20, string.Empty, "passed", true, false));
        var deps = Build(deliverySha, gateRunner: gate, guarded: true, engineMode: true);
        var reviewLifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(deps.Merge, deps.Scanner,
            deps.Provenance, deps.Pipeline, deps.Timeline, AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, deps.Authority);
        var stranding = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            reviewLifecycle, null!, null!, deps.Settings, deps.Pipeline, null!,
            deps.Transitions, null!, null!, null!, null!, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance, coordinator);
        var reconciler = new DeliveryChainReconciler(deps.Scanner, deps.Integration,
            deps.Transitions, deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance,
            stranding: stranding, timeline: deps.Timeline);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        var status = deps.Integration.BuildLookup([card])[card.TaskKey];
        var facts = DeliveryChainReconciler.Facts(card, status, false);
        var payload = new AiOperatorDecisionPayload(AiOperatorDeciders.DeliveryChain,
            AiOperatorDecisionGateway.FactsSubjectKey("delivery", card.Id, facts), DeliveryChain: facts);
        var decision = AiOperatorDecisionPolicy.Decide(payload);
        Assert.Equal(AiOperatorEffects.ReturnToAutoReview, decision.Effect);
        var applier = new DeliveryChainTestApplier(reconciler);
        var store = new MonolithOrchestrationStore(Path.Combine(_tempDir, "engine-store"),
            new FakeTimeProvider(), applier);
        var run = store.CreateOperatorDecision(Project, Slug, AiOperatorDeciders.DeliveryChain,
            JsonSerializer.Serialize(payload), payload.SubjectKey, TaskStates.HumanReview,
            "attempt", 1, 1, null);
        var claim = store.Claim(new Contract.OrchestrationClaimRequest("engine_test", "instance",
            [Contract.OrchestrationStage.OperatorDecision]));
        Assert.Equal(run.RunId, claim.Run?.RunId);

        try
        {
            var completed = await store.CompleteAsync(run.RunId,
                new Contract.CompleteOrchestrationStageRequest("engine_test", "instance",
                    claim.Lease!.LeaseId, claim.Lease.Fence,
                    Contract.OrchestrationStage.OperatorDecision, Contract.OrchestrationAction.Continue,
                    JsonSerializer.Serialize(new { operatorDecision = decision }), "engine-write"),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("completed", completed.Status);
            await gate.Entered.WaitAsync(AsyncTestDeadline);
            Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        }
        finally { gate.Release(); }
        await WaitUntilAsync(() => deps.Timeline.ReadAll(deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath)
            .Any(entry => entry.Kind == TimelineEventKinds.DeliveryReviewRequested));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(elapsed.Elapsed < AsyncTestDeadline, "Timed out waiting for the delivery handoff.");
            await Task.Delay(50);
        }
    }

    private sealed class DeliveryChainTestApplier(DeliveryChainReconciler reconciler)
        : IMonolithOrchestrationApplier
    {
        public Task ApplyAsync(MonolithOrchestrationOccurrence occurrence,
            Contract.CompleteOrchestrationStageRequest completion, CancellationToken ct)
            => reconciler.ApplyAsync(new AiOperatorApplication(occurrence.Run.RunId,
                occurrence.Run.ProjectId, occurrence.Run.TaskId, occurrence.ExpectedSourceState,
                completion.IdempotencyKey,
                AiOperatorDecisionGateway.ReadPayload(occurrence.Run.PayloadJson),
                AiOperatorDecisionGateway.ReadDecision(completion.OutputJson),
                occurrence.AuthorityAttemptId, occurrence.AuthorityFence, occurrence.AuthorityEpoch), ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stranding_watchdog_starts_missing_review_in_both_transition_modes(bool engineMode)
    {
        var deliverySha = PublishDelivery("stranded-review.txt", "delivered work\n");
        var clock = VerificationFixtureAtUtc;
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview,
            seedContent: false, engineMode: engineMode, authorityClock: () => clock);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "enteredLaneAt",
            VerificationFixtureAtUtc, NullLogger.Instance));
        deps.Scanner.InvalidateCache();
        var reviewLifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var batches = new BatchGateStore(_tempDir);
        var records = new StallInterventionStore(() => _tempDir);
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var projector = new WatcherActivityProjector(log, deps.Scanner, deps.Configuration,
            NullLogger<WatcherActivityProjector>.Instance);
        var receipts = new StallInterventionReceipts(log, projector, deps.Scanner, deps.Timeline,
            NullLogger<StallInterventionReceipts>.Instance);
        var watchdog = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            reviewLifecycle, batches, null!, deps.Settings, deps.Pipeline,
            new AutoReviewPostProcessingQueue(), deps.Transitions, null!, null!,
            records, receipts, deps.Configuration, NullLogger<AutoReviewStrandingWatchdog>.Instance);

        Assert.Equal(1, await watchdog.RunOnceAsync());
        Assert.Equal(AttemptLifecycleState.Pending,
            deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.State);
        Assert.Contains(records.All(), record => record.Action == AutoReviewStrandingAction.StartStep.ToString());
    }

    [Fact]
    public async Task Stranding_watchdog_schedules_unscheduled_current_delivery_infrastructure_retry_once()
    {
        var clock = VerificationFixtureAtUtc;
        var deliverySha = PublishDelivery("stranded-infra-review.txt", "delivered work\n");
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview,
            seedContent: false, authorityClock: () => clock);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "enteredLaneAt",
            clock.AddMinutes(-90), NullLogger.Instance));
        deps.Scanner.InvalidateCache();
        var run = deps.Authority.GetTaskProjection(TaskKey).CurrentRunAttempt!;
        var created = deps.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            TaskKey, run.RepositoryId, deliverySha, run.AttemptId,
            AttemptAuthorityService.Hash("requirements"), AttemptAuthorityService.Hash("policy"),
            run.EvidenceDigests, "initial-infra-review"));
        Assert.True(created.Accepted);
        var claimed = deps.Authority.ClaimReview(created.AttemptId, "reviewer", "host", 60,
            "claim-infra-review").ReviewAttempt!;
        var settled = deps.Authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence,
                claimed.AuthorityEpoch, "settle-infra-review"),
            deliverySha, ReviewTerminalOutcome.InfrastructureFailure,
            "ToolUnavailable", "Review host lost its toolchain."));
        Assert.True(settled.Accepted);
        clock = VerificationFixtureAtUtc.AddMinutes(45);

        var lifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var records = new StallInterventionStore(() => _tempDir);
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var projector = new WatcherActivityProjector(log, deps.Scanner, deps.Configuration,
            NullLogger<WatcherActivityProjector>.Instance);
        var receipts = new StallInterventionReceipts(log, projector, deps.Scanner, deps.Timeline,
            NullLogger<StallInterventionReceipts>.Instance);
        var watchdog = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            lifecycle, new BatchGateStore(_tempDir), null!, deps.Settings,
            deps.Pipeline, new AutoReviewPostProcessingQueue(), deps.Transitions,
            null!, null!, records, receipts, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance);

        Assert.Equal(1, await watchdog.RunOnceAsync());
        Assert.Equal(0, await watchdog.RunOnceAsync());
        Assert.True(deps.Authority.HasScheduledReviewInfrastructureRetry(claimed.AttemptId));
        Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        var intervention = Assert.Single(records.All());
        Assert.Equal(AutoReviewStrandingAction.StartStep.ToString(), intervention.Action);
        Assert.Contains("ReviewInfra/ToolUnavailable", intervention.Done);
        Assert.Contains("Review host lost its toolchain", intervention.Done);
        Assert.Contains(deps.Timeline.ReadAll(card.FolderPath), entry =>
            entry.Kind == TimelineEventKinds.StallInterventionRecorded
            && entry.Summary.Contains("ReviewInfra/ToolUnavailable"));
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("monolith")]
    [InlineData("engine")]
    [InlineData("engine-with-new-hold")]
    public async Task Stranding_park_receipt_can_recover_the_unchanged_delivery(string route)
    {
        var clock = VerificationFixtureAtUtc;
        var deliverySha = PublishDelivery("stranded-review-retry.txt", "delivered work\n");
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview,
            seedContent: false, authorityClock: () => clock);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "enteredLaneAt",
            clock.AddMinutes(-90), NullLogger.Instance));
        deps.Scanner.InvalidateCache();
        var run = deps.Authority.GetTaskProjection(TaskKey).CurrentRunAttempt!;
        var created = deps.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            TaskKey, run.RepositoryId, deliverySha, run.AttemptId,
            AttemptAuthorityService.Hash("requirements"), AttemptAuthorityService.Hash("policy"),
            run.EvidenceDigests, "initial-failed-review"));
        Assert.True(created.Accepted);
        var claimed = deps.Authority.ClaimReview(created.AttemptId, "reviewer", "host", 60,
            "claim-failed-review").ReviewAttempt!;
        Assert.True(deps.Authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence,
                claimed.AuthorityEpoch, "settle-failed-review"),
            deliverySha, ReviewTerminalOutcome.ProductFailure,
            "ReviewFailed", "Review host failed to finish.")).Accepted);
        clock = VerificationFixtureAtUtc.AddMinutes(45);

        var lifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var records = new StallInterventionStore(() => _tempDir);
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var projector = new WatcherActivityProjector(log, deps.Scanner, deps.Configuration,
            NullLogger<WatcherActivityProjector>.Instance);
        var receipts = new StallInterventionReceipts(log, projector, deps.Scanner, deps.Timeline,
            NullLogger<StallInterventionReceipts>.Instance);
        var escalation = new HumanReviewEscalation(deps.States, deps.Transitions,
            _tempDir, NullLogger.Instance, deps.Scanner);
        var watchdogTime = new FakeTimeProvider(new DateTimeOffset(clock));
        var watchdog = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            lifecycle, new BatchGateStore(_tempDir), null!, deps.Settings,
            deps.Pipeline, new AutoReviewPostProcessingQueue(), deps.Transitions,
            null!, escalation, records, receipts, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance, time: watchdogTime);

        Assert.Equal(1, await watchdog.RunOnceAsync());
        var first = Assert.Single(records.All());
        var parked = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Escalated, parked.State);
        Assert.Equal(HumanReviewEscalationCategories.Environmental,
            parked.ParkedBlocker?.BlockerType);
        Assert.Equal(ParkedBlockerConditionKinds.ReviewRetryAvailable,
            parked.ParkedBlocker?.ConditionKind);
        var recall = new ParkedBlockerProbe(attempts: deps.Authority).Evaluate(
            ParkedBlockerCatalog.ConditionFor(HumanReviewEscalationCategories.AutoReviewStranded),
            new ParkedBlockerContext(TaskKey: TaskKey), clock);
        Assert.Equal(ParkedBlockerStatuses.Recallable, recall.Status);
        Assert.True(first.Undoable);
        Assert.Contains("Last run completed at", parked.ParkedBlocker?.Reason);
        Assert.Contains("Last review ended as ReviewFailed", parked.ParkedBlocker?.Reason);

        if (route != "manual")
        {
            var engine = route.StartsWith("engine", StringComparison.Ordinal);
            if (engine) deps.Configuration["Orchestration:Transitions:OperatorDecision"] = "Engine";
            var services = new ServiceCollection();
            ParkedCardRecallSweep sweep = null!;
            services.AddSingleton<IAiOperatorEffect>(_ => sweep);
            using var provider = services.BuildServiceProvider();
            var applier = new MonolithOrchestrationApplier(deps.Scanner, deps.Transitions, deps.Mutations,
                deps.Timeline, deps.Authority, lifecycle, escalation, null!, null!, null!, deps.Settings,
                null!, null!, null!, watchdogTime, deps.Configuration, provider, log);
            var decisionsPath = Path.Combine(_tempDir, "recall-occurrences");
            var store = new MonolithOrchestrationStore(decisionsPath, watchdogTime, applier);
            sweep = new ParkedCardRecallSweep(deps.Scanner, new ParkedBlockerProbe(attempts: deps.Authority),
                NullLogger<ParkedCardRecallSweep>.Instance, deps.Timeline, clock: watchdogTime,
                reviewRetry: watchdog, attempts: deps.Authority, interventions: records,
                decisions: new AiOperatorDecisionGateway(deps.Configuration, store));
            Assert.True(Assert.Single(sweep.Sweep()).IsRecallable);
            Assert.Equal(TaskStates.Escalated, deps.Scanner.FindJob(Slug, _watchPath)!.State);

            await sweep.RunOnceAsync();
            if (engine)
            {
                await sweep.RunOnceAsync();
                Assert.Equal(TaskStates.Escalated, deps.Scanner.FindJob(Slug, _watchPath)!.State);
                Assert.Equal(claimed.AttemptId, deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId);
                Assert.True(Assert.Single(records.All()).Undoable);

                // A restarted authority can apply the persisted decision.
                var restarted = new MonolithOrchestrationStore(decisionsPath, watchdogTime, applier);
                var pending = Assert.Single(restarted.List(Project, null));
                Assert.Equal("pending", pending.Status);
                var claim = restarted.Claim(new Contract.OrchestrationClaimRequest("engine_test", "instance",
                    [Contract.OrchestrationStage.OperatorDecision]));
                Assert.Equal(pending.RunId, claim.Run?.RunId);
                var decision = await new EngineOperatorLoop().ExecuteAsync(claim.Run!, default);
                Assert.Equal("Act:return-to-auto-review", AiOperatorDecisionGateway.ReadDecision(decision.OutputJson).ReceiptAction);

                if (route == "engine-with-new-hold")
                {
                    var marker = ParkedBlockerMarker.TryRead(parked.FolderPath)!;
                    ParkedBlockerMarker.Write(parked.FolderPath, marker with { NeedsInputFile = "needs-input.md" });
                }

                var completion = new Contract.CompleteOrchestrationStageRequest("engine_test", "instance",
                    claim.Lease!.LeaseId, claim.Lease.Fence, Contract.OrchestrationStage.OperatorDecision,
                    decision.Action, decision.OutputJson, "complete-recall");
                var completed = await restarted.CompleteAsync(pending.RunId, completion, default);
                if (route == "engine-with-new-hold")
                {
                    Assert.Equal("cancelled", completed.Status);
                    Assert.Equal(TaskStates.Escalated, deps.Scanner.FindJob(Slug, _watchPath)!.State);
                    Assert.Equal(claimed.AttemptId, deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId);
                    Assert.True(Assert.Single(records.All()).Undoable);
                    return;
                }
                Assert.Equal("completed", completed.Status);
                Assert.Equal(completed, await restarted.CompleteAsync(pending.RunId, completion, default));
            }

            var resumed = deps.Authority.GetTaskProjection(TaskKey);
            Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
            Assert.Equal(run.AttemptId, resumed.CurrentRunAttempt?.AttemptId);
            Assert.NotEqual(claimed.AttemptId, resumed.CurrentReviewAttempt?.AttemptId);
            Assert.Equal(AttemptLifecycleState.Pending, resumed.CurrentReviewAttempt?.State);

            await sweep.RunOnceAsync();
            Assert.Equal(resumed.CurrentReviewAttempt?.AttemptId,
                deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId);
            Assert.False(Assert.Single(records.All()).Undoable);
            return;
        }

        var undone = await watchdog.UndoParkAsync(first.Id, "operator");
        Assert.True(undone.Undone, undone.Message);
        Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.False((await watchdog.UndoParkAsync(first.Id, "operator")).Undone);

        Assert.Equal(0, await watchdog.RunOnceAsync());
        clock = clock.AddMinutes(31);
        watchdogTime.Advance(TimeSpan.FromMinutes(31));

        // A second visit gets a distinct receipt, then Retry review mints a
        // successor from the same immutable run without a coding attempt.
        card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "enteredLaneAt",
            clock.AddMinutes(-90), NullLogger.Instance));
        deps.Scanner.InvalidateCache();
        Assert.Equal(1, await watchdog.RunOnceAsync());
        var second = records.All().Single(record => record.Id != first.Id);
        var result = await watchdog.RetryParkedReviewAsync(deps.Scanner.FindJob(Slug, _watchPath)!);
        Assert.True(result.Started, result.Reason);
        var projection = deps.Authority.GetTaskProjection(TaskKey);
        Assert.Equal(run.AttemptId, projection.CurrentRunAttempt?.AttemptId);
        Assert.NotEqual(claimed.AttemptId, projection.CurrentReviewAttempt?.AttemptId);
        Assert.Equal(AttemptLifecycleState.Pending, projection.CurrentReviewAttempt?.State);
        Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.False((await watchdog.UndoParkAsync(second.Id, "operator")).Undone);
    }

    [Fact]
    public async Task Stranding_watchdog_requests_new_review_when_passed_review_covers_older_run()
    {
        var deliverySha = PublishDelivery("stranded-new-run.txt", "delivered work\n");
        var clock = VerificationFixtureAtUtc;
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview,
            authorityClock: () => clock);
        var olderReview = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
        Assert.Equal(ReviewTerminalOutcome.Pass, olderReview.Outcome);
        var acquired = deps.Authority.AcquireRun(TaskKey, "PROJ-FIXTURE", null,
            "agent-runner-01", "host-fixture", 60, "new-run-fixture").RunAttempt!;
        var settled = deps.Authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(acquired.AttemptId, acquired.LastFence,
                acquired.AuthorityEpoch, "settle-new-run-fixture"),
            Outcome = "done",
            ResultSha = deliverySha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope("PROJ-FIXTURE",
                acquired.AttemptId, Git(_repo, "rev-parse", $"{deliverySha}^").Out.Trim(),
                deliverySha, $"refs/heads/{DeliveryRef}", null,
                new string('a', 64), RepositoryUrl: _origin),
        });
        Assert.True(settled.Accepted);
        Assert.Equal(olderReview.AttemptId,
            deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId);

        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "enteredLaneAt",
            VerificationFixtureAtUtc, NullLogger.Instance));
        deps.Scanner.InvalidateCache();
        var reviewLifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var records = new StallInterventionStore(() => _tempDir);
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var projector = new WatcherActivityProjector(log, deps.Scanner, deps.Configuration,
            NullLogger<WatcherActivityProjector>.Instance);
        var receipts = new StallInterventionReceipts(log, projector, deps.Scanner, deps.Timeline,
            NullLogger<StallInterventionReceipts>.Instance);
        var watchdog = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            reviewLifecycle, new BatchGateStore(_tempDir), null!, deps.Settings,
            deps.Pipeline, new AutoReviewPostProcessingQueue(), deps.Transitions,
            null!, null!, records, receipts, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance);

        Assert.Equal(1, await watchdog.RunOnceAsync());
        var currentReview = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
        Assert.NotEqual(olderReview.AttemptId, currentReview.AttemptId);
        Assert.Equal(acquired.AttemptId, currentReview.SourceRunAttemptId);
        Assert.Equal(deliverySha, currentReview.Subject.ExpectedResultSha);
        Assert.Contains(records.All(), record => record.Action == AutoReviewStrandingAction.StartStep.ToString());
    }

    /// <summary>
    /// AGT-3740 - AGT-3243 on 10.11.2026: a passed review that ran its own
    /// build and tests sat in Auto Review without a delivery settlement record.
    /// The watchdog re-entered the batch, batch admission refused it with
    /// BuildTestNotDeferred, and the card escalated after 70 minutes on every
    /// lane visit. Its journaled verdicts admit per-task integration, so the
    /// watchdog integrates it with that evidence and never tries the batch.
    /// </summary>
    [Fact]
    public async Task Stranding_watchdog_integrates_a_passed_review_that_ran_its_own_build_tests()
    {
        var deliverySha = PublishDelivery("own-build-tests.txt", "delivered work\n");
        var clock = VerificationFixtureAtUtc;
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview,
            reviewPlan: OwnBuildTestPlan(), reviewVerdicts: OwnBuildTestVerdicts(),
            authorityClock: () => clock);
        var stranding = StrandingFixture(deps);
        Assert.Null(RemoteDeliverySettlementStore.Read(deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath));

        Assert.Equal(1, await stranding.Watchdog.RunOnceAsync());

        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.NotEqual(TaskStates.AutoReview, card.State);
        Assert.NotEqual(TaskStates.Escalated, card.State);
        Assert.Equal(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha,
            GitService.IntegrationLaneRef("develop")).Code);
        var record = Assert.Single(stranding.Records.All());
        Assert.Equal(AutoReviewStrandingAction.IntegratePerTask.ToString(), record.Action);
        Assert.Equal(StallInterventionStatuses.Verified, record.Status);
        Assert.StartsWith("Review ran its own build and tests (Test selection requires the full suite); "
            + "this card goes to per-task integration.", record.Done);
        Assert.DoesNotContain("BuildTestNotDeferred", record.Done);
        Assert.Empty(stranding.Batches.ListPending());
        var route = Assert.Single(stranding.Batches.ListFallbackCauses(Project));
        Assert.Equal(PerTaskFallbackRules.ReviewRanBuildTests, route.Rule);
        Assert.Contains("this card goes to per-task integration", route.Event);
    }

    /// <summary>
    /// AGT-3740: without a journaled report no recorded verdict can admit the
    /// delivery per task. The card gets a re-planned review instead of an
    /// escalation, and the next sweep leaves the card to that review.
    /// </summary>
    [Fact]
    public async Task Stranding_watchdog_replans_a_passed_review_without_a_recorded_verdict()
    {
        var deliverySha = PublishDelivery("own-build-tests-replan.txt", "delivered work\n");
        var clock = VerificationFixtureAtUtc;
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview,
            reviewPlan: OwnBuildTestPlan(), reviewVerdicts: OwnBuildTestVerdicts(),
            authorityClock: () => clock);
        var passed = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
        var folder = deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath;
        File.Delete(RemoteReviewSettlementJournal.PathFor(folder, passed.AttemptId));
        var stranding = StrandingFixture(deps);

        Assert.Equal(1, await stranding.Watchdog.RunOnceAsync());

        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.AutoReview, card.State);
        var replanned = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
        Assert.NotEqual(passed.AttemptId, replanned.AttemptId);
        Assert.Equal(AttemptLifecycleState.Pending, replanned.State);
        Assert.Equal(deliverySha, replanned.Subject.ExpectedResultSha);
        // A fresh plan is sealed for the new review; the old one never deferred.
        Assert.Null(replanned.Subject.Plan);
        var record = Assert.Single(stranding.Records.All());
        Assert.Equal(AutoReviewStrandingAction.IntegratePerTask.ToString(), record.Action);
        Assert.Equal(StallInterventionStatuses.Verified, record.Status);
        Assert.StartsWith("Review ran its own build and tests (Test selection requires the full suite); "
            + "this card goes to a re-planned review.", record.Done);
        Assert.Contains("this card goes to a re-planned review",
            Assert.Single(stranding.Batches.ListFallbackCauses(Project)).Event);

        // The re-planned review owns the card now: no second intervention.
        Assert.Equal(0, await stranding.Watchdog.RunOnceAsync());
        Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.Single(stranding.Records.All());
    }

    /// <summary>
    /// AGT-3740: the batch queue's own refusal names the rule and the route
    /// instead of an empty "Batch admission failed: BuildTestNotDeferred."
    /// </summary>
    [Fact]
    public void Batch_admission_refusal_of_a_review_that_ran_its_own_build_tests_names_the_route()
    {
        Assert.Equal("Review ran its own build and tests (Test selection requires the full suite); "
                + "this card goes to per-task integration.",
            BatchGatePolicy.AdmissionRefusal(BatchExclusionReason.BuildTestNotDeferred,
                OwnBuildTestPlan().BuildTestDeferralDisabledReason));
        Assert.Equal("Review ran its own build and tests (the review plan recorded no batch deferral rule); "
                + "this card goes to per-task integration.",
            BatchGatePolicy.AdmissionRefusal(BatchExclusionReason.BuildTestNotDeferred, null));
        Assert.Equal("Batch admission failed: ReviewNotPassed.",
            BatchGatePolicy.AdmissionRefusal(BatchExclusionReason.ReviewNotPassed, null));
    }

    /// <summary>A sealed plan that kept build and tests in the review, as AGT-3243's did.</summary>
    private static Contract.ReviewPlanDto OwnBuildTestPlan() => new(
        [
            new Contract.ReviewCommandDto("build-tests-1", "build-tests", "dotnet",
                ["build", "agent-taskboard.sln", "--no-restore"]),
            new Contract.ReviewCommandDto("requirement-fit", "requirement-fit", "codex", [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect),
        ],
        ["build-tests", "requirement-fit"],
        BuildTestDeferredToBatch: false,
        BuildTestDeferralDisabledReason: "Test selection requires the full suite.");

    private static Contract.ReviewVerdictDto[] OwnBuildTestVerdicts() =>
    [
        new("build-tests", "pass", "Product", "The six build and test commands passed."),
        new("requirement-fit", "pass", "Product", "The fixture delivery answers its brief."),
    ];

    private StrandingStack StrandingFixture(Deps deps, IEngineDeliveryIntegration? engine = null)
    {
        deps.Settings.SetBatchGate(Project, new BatchGateFormationOptions(
            Enabled: true, DocumentationOnly: false, Scope: "code"));
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "enteredLaneAt",
            VerificationFixtureAtUtc, NullLogger.Instance));
        deps.Scanner.InvalidateCache();
        var coordinator = new RemoteDeliveryIntegrationCoordinator(deps.Merge, deps.Scanner,
            deps.Provenance, deps.Pipeline, deps.Timeline, AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, deps.Authority);
        var escalation = new HumanReviewEscalation(deps.States, deps.Transitions, deps.Configuration,
            NullLogger<HumanReviewEscalation>.Instance, deps.Scanner);
        var resume = new AutoReviewDeliveryResumeService(deps.Scanner, deps.Authority, deps.Integration,
            deps.Settings, coordinator, deps.Transitions, escalation,
            NullLogger<AutoReviewDeliveryResumeService>.Instance, configuration: deps.Configuration);
        var batches = new BatchGateStore(Path.Combine(_tempDir, "batch-gate"));
        var records = new StallInterventionStore(() => _tempDir);
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var projector = new WatcherActivityProjector(log, deps.Scanner, deps.Configuration,
            NullLogger<WatcherActivityProjector>.Instance);
        var receipts = new StallInterventionReceipts(log, projector, deps.Scanner, deps.Timeline,
            NullLogger<StallInterventionReceipts>.Instance);
        var reviewLifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        // No batch pilot: a review that ran its own build and tests must never reach it.
        var watchdog = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            reviewLifecycle, batches, null!, deps.Settings, deps.Pipeline,
            new AutoReviewPostProcessingQueue(), deps.Transitions, resume, escalation,
            records, receipts, deps.Configuration, NullLogger<AutoReviewStrandingWatchdog>.Instance,
            coordinator, engine: engine);
        return new StrandingStack(watchdog, records, batches);
    }

    private sealed record StrandingStack(
        AutoReviewStrandingWatchdog Watchdog, StallInterventionStore Records, BatchGateStore Batches);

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

    /// <summary>
    /// AGT-2793 round 4: proves <c>FinalizeAcceptedTaskAsync</c> actually calls
    /// <see cref="BranchReclaimTriggerService.ReclaimAfterIntegration"/> after a
    /// landed merge. The worker is given a <see cref="GitService"/> pointed at a
    /// path that is never created on disk, so
    /// <see cref="GitBranchRetentionService.ReclaimForTask"/> fails
    /// deterministically on its very first check (no git process, no dependency
    /// on merge/retention-policy state) and logs a warning - an observable,
    /// unambiguous signal that the call site fired. The sibling test below
    /// proves the same setup stays silent on a failed merge.
    /// </summary>
    [Fact]
    public async Task SuccessfulIntegration_TriggersBranchReclaimAfterIntegration()
    {
        var deliverySha = PublishDelivery("wiring-success.txt", "remote work\n");
        var deps = Build(deliverySha, backgroundIntegration: true);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var (brokenGit, branchReclaim, recorder) = BuildBrokenBranchReclaim(deps);

        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!,
            deps.Merge,
            deps.Scanner,
            deps.Mutations,
            deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance,
            deps.Transitions,
            deps.Timeline,
            brokenGit,
            branchReclaim);

        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project,
            Slug,
            reviewed.FolderPath,
            _watchPath,
            "develop",
            IntegrationStrategies.DirectMerge));

        Assert.True(result.Outcome.IsSuccessfulIntegration(), result.Outcome.ToString());
        Assert.Contains(recorder.Entries, e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("Branch reclaim after integration had errors")
            && e.Message.Contains(Project));
    }

    [Fact]
    public async Task FailedIntegration_NeverTriggersBranchReclaim()
    {
        var deliverySha = PublishDelivery("wiring-failure.txt", "fenced work\n");
        var deps = Build(deliverySha, backgroundIntegration: true, writeReviewSubject: false);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        File.WriteAllText(
            Path.Combine(reviewed.FolderPath, "status.md"),
            "# Status\n\n- Result: Success\n");
        var legacyAccept = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, legacyAccept.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var (brokenGit, branchReclaim, recorder) = BuildBrokenBranchReclaim(deps);

        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!,
            deps.Merge,
            deps.Scanner,
            deps.Mutations,
            deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance,
            deps.Transitions,
            deps.Timeline,
            brokenGit,
            branchReclaim);

        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project,
            Slug,
            completed.FolderPath,
            _watchPath,
            "develop",
            IntegrationStrategies.DirectMerge));

        Assert.Equal(MergeIntoIntegrationOutcome.NoTaskBranch, result.Outcome);
        Assert.False(result.Outcome.IsSuccessfulIntegration());
        Assert.Empty(recorder.Entries);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task DivergedLane_CompletedCardFallsBackOnlyWhenDeliveryIsMissing(bool publishDelivery, bool patchEqual)
    {
        var deliverySha = PublishDelivery("guarded-delivery.txt", "reviewed work\n");
        var deps = Build(deliverySha, backgroundIntegration: true);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        File.WriteAllText(Path.Combine(reviewed.FolderPath, "status.md"), "# Status\n\n- Result: Success\n");
        var moved = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, moved.Status);

        RunGit(_repo, "checkout", "-q", "-b", "unpublished", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "unpublished.txt"), "still pending\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "pending delivery");
        RunGit(_repo, "checkout", "-q", "-b", "lane-build", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "-m", "pending merge", "unpublished");
        var laneSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), laneSha);
        RunGit(_repo, "checkout", "-q", "main");
        RunGit(_repo, "branch", "-D", "lane-build");

        RunGit(_repo, "checkout", "-q", "-b", "operator-candidate", "origin/develop");
        if (patchEqual)
            RunGit(_repo, "cherry-pick", deliverySha);
        else if (publishDelivery)
            RunGit(_repo, "merge", "-q", "--no-ff", "-m", "published delivery", deliverySha);
        File.WriteAllText(Path.Combine(_repo, "operator.txt"), "operator change\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "operator candidate");
        RunGit(_repo, "push", "-q", "origin", "operator-candidate:develop");
        RunGit(_repo, "checkout", "-q", "main");

        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        Assert.Equal(_repo, git.ResolveRepoRootForWatchPath(_watchPath));
        Assert.Equal(publishDelivery ? PublishedDeliveryContainment.Contained : PublishedDeliveryContainment.Missing,
            git.CheckPublishedDelivery(_repo, "develop", deliverySha));
        var workerLog = new RecordingLogger<AcceptedIntegrationWorker>();
        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!, deps.Merge, deps.Scanner, deps.Mutations, deps.Provenance,
            workerLog, deps.Transitions, deps.Timeline, git);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(_watchPath, completed.WatchPath);
        Assert.True(AcceptanceIntegrationPolicy.IsIntegrationRequired(completed));
        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project, Slug, completed.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge));

        Assert.Equal(MergeIntoIntegrationOutcome.Error, result.Outcome);
        Assert.Contains("unpublished", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(publishDelivery ? PublishedDeliveryContainment.Contained : PublishedDeliveryContainment.Missing,
            git.CheckPublishedDelivery(_repo, "develop", deliverySha));
        Assert.True(deps.Scanner.FindJob(Slug, _watchPath)!.State
                    == (publishDelivery ? TaskStates.Completed : TaskStates.HumanReview),
            string.Join("\n", workerLog.Snapshot().Select(entry => entry.Message)));
    }

    [Fact]
    public async Task DivergedLane_MergeResolutionMissingFromOrigin_KeepsLaneAndReturnsCompletedCardToReview()
    {
        var ordinarySha = PublishDelivery("ordinary.txt", "published patch\n");
        var baseSha = Git(_repo, "rev-parse", "origin/develop").Out.Trim();
        RunGit(_repo, "checkout", "-q", "-b", "delivery-merge", ordinarySha);
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "delivery side\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "delivery side change");
        var deliverySideSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();

        RunGit(_repo, "checkout", "-q", "-b", "other-side", baseSha);
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "other side\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "other side change");
        var otherSideSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();

        RunGit(_repo, "checkout", "-q", "delivery-merge");
        Assert.NotEqual(0, Git(_repo, "merge", "--no-ff", "other-side").Code);
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "delivery resolution\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "delivery conflict resolution");
        var deliverySha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "--force", "origin", $"{deliverySha}:refs/heads/{DeliveryRef}");

        var deps = Build(deliverySha, backgroundIntegration: true);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        File.WriteAllText(Path.Combine(reviewed.FolderPath, "status.md"), "# Status\n\n- Result: Success\n");
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);

        RunGit(_repo, "checkout", "-q", "-b", "lane-build", baseSha);
        RunGit(_repo, "merge", "-q", "--no-ff", "-m", "lane delivery", deliverySha);
        var laneSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), laneSha);

        RunGit(_repo, "checkout", "-q", "-b", "published-main", baseSha);
        RunGit(_repo, "cherry-pick", ordinarySha);
        RunGit(_repo, "cherry-pick", deliverySideSha);
        RunGit(_repo, "checkout", "-q", "-b", "published-side", baseSha);
        RunGit(_repo, "cherry-pick", otherSideSha);
        RunGit(_repo, "checkout", "-q", "published-main");
        Assert.NotEqual(0, Git(_repo, "merge", "--no-ff", "published-side").Code);
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "published resolution\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "published conflict resolution");
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "checkout", "-q", "main");

        var integrationWorktree = Path.Combine(_tempDir, "integration-worktree");
        RunGit(_repo, "worktree", "add", "-q", "--detach", integrationWorktree, "main");
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        Assert.Equal(PublishedDeliveryContainment.Missing,
            git.CheckPublishedDelivery(_repo, "develop", deliverySha));
        var sync = git.SynchronizeIntegrationBranch(integrationWorktree, "develop");
        Assert.Equal(IntegrationBranchSyncOutcome.Diverged, sync.Outcome);
        Assert.Contains(deliverySha, sync.Error);
        Assert.Equal(laneSha, Git(_repo, "rev-parse", GitService.IntegrationLaneRef("develop")).Out.Trim());

        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!, deps.Merge, deps.Scanner, deps.Mutations, deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance, deps.Transitions, deps.Timeline, git);
        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project, Slug, completed.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge));

        Assert.Equal(MergeIntoIntegrationOutcome.Error, result.Outcome);
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
    }

    /// <summary>
    /// AGT-2793 requirement 2(a): the live pre-Human-Review merge, not the
    /// legacy <see cref="AcceptedIntegrationWorker"/>, is the path every Remote
    /// delivery takes. Same broken-repository signal as above, through the
    /// coordinator's DI constructor. The reclaim runs on the drain after the
    /// result is handed back, so the test waits for the warning.
    /// </summary>
    [Fact]
    public async Task RemoteDeliveryIntegration_LandedMerge_TriggersBranchReclaimAfterIntegration()
    {
        var deliverySha = PublishDelivery("remote-reclaim.txt", "remote work\n");
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview);
        var autoReview = deps.Scanner.FindJob(Slug, _watchPath)!;
        var (brokenGit, branchReclaim, recorder) = BuildBrokenBranchReclaim(deps);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            deps.Merge,
            deps.Scanner,
            deps.Provenance,
            deps.Pipeline,
            deps.Timeline,
            AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            deps.Authority,
            brokenGit,
            branchReclaim);

        var result = await coordinator.EnqueueAsync(new RemoteDeliveryIntegrationRequest(
            Project,
            autoReview.Id,
            autoReview.FolderPath,
            autoReview.WatchPath,
            "develop",
            IntegrationStrategies.DirectMerge,
            PipelineTypes.Task,
            ReviewSubjectStore.Read(autoReview.FolderPath)!.CompletedAtUtc)).WaitAsync(AsyncTestDeadline);

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        await recorder.Logged.WaitAsync(AsyncTestDeadline);
        Assert.Contains(recorder.Snapshot(), e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("Branch reclaim after integration had errors")
            && e.Message.Contains(Project));
    }

    private (GitService BrokenGit, BranchReclaimTriggerService BranchReclaim, RecordingLogger<BranchReclaimTriggerService> Recorder)
        BuildBrokenBranchReclaim(Deps deps)
    {
        var brokenConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = Path.Combine(_tempDir, "not-a-repo"),
            ["WatchPaths:0:RepositoryPath"] = Path.Combine(_tempDir, "not-a-repo"),
        }).Build();
        // GitService.ResolveRepoRootForWatchPath reads the watch-path list off
        // its TaskScannerService's own config, not off the IConfiguration passed
        // here - deps.Scanner still points at the real fixture repo, so this
        // needs its own scanner bound to brokenConfig for the broken RepositoryPath
        // to actually be the one resolved.
        var brokenSummary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, brokenConfig);
        var brokenScanner = new TaskScannerService(brokenConfig, NullLogger<TaskScannerService>.Instance, brokenSummary);
        var brokenGit = new GitService(NullLogger<GitService>.Instance, brokenScanner, brokenConfig);
        var registry = new AgentStudio.Registry.ProjectRegistry(
            brokenConfig, NullLogger<AgentStudio.Registry.ProjectRegistry>.Instance);
        var retention = new GitBranchRetentionService(
            brokenGit, registry, brokenConfig, NullLogger<GitBranchRetentionService>.Instance);
        var recorder = new RecordingLogger<BranchReclaimTriggerService>();
        var branchReclaim = new BranchReclaimTriggerService(retention, brokenConfig, recorder);
        return (brokenGit, branchReclaim, recorder);
    }

    [Fact]
    public async Task OperatorOverride_CompletesWithoutStartingIntegration_AndRecordsAuditReason()
    {
        var deliverySha = PublishDelivery("override.txt", "operator accepted\n");
        var deps = Build(deliverySha, backgroundIntegration: true, seedContent: false);

        var result = await deps.Transitions.MoveAsync(
            Slug,
            TaskStates.Completed,
            _watchPath,
            reason: "Concept outcome has no branch to merge.",
            operatorOverride: true);

        Assert.Equal(MoveJobStatus.Success, result.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(completed);
        Assert.Equal(TaskStates.Completed, completed!.State);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
        var mergeStep = deps.Pipeline.Read(completed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal("operator-override", mergeStep!.Verdict);
        Assert.Contains(
            deps.Timeline.ReadAll(completed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationOverridden
                     && entry.Details?.GetValueOrDefault("outcome") == "OperatorOverride");
        var status = File.ReadAllText(Path.Combine(completed.FolderPath, "status.md"));
        Assert.Contains("- Outcome: `OperatorOverride`", status);
        Assert.Contains("Concept outcome has no branch to merge.", status);
        Assert.Equal(CompletionClaimBases.OperatorOverride, completed.CompletionClaim?.Basis);
        Assert.Equal("Concept outcome has no branch to merge.", completed.CompletionClaim?.Reason);
        Assert.NotNull(completed.CompletionClaim?.CurrentBriefVersion);
        Assert.Contains(deps.Timeline.ReadAll(completed.FolderPath), entry =>
            entry.Kind == TimelineEventKinds.CompletionContentOverridden
            && entry.Details?.GetValueOrDefault("reason") == "Concept outcome has no branch to merge."
            && entry.Details?.ContainsKey("currentBriefVersion") == true
            && entry.Details?.ContainsKey("deliveryBriefVersion") == true);
    }

    /// <summary>
    /// AGT-2817 - the completion contract runs at the lane change, including
    /// the ones the acceptance rail never sees. AGT-2795 was dragged into the
    /// delivered lane while its attributed delivery had failed review and was
    /// never integrated; the rail's own guard
    /// (<c>ValidateIntegratedAcceptance</c>) only covers
    /// <c>5-human-review -> 6-completed</c>, so a drag from any other lane used
    /// to need no proof at all. Now the contract refuses it: the card stays
    /// where it was and records no claim.
    /// </summary>
    [Fact]
    public async Task OperatorMoveToCompleted_FromAnotherLane_IsRefusedByTheContract()
    {
        var deliverySha = PublishDelivery("never-integrated.txt", "abandoned\n");
        var deps = Build(deliverySha, backgroundIntegration: true, initialState: TaskStates.AutoReview);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, "origin/develop").Code);

        var refused = await deps.Transitions.MoveAsync(
            Slug,
            TaskStates.Completed,
            _watchPath,
            cause: TimelineActors.Human("operator"));

        Assert.Equal(MoveJobStatus.IntegrationFailed, refused.Status);
        Assert.Contains("not contained in develop", refused.Message ?? "", StringComparison.Ordinal);
        Assert.Contains("written reason", refused.Message ?? "", StringComparison.Ordinal);
        var stillInReview = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(stillInReview);
        Assert.Equal(TaskStates.AutoReview, stillInReview!.State);
        Assert.Null(stillInReview.CompletionClaim);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
    }

    [Fact]
    public async Task ConceptWithoutContentVerdict_CannotComplete()
    {
        var deliverySha = PublishDelivery("concept-review.txt", "dossier\n");
        var deps = Build(deliverySha, backgroundIntegration: true, mode: TaskModes.Concept, seedContent: false);
        var outcome = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
            cause: TimelineActors.Human("operator"));
        Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
        Assert.Contains("no content verdict", outcome.Message);
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
    }

    [Fact]
    public async Task DeliveryForOlderBrief_CannotComplete()
    {
        var deliverySha = PublishDelivery("older-brief.txt", "old result\n");
        var deps = Build(deliverySha, backgroundIntegration: true, briefVersion: "brief-v1", seedContent: false);
        BriefVersionStore.Record(deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath, "brief v2");
        var outcome = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
            cause: TimelineActors.Human("operator"));
        Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
        Assert.Contains("delivered against brief", outcome.Message);
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.Contains(deps.Timeline.ReadAll(deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath),
            entry => entry.Kind == TimelineEventKinds.CompletionContentRefused
                && entry.Details?.GetValueOrDefault("code") == "completion-content-gap"
                && entry.Details?.GetValueOrDefault("text") == outcome.Message);
    }

    [Fact]
    public async Task ChangedBrief_RequestsOnlyContentReviewForTheSameDeliveryRun()
    {
        var deliverySha = PublishDelivery("content-review.txt", "delivered result\n");
        var deps = Build(deliverySha, backgroundIntegration: true, briefVersion: "brief-v1");
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        BriefVersionStore.Record(card.FolderPath, "brief v2");
        var run = deps.Authority.GetTaskProjection(TaskKey).CurrentRunAttempt!;

        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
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
                    ["DeliveryChain:Guarded"] = "false",
                }));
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
        var response = await client.PostAsJsonAsync(
            $"/api/tasks/{Slug}/content-review?watchPath={Uri.EscapeDataString(_watchPath)}", new { });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var review = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt;
        Assert.NotNull(review);
        Assert.Equal(run.AttemptId, review.SourceRunAttemptId);
        Assert.Equal(new[] { "requirement-fit" }, review.Subject.Plan!.RequiredAspects);
        Assert.All(review.Subject.Plan.Commands, command => Assert.Equal("requirement-fit", command.Aspect));
        Assert.Equal(TaskStates.AutoReview, factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(Slug, _watchPath)!.State);
        Assert.Contains(factory.Services.GetRequiredService<TimelineLog>().ReadAll(
                factory.Services.GetRequiredService<TaskScannerService>().FindJob(Slug, _watchPath)!.FolderPath),
            row => row.Kind == TimelineEventKinds.ContentReviewRequested);
    }

    [Fact]
    public async Task FullScopeReview_RequestsEveryAspectAgainForTheSameDeliveryRun()
    {
        // AGT-3845: a card a non-Stable review host graded offers a fresh
        // review on the current build, not only the brief-fit aspect.
        var deliverySha = PublishDelivery("release-review.txt", "delivered result\n");
        var deps = Build(deliverySha, backgroundIntegration: true, briefVersion: "brief-v1");
        var run = deps.Authority.GetTaskProjection(TaskKey).CurrentRunAttempt!;

        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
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
                    ["DeliveryChain:Guarded"] = "false",
                }));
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
        var response = await client.PostAsJsonAsync(
            $"/api/tasks/{Slug}/content-review?scope=full&watchPath={Uri.EscapeDataString(_watchPath)}", new { });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var review = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt;
        Assert.NotNull(review);
        Assert.Equal(run.AttemptId, review.SourceRunAttemptId);
        Assert.Contains(review.Subject.Plan!.Commands, command => command.Aspect != "requirement-fit");
        Assert.Null(review.Subject.Plan.VerifyReuseFromAttemptIds);
        Assert.Equal(TaskStates.AutoReview, factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(Slug, _watchPath)!.State);
        Assert.Contains(factory.Services.GetRequiredService<TimelineLog>().ReadAll(
                factory.Services.GetRequiredService<TaskScannerService>().FindJob(Slug, _watchPath)!.FolderPath),
            row => row.Kind == TimelineEventKinds.ContentReviewRequested
                && row.Details?.GetValueOrDefault("scope") == "full");
    }

    /// <summary>
    /// Automated moves use the same completion contract and cannot land
    /// without a claim, even when the legacy delivery guard is disabled.
    /// </summary>
    [Fact]
    public async Task AutomatedMoveToCompleted_WithUnintegratedDelivery_IsRefusedWithoutClaim()
    {
        var deliverySha = PublishDelivery("automated.txt", "runner path\n");
        var deps = Build(deliverySha, backgroundIntegration: true, initialState: TaskStates.AutoReview);

        var outcome = await deps.Transitions.MoveAsync(
            Slug,
            TaskStates.Completed,
            _watchPath,
            cause: TimelineActors.Orchestrator);

        Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
        var stillInReview = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.AutoReview, stillInReview.State);
        Assert.Null(stillInReview.CompletionClaim);
    }

    /// <summary>
    /// AGT-2817 - an override is a claim the card carries and shows, so the
    /// boundary refuses it without a written reason before the transition runs.
    /// The identical request with a reason is accepted, which is what makes the
    /// missing reason - and not the lane or the delivery - the cause of the 400.
    /// </summary>
    [Fact]
    public async Task OperatorOverrideWithoutWrittenReason_IsRefusedAtTheHttpBoundary()
    {
        var deliverySha = PublishDelivery("override-boundary.txt", "abandoned\n");
        var deps = Build(deliverySha, backgroundIntegration: true, briefVersion: "brief-v1", seedContent: false);
        BriefVersionStore.Record(deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath, "brief v2");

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
                    services.RemoveAll<ProjectSettingsService>();
                    services.AddSingleton(deps.Settings);
                    services.RemoveAll<AttemptAuthorityService>();
                    services.AddSingleton(deps.Authority);
                });
            });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var route = $"/api/tasks/{Slug}/move?watchPath={Uri.EscapeDataString(_watchPath)}";

        // Both HTTP move verbs must reach the shared content gate.
        foreach (var (verb, url) in new[]
        {
            (HttpMethod.Post, route),
            (HttpMethod.Put, $"/api/tasks/{Slug}/state?watchPath={Uri.EscapeDataString(_watchPath)}"),
        })
        {
            using var request = new HttpRequestMessage(verb, url)
            {
                Content = JsonContent.Create(new { targetState = TaskStates.Completed }),
            };
            using var refusedContent = await client.SendAsync(request).WaitAsync(AsyncTestDeadline);
            Assert.Equal(HttpStatusCode.Conflict, refusedContent.StatusCode);
            var body = await refusedContent.Content.ReadAsStringAsync();
            Assert.Contains("no content verdict", body);
            Assert.Contains("delivered against brief", body);
        }

        foreach (var unusable in new object[]
        {
            new { targetState = TaskStates.Completed, operatorOverride = true },
            new { targetState = TaskStates.Completed, operatorOverride = true, reason = "   " },
            new { targetState = TaskStates.Completed, operatorOverride = true, reason = "no" },
        })
        {
            using var refused = await client.PostAsJsonAsync(route, unusable).WaitAsync(AsyncTestDeadline);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            using var body = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
            Assert.Contains(
                "needs a written reason",
                body.RootElement.GetProperty("error").GetString() ?? "",
                StringComparison.Ordinal);
        }

        var untouched = factory.Services.GetRequiredService<TaskScannerService>().FindJob(Slug, _watchPath);
        Assert.NotNull(untouched);
        Assert.Equal(TaskStates.HumanReview, untouched!.State);
        Assert.Null(untouched.CompletionClaim);

        using var accepted = await client.PostAsJsonAsync(
            route,
            new
            {
                targetState = TaskStates.Completed,
                operatorOverride = true,
                reason = "Delivery failed review and was abandoned; closing the card.",
            }).WaitAsync(AsyncTestDeadline);

        Assert.NotEqual(HttpStatusCode.BadRequest, accepted.StatusCode);
        var claim = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(Slug, _watchPath)?.CompletionClaim;
        Assert.NotNull(claim);
        Assert.Equal(CompletionClaimBases.OperatorOverride, claim!.Basis);
        Assert.Equal("Delivery failed review and was abandoned; closing the card.", claim.Reason);

        using var report = await client.GetAsync(
            "/api/projects/Fixture/completed-lane/content-review-gaps").WaitAsync(AsyncTestDeadline);
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        using var inventory = JsonDocument.Parse(await report.Content.ReadAsStringAsync());
        Assert.Equal(1, inventory.RootElement.GetProperty("count").GetInt32());
        Assert.Equal(TaskKey, inventory.RootElement.GetProperty("rows")[0]
            .GetProperty("taskKey").GetString());
        Assert.Equal(TaskStates.Completed,
            factory.Services.GetRequiredService<TaskScannerService>()
                .FindJob(Slug, _watchPath)!.State);
    }

    [Fact]
    public async Task AcceptRemoteDelivery_UsesConfiguredPullRequestStrategy_AndReturnsToReview()
    {
        var deliverySha = PublishDelivery("pull-request.txt", "review handoff\n");
        var deps = Build(deliverySha, IntegrationStrategies.PullRequest);

        var outcome = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);

        var reviewed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(reviewed);
        Assert.Equal(TaskStates.HumanReview, reviewed!.State);
        Assert.Null(reviewed.Phase);
        Assert.Contains(reviewed.Tags, IntegrationStatuses.IsPendingTag);

        var mergeStep = deps.Pipeline.Read(reviewed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Pending, mergeStep!.Status);

        var integration = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        Assert.Equal(IntegrationStatuses.Pending, integration.Status);
        Assert.DoesNotContain(
            deps.Timeline.ReadAll(reviewed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationFailed);
    }

    [Fact]
    public async Task AcceptRemoteDelivery_WithConflict_LeavesVisibleConflictAndRecoveryHint()
    {
        var deliverySha = PublishDelivery("shared.txt", "delivery version\n");
        RunGit(_repo, "checkout", "-q", "-b", "develop", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "develop version\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "develop edits shared");
        // AGT-2996: the integration lane follows origin, so the conflicting
        // develop commit must be published for the conflict to be real.
        RunGit(_repo, "push", "-q", "origin", "develop");
        var developBefore = Git(_repo, "rev-parse", "develop").Out.Trim();
        var deps = Build(deliverySha);
        var delivery = deps.Scanner.FindJob(Slug, _watchPath)!;
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            deps.Merge,
            deps.Scanner,
            deps.Provenance,
            deps.Pipeline,
            deps.Timeline,
            AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            deps.Authority);
        var immediate = await coordinator.EnqueueAsync(new RemoteDeliveryIntegrationRequest(
            Project,
            Slug,
            delivery.FolderPath,
            _watchPath,
            "develop",
            IntegrationStrategies.DirectMerge,
            PipelineTypes.Task,
            DateTimeOffset.UtcNow));
        Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, immediate.Outcome);

        var outcome = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
        Assert.Equal(developBefore, Git(_repo, "rev-parse", "develop").Out.Trim());
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(reviewed);
        Assert.Equal(TaskStates.HumanReview, reviewed!.State);
        Assert.Null(reviewed.Phase);
        Assert.Contains(
            reviewed.Tags,
            IntegrationStatuses.IsPendingTag);

        var mergeStep = deps.Pipeline.Read(reviewed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Failed, mergeStep!.Status);
        Assert.Equal("agent-round-required", mergeStep.Verdict);
        Assert.Equal(
            AcceptedIntegrationFailureCodes.DeliveryAttributionAmbiguous,
            mergeStep.FailureCode);
        Assert.Contains("shared.txt", mergeStep.VerdictSummary);

        var integration = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        Assert.Equal(IntegrationStatuses.ConflictSkipped, integration.Status);
        Assert.NotNull(integration.Failure?.ConflictReport);
        Assert.Equal(["shared.txt"], integration.Failure!.ConflictReport!.ConflictedFiles);
        Assert.StartsWith(
            "Merge into develop conflicted (direct merge, mechanical merge and rebase fallback all failed)",
            integration.Detail,
            StringComparison.Ordinal);
        Assert.Equal(3, integration.Detail!.Split('\n').Length);
        Assert.Contains("shared.txt", integration.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("hint:", integration.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            deps.Timeline.ReadAll(reviewed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationFailed);
    }

    [Fact]
    public async Task BackgroundAccept_DoesNotQueuePendingIntegration()
    {
        var deliverySha = PublishDelivery("background.txt", "remote work\n");
        var deps = Build(deliverySha, backgroundIntegration: true);

        var outcome = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(reviewed);
        Assert.Equal(TaskStates.HumanReview, reviewed!.State);
        Assert.Null(reviewed.Phase);
        Assert.Contains(reviewed.Tags, IntegrationStatuses.IsPendingTag);
        Assert.DoesNotContain(
            deps.Timeline.ReadAll(reviewed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationPendingWarning);
        Assert.NotNull(deps.AcceptedQueue);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
    }

    [Fact]
    public async Task AcceptOutOfBandIntegratedCard_RequiresVerificationBeforeCompletion()
    {
        var deliverySha = PublishDelivery("out-of-band.txt", "already integrated\n");
        RunGit(_repo, "checkout", "-q", "-b", "develop", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "--no-edit", deliverySha);
        RunGit(_repo, "checkout", "-q", "main");
        var deps = Build(deliverySha, backgroundIntegration: true);

        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var statusBeforeAccept = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        // AGT-2849: the out-of-band merge is local only, so it reads
        // merged-locally; the out-of-band merge still needs exact-tree gate
        // evidence before acceptance can complete the card.
        Assert.Equal(IntegrationStatuses.MergedLocally, statusBeforeAccept.Status);
        Assert.Equal(IntegrationVerificationStates.Unverified, statusBeforeAccept.Verification?.State);

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, accepted.Status);
        var stillReviewed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(stillReviewed);
        Assert.Equal(TaskStates.HumanReview, stillReviewed!.State);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
        var mergeStep = deps.Pipeline.Read(stillReviewed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Pending, mergeStep!.Status);
        Assert.DoesNotContain(
            deps.Timeline.ReadAll(stillReviewed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationSucceeded
                     && entry.Details?.GetValueOrDefault("outcome") == "AlreadyMerged");
    }

    [Fact]
    public async Task AcceptMainOnlyProject_WithoutExplicitIntegrationBranch_DoesNotIntegrate()
    {
        var deliverySha = PublishDelivery("main-only-delivery.txt", "remote work\n");
        RunGit(_repo, "push", "-q", "origin", "--delete", "develop");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(
            deliverySha,
            gateRunner: gate,
            configureIntegrationBranch: false,
            recordedIntegrationBranch: "refs/heads/develop");

        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var before = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        Assert.Equal("main", before.IntegrationBranch);
        Assert.Equal(IntegrationStatuses.Pending, before.Status);

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, accepted.Status);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, "main").Code);
        Assert.Equal(0, gate.Invocations);
        var stillReviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, stillReviewed.State);
        var mergeStep = deps.Pipeline.Read(stillReviewed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Pending, mergeStep!.Status);
    }

    [Fact]
    public async Task AcceptAlreadyIntegratedMainOnlyCard_RequiresVerificationBeforeCompletion()
    {
        var deliverySha = PublishDelivery("main-only-integrated.txt", "already integrated\n");
        RunGit(_repo, "merge", "-q", "--no-ff", "--no-edit", deliverySha);
        RunGit(_repo, "push", "-q", "origin", "--delete", "develop");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(
            deliverySha,
            backgroundIntegration: true,
            gateRunner: gate,
            configureIntegrationBranch: false,
            recordedIntegrationBranch: "refs/heads/develop");

        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var before = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        // AGT-2849: merged into the local main, not pushed.
        Assert.Equal(IntegrationStatuses.MergedLocally, before.Status);
        Assert.Equal("main", before.IntegrationBranch);
        Assert.Equal(IntegrationVerificationStates.Unverified, before.Verification?.State);

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, accepted.Status);
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)?.State);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
        Assert.Equal(0, gate.Invocations);
        var mergeStep = deps.Pipeline.Read(
                deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Pending, mergeStep!.Status);
    }

    [Fact]
    public async Task AcceptOutOfBandIntegratedCard_WithStaleLocalIntegrationBranch_DoesNotFetchOrIntegrate()
    {
        var deliverySha = PublishDelivery("out-of-band-remote.txt", "already on origin\n");
        RunGit(_repo, "branch", "develop", "origin/develop");
        var staleLocalTip = Git(_repo, "rev-parse", "develop").Out.Trim();

        var integrator = Path.Combine(_tempDir, "integrator");
        RunGit(_tempDir, "clone", "-q", _origin, integrator);
        RunGit(integrator, "config", "user.email", "test@example.com");
        RunGit(integrator, "config", "user.name", "test");
        RunGit(integrator, "checkout", "-q", "-b", "develop", "origin/develop");
        RunGit(integrator, "merge", "-q", "--no-ff", "--no-edit", deliverySha);
        RunGit(integrator, "push", "-q", "origin", "develop");
        var remoteTip = Git(integrator, "rev-parse", "develop").Out.Trim();

        Assert.NotEqual(staleLocalTip, remoteTip);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, "origin/develop").Code);

        var gate = new CountingBuildTestGateRunner();
        var deps = Build(
            deliverySha,
            backgroundIntegration: true,
            gateRunner: gate);

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, accepted.Status);
        var stillReviewed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(stillReviewed);
        Assert.Equal(TaskStates.HumanReview, stillReviewed!.State);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
        Assert.Equal(0, gate.Invocations);
        Assert.Equal(staleLocalTip, Git(_repo, "rev-parse", "develop").Out.Trim());
        Assert.NotEqual(remoteTip, Git(_repo, "rev-parse", "origin/develop").Out.Trim());
        var mergeStep = deps.Pipeline.Read(stillReviewed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Pending, mergeStep!.Status);
    }

    [Fact]
    public async Task DivergedLane_SubjectlessLocalDeliveryPublishedToOrigin_StaysCompleted()
    {
        var deliverySha = PublishLocalDelivery("local-published.txt", "local delivery\n");
        var deps = Build(deliverySha, backgroundIntegration: true, writeReviewSubject: false);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Null(ReviewSubjectStore.Read(reviewed.FolderPath));
        var delivery = DeliveryRefResolver.Resolve(Slug, reviewed.FolderPath);
        Assert.Equal(DeliveryRefSource.LocalTaskFallback, delivery.Source);
        Assert.Null(delivery.ExpectedResultSha);
        File.WriteAllText(Path.Combine(reviewed.FolderPath, "status.md"), "# Status\n\n- Result: Success\n");
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);

        RunGit(_repo, "checkout", "-q", "-b", "unpublished", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "unpublished.txt"), "another delivery\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "pending delivery");
        RunGit(_repo, "checkout", "-q", "-b", "lane-build", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "-m", "pending merge", "unpublished");
        var laneSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), laneSha);
        RunGit(_repo, "checkout", "-q", "main");
        RunGit(_repo, "branch", "-D", "lane-build");

        RunGit(_repo, "checkout", "-q", "-b", "operator-candidate", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "-m", "published local delivery", deliverySha);
        RunGit(_repo, "push", "-q", "origin", "operator-candidate:develop");
        RunGit(_repo, "checkout", "-q", "main");

        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        Assert.Equal(PublishedDeliveryContainment.Contained,
            git.CheckPublishedDelivery(_repo, "develop", deliverySha));
        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!, deps.Merge, deps.Scanner, deps.Mutations, deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance, deps.Transitions, deps.Timeline, git);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project, Slug, completed.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge));

        Assert.Equal(AcceptedIntegrationFailureCodes.BranchSyncFailed, result.FailureCode);
        Assert.Equal(TaskStates.Completed, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.Null(ReviewSubjectStore.Read(completed.FolderPath));
    }

    [Fact]
    public async Task Accept_WithDivergedLocalIntegrationBranch_DoesNotSynchronizeOrIntegrate()
    {
        var deliverySha = PublishDelivery("diverged-delivery.txt", "delivery\n");
        RunGit(_repo, "checkout", "-q", "-b", "develop", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "local-integration.txt"), "local\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "chore: local integration work");
        var localTip = Git(_repo, "rev-parse", "develop").Out.Trim();
        RunGit(_repo, "checkout", "-q", "main");

        var integrator = Path.Combine(_tempDir, "diverged-integrator");
        RunGit(_tempDir, "clone", "-q", _origin, integrator);
        RunGit(integrator, "config", "user.email", "test@example.com");
        RunGit(integrator, "config", "user.name", "test");
        RunGit(integrator, "checkout", "-q", "-b", "develop", "origin/develop");
        File.WriteAllText(Path.Combine(integrator, "remote-integration.txt"), "remote\n");
        RunGit(integrator, "add", "-A");
        RunGit(integrator, "commit", "-q", "-m", "chore: remote integration work");
        RunGit(integrator, "push", "-q", "origin", "develop");

        var gate = new CountingBuildTestGateRunner();
        var deps = Build(
            deliverySha,
            backgroundIntegration: true,
            gateRunner: gate);

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, accepted.Status);
        Assert.Contains("Acceptance does not integrate deliveries", accepted.Message, StringComparison.Ordinal);
        var apiResult = TaskEndpointHelpers.MoveResult(accepted);
        Assert.Equal(
            StatusCodes.Status409Conflict,
            Assert.IsAssignableFrom<IStatusCodeHttpResult>(apiResult).StatusCode);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(reviewed);
        Assert.Equal(TaskStates.HumanReview, reviewed!.State);
        Assert.Null(reviewed.Phase);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
        Assert.Equal(0, gate.Invocations);
        Assert.Equal(localTip, Git(_repo, "rev-parse", "develop").Out.Trim());

        var mergeStep = deps.Pipeline.Read(reviewed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Pending, mergeStep!.Status);
        var integration = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        Assert.Equal(IntegrationStatuses.Pending, integration.Status);
        Assert.DoesNotContain(
            deps.Timeline.ReadAll(reviewed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationFailed);
    }

    [Fact]
    public async Task AcceptedIntegrationWorker_Shutdown_DrainsActiveMergeGate()
    {
        var deliverySha = PublishDelivery("worker-drain.txt", "remote work\n");
        var gate = new BlockingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Fail,
            1,
            20,
            "CS0103: the merge does not compile",
            "backend build exit 1",
            true,
            false));
        var deps = Build(
            deliverySha,
            backgroundIntegration: true,
            gateRunner: gate);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        deps.Mutations.SetJobPhase(reviewed.FolderPath, LifecyclePhases.Integrating);
        Assert.True(deps.AcceptedQueue!.Enqueue(new AcceptedIntegrationRequest(
            Project,
            Slug,
            reviewed.FolderPath,
            _watchPath,
            "develop",
            IntegrationStrategies.DirectMerge)));

        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!,
            deps.Merge,
            deps.Scanner,
            deps.Mutations,
            deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance,
            deps.Transitions,
            deps.Timeline);
        await worker.StartAsync(CancellationToken.None);
        await gate.Entered.WaitAsync(AsyncTestDeadline);
        Assert.True(deps.Merge.IsMergeGateBusy);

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
                    });
                });
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.RemoveAll<MergeIntoDevelopRunner>();
                    services.AddSingleton(deps.Merge);
                });
            });
        using var client = factory.CreateClient();
        Assert.Equal("gate-busy", await client.GetStringAsync("/healthz/drain"));

        var stopTask = worker.StopAsync(CancellationToken.None);
        await Task.Delay(100);
        Assert.False(stopTask.IsCompleted);
        Assert.True(deps.Merge.IsMergeGateBusy);

        gate.Release();
        await stopTask.WaitAsync(AsyncTestDeadline);
        Assert.False(deps.Merge.IsMergeGateBusy);
        Assert.Equal("idle", await client.GetStringAsync("/healthz/drain"));

        var completed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(completed);
        Assert.Equal(TaskStates.HumanReview, completed!.State);
        Assert.Null(completed.Phase);
        var mergeStep = deps.Pipeline.Read(completed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Failed, mergeStep!.Status);
        Assert.Equal("gate-failed", mergeStep.Verdict);
        worker.Dispose();
    }

    [Fact]
    public async Task ConflictRecoveryAction_QueuesFocusedSteerRoundOnExistingDelivery()
    {
        var deliverySha = PublishDelivery("shared.txt", "delivery version\n");
        RunGit(_repo, "checkout", "-q", "-b", "develop", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "develop version\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "develop edits shared");
        var deps = Build(deliverySha);

        var conflicted = deps.Scanner.FindJob(Slug, _watchPath)!;
        deps.Pipeline.RecordStep(conflicted.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "conflict",
            VerdictSummary = "Conflicted: shared.txt.",
            Reason = "Merge conflict in one file; merge aborted.",
            FailureCode = AcceptedIntegrationFailureCodes.MergeConflict,
        });

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.IntegrationFailed, accepted.Status);
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)?.State);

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
                    });
                });
                builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
            });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        using var response = await client.PostAsync(
            $"/api/tasks/{Slug}/integration/rebase?watchPath={Uri.EscapeDataString(_watchPath)}",
            content: null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("queued", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(ContinueModes.Steer, body.RootElement.GetProperty("mode").GetString());
        Assert.Equal(DeliveryRef, body.RootElement.GetProperty("deliveryRef").GetString());
        Assert.Equal("develop", body.RootElement.GetProperty("integrationBranch").GetString());

        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, Slug);
        Assert.True(Directory.Exists(readyFolder));
        var intent = JsonSerializer.Deserialize<PendingIntent>(
            File.ReadAllText(Path.Combine(readyFolder, "pending-intent.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(intent);
        Assert.Equal(ContinueModes.Steer, intent!.Mode);
        Assert.Equal(AcceptedIntegrationFailureCodes.MergeConflict, intent.SavedReason);
        Assert.Contains(DeliveryRef, intent.Prompt, StringComparison.Ordinal);
        Assert.Contains("merging 'origin/develop'", intent.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            TimelineEventKinds.IntegrationRecoveryQueued,
            File.ReadAllText(TaskPaths.TimelineLog(readyFolder)));
        using var readyJson = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(readyFolder, "task.json")));
        var supersededCommit = readyJson.RootElement
            .GetProperty("commits")
            .EnumerateArray()
            .Single();
        Assert.Equal(
            TaskCommitSupersession.PendingAttempt,
            supersededCommit.GetProperty("supersededByAttempt").GetString());
    }

    [Fact]
    public async Task SourceNeedsRebaseRecovery_QueuesFocusedSteerRound()
    {
        var deliverySha = PublishDelivery("behind-main.txt", "delivery version\n");
        var deps = Build(deliverySha);
        var job = deps.Scanner.FindJob(Slug, _watchPath)!;
        deps.Pipeline.RecordStep(job.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "error",
            Reason = "Release source 'origin/result' must be rebased onto 'develop' before the full-suite gate.",
            FailureCode = AcceptedIntegrationFailureCodes.SourceNeedsRebase,
        });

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
                    });
                });
                builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
            });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        using var response = await client.PostAsync(
            $"/api/tasks/{Slug}/integration/rebase?watchPath={Uri.EscapeDataString(_watchPath)}",
            content: null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, Slug);
        var intent = JsonSerializer.Deserialize<PendingIntent>(
            File.ReadAllText(Path.Combine(readyFolder, "pending-intent.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(AcceptedIntegrationFailureCodes.SourceNeedsRebase, intent?.SavedReason);
        Assert.Contains("merging 'origin/develop'", intent?.Prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IntegrationTagMutation_NeverExposesTruncatedTaskJsonToConcurrentReader()
    {
        var folder = Path.Combine(_tempDir, "atomic-task-json");
        var path = Path.Combine(folder, "task.json");
        Directory.CreateDirectory(folder);
        File.WriteAllText(path, """{"id":"remote-delivery","tags":[]}""");

        var failures = new ConcurrentQueue<Exception>();
        using var started = new ManualResetEventSlim();
        var firstSuccessfulRead = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var successfulReadAfterWrites = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = true;
        var writesCompleted = false;
        long successfulReads = 0;
        var reader = Task.Run(() =>
        {
            started.Set();
            while (Volatile.Read(ref reading))
            {
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    Assert.Equal(Slug, document.RootElement.GetProperty("id").GetString());
                    Interlocked.Increment(ref successfulReads);
                    firstSuccessfulRead.TrySetResult();
                    if (Volatile.Read(ref writesCompleted))
                        successfulReadAfterWrites.TrySetResult();
                }
                catch (IOException ex) when (IsRetryableFileSharingViolation(ex))
                {
                    // Windows: a plain open that lands on the instant of the
                    // rename-with-replace can be refused with a sharing
                    // violation. That is OS behaviour, not a truncation: the
                    // invariant under test is that a reader that GETS the file
                    // never sees partial JSON, a foreign id, or a missing name.
                    // Only sharing/lock collisions retry; every other
                    // IOException (FileNotFound included) remains a failure.
                }
                catch (Exception ex)
                {
                    failures.Enqueue(ex);
                    if (!firstSuccessfulRead.TrySetException(ex))
                        successfulReadAfterWrites.TrySetException(ex);
                }
                // Consumer cadence: open, read, close, come back a moment later.
                // A reader re-opening the file back-to-back starves the single
                // rename on a saturated CPU and is not a pattern any task.json
                // consumer has.
                Thread.Sleep(1);
            }
        });
        started.Wait();
        try
        {
            await firstSuccessfulRead.Task.WaitAsync(AsyncTestDeadline);

            var tags = Enumerable.Range(0, 2_000).Select(i => $"integration:test-{i:D4}").ToArray();
            for (var i = 0; i < 100; i++)
            {
                TaskJsonFile.UpdateField(
                    folder,
                    "tags",
                    i % 2 == 0 ? tags : new[] { IntegrationStatuses.PendingTag },
                    NullLogger.Instance);
            }

            Volatile.Write(ref writesCompleted, true);
            await successfulReadAfterWrites.Task.WaitAsync(AsyncTestDeadline);
        }
        finally
        {
            Volatile.Write(ref reading, false);
            await reader.WaitAsync(AsyncTestDeadline);
        }

        Assert.Empty(failures);
        Assert.True(Interlocked.Read(ref successfulReads) >= 2);
        using var finalDocument = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(Slug, finalDocument.RootElement.GetProperty("id").GetString());
        Assert.Equal(
            [IntegrationStatuses.PendingTag],
            finalDocument.RootElement.GetProperty("tags")
                .EnumerateArray()
                .Select(tag => tag.GetString()));
    }

    [Fact]
    public async Task PersistedPendingPush_RecoversAutoReviewCard_WithAutoPushNever_AndReleasesBatch()
    {
        var deliverySha = PublishDelivery("pending-push-restart.txt", "approved delivery\n");
        var markerRoot = Path.Combine(_tempDir, "pending-pushes");
        var reservations = new BatchIntegrationReservationService(markerRoot);
        var lostQueue = new IntegrationPushQueue();
        var deps = Build(deliverySha, pushQueue: lostQueue,
            initialState: TaskStates.AutoReview, reservations: reservations);
        var folder = deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath;
        var merged = await deps.Merge.RunAsync(Project, Slug, folder, _watchPath,
            "develop", CancellationToken.None, IntegrationStrategies.DirectMerge,
            PipelineTypes.Task);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, merged.Outcome);
        Assert.True(lostQueue.Reader.TryRead(out _));
        Assert.NotNull(reservations.GetWait(Project));

        var restarted = new BatchIntegrationReservationService(markerRoot);
        var waitingBatch = restarted.AcquireBatchAsync(Project, CancellationToken.None);
        Assert.False(waitingBatch.IsCompleted);
        var recoveredRunner = new MergeIntoDevelopRunner(
            new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration),
            deps.Pipeline, NullLogger<MergeIntoDevelopRunner>.Instance,
            batchReservations: restarted);
        var backstop = new IntegrationPushBackstopHostedService(deps.Scanner,
            deps.Settings, deps.Pipeline, recoveredRunner, deps.Configuration,
            NullLogger<IntegrationPushBackstopHostedService>.Instance,
            reservations: restarted);

        Assert.Equal(1, await backstop.RunOnceAsync());
        using var grant = await waitingBatch.WaitAsync(AsyncTestDeadline);
        Assert.Null(restarted.GetWait(Project));
        Assert.Equal(merged.MergedSha,
            Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim());
        Assert.Equal(PipelineStepStatus.Passed, deps.Pipeline.Read(folder)!.Steps.Last(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId).Status);
    }

    [Fact]
    public async Task IntegrationPushQueue_DroppedByRestart_IsRecoveredFromDurablePipelineFacts()
    {
        var deliverySha = PublishDelivery("restart.txt", "survives restart\n");
        var deps = Build(deliverySha);
        var immediate = await deps.Merge.RunAsync(
            Project,
            Slug,
            deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath,
            _watchPath,
            "develop",
            CancellationToken.None,
            IntegrationStrategies.DirectMerge,
            PipelineTypes.Task);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, immediate.Outcome);
        var mergedCard = deps.Scanner.FindJob(Slug, _watchPath)!;
        var mergedStatus = deps.Integration.BuildLookup([mergedCard])[mergedCard.TaskKey];
        Assert.Equal(IntegrationStatuses.MergedLocally, mergedStatus.Status);
        Assert.Equal(IntegrationVerificationStates.Verified, mergedStatus.Verification?.State);
        Assert.Equal(immediate.MergedSha, mergedStatus.Verification?.Sha);
        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, accepted.Status);

        // AGT-2996: the merge sits on the Studio integration lane until pushed.
        var localDevelop = Git(_repo, "rev-parse", GitService.IntegrationLaneRef("develop")).Out.Trim();
        var remoteBefore = Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim();
        Assert.NotEqual(localDevelop, remoteBefore);

        // Archiving must not erase the durable recovery fact. Production's
        // ScanAllJobs snapshot deliberately omits 7-archive, so the backstop
        // must use the archive-inclusive scanner.
        var archived = deps.States.MoveJob(Slug, TaskStates.Archive, _watchPath);
        Assert.Equal(MoveJobStatus.Success, archived.Status);

        var archivedFolder = deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath;
        var mergeStep = deps.Pipeline.Read(archivedFolder)!.Steps.Single(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.Equal(localDevelop, mergeStep.ApprovedIntegrationSha);

        // A legacy or torn record with no exact approval cannot authorize the
        // backstop to publish whatever happens to be at the lane tip.
        deps.Pipeline.RecordStep(archivedFolder, mergeStep with { ApprovedIntegrationSha = null });
        var recoveredPipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var backstop = new IntegrationPushBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            recoveredPipeline,
            deps.Merge,
            deps.Configuration,
            NullLogger<IntegrationPushBackstopHostedService>.Instance);
        Assert.Equal(0, await backstop.RunOnceAsync());
        Assert.Equal(remoteBefore, Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim());
        deps.Pipeline.RecordStep(archivedFolder, mergeStep);

        // A later, unverified lane commit must not ride along with the earlier
        // card's approval, even when the backstop sees no in-memory busy gate.
        RunGit(_repo, "checkout", "-q", "-b", "unverified-tip", localDevelop);
        File.WriteAllText(Path.Combine(_repo, "unverified.txt"), "not gated\n");
        RunGit(_repo, "add", "unverified.txt");
        RunGit(_repo, "commit", "-q", "-m", "test: unverified lane tip");
        var unverifiedSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), unverifiedSha);
        RunGit(_repo, "checkout", "-q", "main");
        RunGit(_repo, "branch", "-D", "unverified-tip");

        // Simulate a fresh backend process: the in-memory IntegrationPushQueue
        // is gone, but pipeline-execution.json still proves merge=Passed and
        // push=Pending. The startup backstop must re-drive the push.
        var recovered = await backstop.RunOnceAsync();

        Assert.Equal(1, recovered);
        var remoteAfter = Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim();
        Assert.Equal(localDevelop, remoteAfter);
        Assert.NotEqual(unverifiedSha, remoteAfter);
        var pushStep = recoveredPipeline.Read(archivedFolder)!.Steps.Single(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId);
        Assert.Equal(PipelineStepStatus.Passed, pushStep.Status);
        Assert.Equal("pushed", pushStep.Verdict);
    }

    /// <summary>
    /// 17.10.2026 (AGT-3109): the approved merge result never reached the
    /// integration line, and the delivery reached origin/develop through an
    /// operator merge instead. The backstop retried the push every 15 minutes
    /// with <c>sha-not-on-branch</c>. Once origin carries every attributed
    /// delivery commit of the completed card, the push ends as a terminal skip.
    /// </summary>
    [Fact]
    public async Task IntegrationPushBackstop_ApprovedMergeOffTheLine_EndsAsSupersededOnceOriginCarriesTheDelivery()
    {
        var deliverySha = PublishDelivery("superseded-push.txt", "published by an operator merge\n");
        var deps = Build(deliverySha);
        var remoteBefore = Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim();
        var merged = await deps.Merge.RunAsync(
            Project,
            Slug,
            deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath,
            _watchPath,
            "develop",
            CancellationToken.None,
            IntegrationStrategies.DirectMerge,
            PipelineTypes.Task);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, merged.Outcome);
        Assert.Equal(MoveJobStatus.Success,
            (await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath)).Status);
        var folder = deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath;
        var approved = deps.Pipeline.Read(folder)!.Steps.Single(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId).ApprovedIntegrationSha;
        Assert.False(string.IsNullOrWhiteSpace(approved));
        // The approved merge result leaves the integration line, as after a gate rollback.
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), remoteBefore);
        var backstop = new IntegrationPushBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Pipeline,
            deps.Merge,
            deps.Configuration,
            NullLogger<IntegrationPushBackstopHostedService>.Instance,
            new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration));
        PipelineStepExecution PushStep() => deps.Pipeline.Read(folder)!.Steps.Single(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId);

        // Without proof that origin carries the delivery, the push stays a failure to retry.
        Assert.Equal(0, await backstop.RunOnceAsync());
        Assert.Equal(PipelineStepStatus.Failed, PushStep().Status);

        // An operator merges the delivery under another merge commit.
        RunGit(_repo, "checkout", "-q", "--detach", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "-m", "Operator merge of the remote delivery", deliverySha);
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        RunGit(_repo, "checkout", "-q", "main");
        var operatorMerge = Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim();
        Assert.NotEqual(approved, operatorMerge);

        Assert.Equal(0, await backstop.RunOnceAsync());
        var skipped = PushStep();
        Assert.Equal(PipelineStepStatus.Skipped, skipped.Status);
        Assert.Equal("superseded", skipped.Verdict);
        Assert.Contains("Terminal superseded", skipped.Reason);
        Assert.Contains(approved!, skipped.Reason);
        Assert.Equal(operatorMerge, Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim());

        // The terminal skip ends the retries.
        Assert.Equal(0, await backstop.RunOnceAsync());
        Assert.Equal(skipped.CompletedAt, PushStep().CompletedAt);
    }

    [Fact]
    public void AcceptanceMerge_InterruptedByRestart_IsRecoveredFromCompletedLane()
    {
        var deliverySha = PublishDelivery("accept-restart.txt", "durable lane move\n");
        var deps = Build(deliverySha);

        // Simulate a process that durably moved the lane but stopped before
        // TaskTransitionService could run its post-move merge side effect.
        var moved = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Merge,
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance);
        var recovered = backstop.RunOnce();

        Assert.Equal(1, recovered);
        Assert.Equal(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);
        var completed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(completed);
        Assert.DoesNotContain(
            completed!.Tags,
            IntegrationStatuses.IsPendingTag);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void AcceptedAlert_ExternalRecordAppendConvergesOnNextRefreshDespiteStaleBoardCache()
    {
        var deliverySha = PublishDelivery("alert-refresh.txt", "stalled acceptance\n");
        var deps = Build(deliverySha);
        Assert.Equal(
            MoveJobStatus.Success,
            deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var acceptedAt = DateTime.UtcNow.AddMinutes(-45);
        deps.Timeline.Append(completed.FolderPath, new TimelineEvent
        {
            Kind = TimelineEventKinds.IntegrationStarted,
            Actor = TimelineActors.System,
            Summary = "Acceptance integration started.",
            Ts = acceptedAt,
        });

        var cache = new TaskIndexCache(
            deps.Scanner,
            NullLogger<TaskIndexCache>.Instance,
            deps.Configuration);
        deps.Scanner.SetIndexCache(cache);
        Assert.Null(TaskIntegrationRecordDetector.LatestVerification(
            Assert.Single(deps.Scanner.ScanAllAutomationJobsWithArchive())));
        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Merge,
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            timeline: deps.Timeline,
            pipelineLog: deps.Pipeline);
        Assert.Equal(1, backstop.RefreshAlert(DateTime.UtcNow).StalledTaskCount);

        TaskJsonFile.UpdateFieldOrThrow(
            completed.FolderPath,
            "integrationRecords",
            new[]
            {
                new TaskIntegrationRecord
                {
                    Id = "operator-legacy-backfill-v1",
                    Version = 1,
                    Classification = IntegrationRecordClasses.NoAttributionLegacy,
                    RecordedAtUtc = DateTime.UtcNow,
                    AcceptedAtUtc = acceptedAt,
                    Evidence = "Legacy card predates commit attribution and has no surviving delivery evidence.",
                },
            });
        Assert.Null(TaskIntegrationRecordDetector.LatestVerification(
            Assert.Single(deps.Scanner.ScanAllAutomationJobsWithArchive())));

        var refreshed = backstop.RefreshAlert(DateTime.UtcNow.AddMinutes(15));

        Assert.False(refreshed.Active);
        Assert.Equal(0, refreshed.StalledTaskCount);
    }

    [Fact]
    public void LegacyTransactionalAcceptance_InterruptedByRestart_ResumesFromIntegratingReview()
    {
        var deliverySha = PublishDelivery("transactional-restart.txt", "durable integrating phase\n");
        var deps = Build(deliverySha, backgroundIntegration: true);
        var initial = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.False(File.Exists(Path.Combine(initial.FolderPath, "status.md")));

        deps.Mutations.SetJobPhase(initial.FolderPath, LifecyclePhases.Integrating);
        var integrating = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(integrating);
        Assert.Equal(TaskStates.HumanReview, integrating!.State);
        Assert.Equal(LifecyclePhases.Integrating, integrating.Phase);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);

        // Simulate a restart that drops the volatile queue item. The durable
        // Human Review + integrating phase is the transaction recovery record.
        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Merge,
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions,
            deps.Timeline);
        var recovered = backstop.RunOnce();

        Assert.Equal(1, recovered);
        Assert.Equal(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);
        var completed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(completed);
        Assert.Equal(TaskStates.Completed, completed!.State);
        Assert.Null(completed.Phase);
        Assert.DoesNotContain(completed.Tags, IntegrationStatuses.IsPendingTag);
        Assert.Contains(
            deps.Timeline.ReadAll(completed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationSucceeded);
        var status = File.ReadAllText(Path.Combine(completed.FolderPath, "status.md"));
        Assert.Contains("<!-- agent-studio:result-scaffold -->", status);
        Assert.Contains("- Result: Success", status);
        Assert.Contains("- Integration: `merged-locally`", status);
    }

    [Fact]
    public void AcceptanceMerge_PassedStepWithoutGitPresence_IsRevalidated()
    {
        var deliverySha = PublishDelivery("lying-step.txt", "git truth wins\n");
        var deps = Build(deliverySha);

        var moved = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        var completedBefore = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(completedBefore);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);

        // Reproduce the status contradiction from AGT-2424: the pipeline says
        // Passed while the reviewed ResultSha is not reachable from develop.
        deps.Pipeline.RecordStep(completedBefore!.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Passed,
            StartedAt = DateTime.UtcNow.AddSeconds(-1),
            CompletedAt = DateTime.UtcNow,
            Verdict = "merged",
            Reason = "stale success fixture",
        });

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Merge,
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance);
        var recovered = backstop.RunOnce();

        Assert.Equal(1, recovered);
        Assert.Equal(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);
        Assert.DoesNotContain(
            deps.Scanner.FindJob(Slug, _watchPath)!.Tags,
            IntegrationStatuses.IsPendingTag);
    }

    [Fact]
    public void AcceptanceMerge_LocalDeliveryWithoutReviewSubject_IsRecoveredFromCompletedLane()
    {
        var deliverySha = PublishLocalDelivery("local-restart.txt", "local delivery\n");
        var deps = Build(deliverySha, writeReviewSubject: false);

        var moved = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Merge,
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance);
        var recovered = backstop.RunOnce();

        Assert.Equal(1, recovered);
        Assert.Equal(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);
        Assert.Null(ReviewSubjectStore.Read(
            deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath));
    }

    [Fact]
    public async Task AcceptanceMerge_LandedBeforeRestart_RecoversMissingRecordAndPush()
    {
        var deliverySha = PublishDelivery("merge-record-restart.txt", "local merge survived\n");
        var deps = Build(deliverySha);

        // Simulate the narrower crash window: the lane move and local git merge
        // landed, but the process stopped before MergeIntoDevelopRunner recorded
        // the durable merge step or enqueued the integration push.
        var moved = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        // AGT-2996: integration merges land on the Studio-owned lane, never on
        // the checkout's develop, so the crash leaves the merge on the lane.
        RunGit(_repo, "checkout", "-q", "-b", "crash-merge", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "--no-edit", deliverySha);
        var localDevelop = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), localDevelop);
        RunGit(_repo, "checkout", "-q", "main");
        RunGit(_repo, "branch", "-D", "crash-merge");
        var remoteBefore = Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim();
        Assert.NotEqual(localDevelop, remoteBefore);
        var pendingMerge = deps.Pipeline.Read(Path.Combine(_watchPath, TaskStates.Completed, Slug))?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(pendingMerge);
        Assert.Equal(PipelineStepStatus.Pending, pendingMerge!.Status);

        var mergeBackstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Merge,
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance);
        var recoveredMerges = mergeBackstop.RunOnce();

        Assert.Equal(0, recoveredMerges);
        var completed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(completed);
        var mergeStep = deps.Pipeline.Read(completed!.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Passed, mergeStep!.Status);
        Assert.Equal("already-merged", mergeStep.Verdict);

        var pushBackstop = new IntegrationPushBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Pipeline,
            deps.Merge,
            deps.Configuration,
            NullLogger<IntegrationPushBackstopHostedService>.Instance);
        var recoveredPushes = await pushBackstop.RunOnceAsync();

        Assert.Equal(1, recoveredPushes);
        var remoteAfter = Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim();
        Assert.Equal(localDevelop, remoteAfter);
        Assert.DoesNotContain(
            deps.Scanner.FindJob(Slug, _watchPath)!.Tags,
            IntegrationStatuses.IsPendingTag);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task AcceptanceMerge_LandedBeforeGateVerdict_BackstopWaitsForExactGateBeforePassingOrPush()
    {
        var deliverySha = PublishDelivery("merge-gate-restart.txt", "merge survived before gate verdict\n");
        var gate = new BlockingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok,
            0,
            20,
            string.Empty,
            "recovery gate passed",
            true,
            false));
        var pushQueue = new IntegrationPushQueue();
        var deps = Build(deliverySha, gateRunner: gate, pushQueue: pushQueue);

        // Simulate a hard process death after the merge commit exists but before
        // the exact-SHA gate verdict, pipeline step, and push request are durable.
        var moved = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        // AGT-2996: integration merges land on the Studio-owned lane, never on
        // the checkout's develop, so the crash leaves the merge on the lane.
        RunGit(_repo, "checkout", "-q", "-b", "crash-merge", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "--no-edit", deliverySha);
        var localDevelop = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), localDevelop);
        RunGit(_repo, "checkout", "-q", "main");
        RunGit(_repo, "branch", "-D", "crash-merge");
        var remoteBefore = Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim();
        Assert.NotEqual(localDevelop, remoteBefore);

        var mergeBackstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Merge,
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance);
        var recovery = Task.Run(() => mergeBackstop.RunOnce());

        await gate.Entered.WaitAsync(AsyncTestDeadline);
        Assert.NotNull(gate.Request);
        Assert.Equal(localDevelop, gate.Request!.ExpectedSha);

        var pending = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(pending);
        Assert.Contains(pending!.Tags, IntegrationStatuses.IsPendingTag);
        var pendingMerge = deps.Pipeline.Read(pending.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(pendingMerge);
        Assert.Equal(PipelineStepStatus.Pending, pendingMerge!.Status);
        Assert.False(pushQueue.Reader.TryRead(out _));

        var pushBackstop = new IntegrationPushBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Pipeline,
            deps.Merge,
            deps.Configuration,
            NullLogger<IntegrationPushBackstopHostedService>.Instance);
        Assert.Equal(0, await pushBackstop.RunOnceAsync());
        Assert.Equal(remoteBefore, Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim());

        gate.Release();
        Assert.Equal(0, await recovery.WaitAsync(AsyncTestDeadline));

        var completed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(completed);
        var passedMerge = deps.Pipeline.Read(completed!.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(passedMerge);
        Assert.Equal(PipelineStepStatus.Passed, passedMerge!.Status);
        Assert.Equal("already-merged", passedMerge.Verdict);
        Assert.True(pushQueue.Reader.TryRead(out var pushRequest));
        Assert.Equal(localDevelop, pushRequest!.ApprovedSha);

        Assert.Equal(1, await pushBackstop.RunOnceAsync());
        Assert.Equal(localDevelop, Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "MachineBound")]
    public async Task Late_merge_gate_failure_after_completion_is_superseded(bool queueTimeout)
    {
        var deliverySha = PublishDelivery("late-gate.txt", "delivery\n");
        var gate = new BlockingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Fail, queueTimeout ? null : 1, 20,
            queueTimeout ? "machine gate queue budget exceeded" : "dotnet test failed",
            queueTimeout ? "queue timeout" : "test failure", false, false)
        {
            FailureKind = queueTimeout ? BuildTestGateFailureKind.Timeout : BuildTestGateFailureKind.Code,
        });
        var deps = Build(deliverySha, gateRunner: gate, initialState: TaskStates.AutoReview);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        var clock = new FakeTimeProvider(new DateTimeOffset(VerificationFixtureAtUtc));
        var running = VerifyingRunner(deps, gate, clock).RunAsync(Project, Slug, card.FolderPath, _watchPath,
            "develop", CancellationToken.None);
        await gate.Entered.WaitAsync(AsyncTestDeadline);

        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.HumanReview, _watchPath).Status);
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);
        gate.Release();
        var result = await running.WaitAsync(AsyncTestDeadline);

        Assert.True(result.FailureCode == AcceptedIntegrationFailureCodes.StaleAttempt,
            $"Outcome={result.Outcome}; FailureCode={result.FailureCode ?? "none"}; Error={result.Error}");
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, completed.State);
        var receipt = Assert.Single(deps.Timeline.ReadAll(completed.FolderPath),
            item => item.Kind == "gate-result-superseded");
        Assert.Equal("Fail", receipt.Details!["verdict"]);
    }

    [Fact]
    public async Task Reconciler_pass_cancels_a_running_gate_of_an_integrated_card_without_a_tombstone()
    {
        var deliverySha = PublishDelivery("reconciler-gate.txt", "integrated delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var deps = Build(deliverySha, guarded: true);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(IntegrationStatuses.Integrated, deps.Integration.BuildLookup([card])[card.TaskKey].Status);
        var registry = new TaskGateCancellationRegistry();
        var reconciler = new DeliveryChainReconciler(deps.Scanner, deps.Integration, deps.Transitions,
            deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance, gateCancellation: registry);

        using var runningGate = new CancellationTokenSource();
        using (registry.Register(card.ProjectName, Slug, runningGate))
        {
            await reconciler.RunOnceAsync().WaitAsync(AsyncTestDeadline);
            Assert.True(runningGate.IsCancellationRequested);
        }

        Assert.False(registry.HasCompletionTombstone(card.ProjectName, Slug));
        using var fixRoundGate = new CancellationTokenSource();
        using (registry.Register(card.ProjectName, Slug, fixRoundGate))
            Assert.False(fixRoundGate.IsCancellationRequested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Worker_keeps_a_completed_card_after_a_gate_failure_only_with_guarded_delivery(bool guarded)
    {
        var deliverySha = PublishDelivery("unguarded-gate.txt", "unpublished delivery\n");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "2 tests failed");
        var deps = Build(deliverySha, backgroundIntegration: true, gateRunner: gate, guarded: guarded);
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var worker = new AcceptedIntegrationWorker(deps.AcceptedQueue!, VerifyingRunner(deps, gate),
            deps.Scanner, deps.Mutations, deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance, deps.Transitions, deps.Timeline,
            new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration),
            timeProvider: new FakeTimeProvider(new DateTimeOffset(VerificationFixtureAtUtc)),
            configuration: deps.Configuration);

        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project, Slug, completed.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge))
            .WaitAsync(AsyncTestDeadline);

        Assert.False(result.Outcome.IsSuccessfulIntegration(), result.Error);
        Assert.Equal(guarded ? TaskStates.Completed : TaskStates.HumanReview,
            deps.Scanner.FindJob(Slug, _watchPath)!.State);
    }

    /// <summary>
    /// AGT-3002 - replay of the 2026-09-28 incident. An operator script pushed
    /// develop carrying a delivery whose only gate had failed, and the lane
    /// completed the card as AlreadyMerged. Containment alone never completes
    /// it. AGT-3103: origin/develop already carries the delivery, so the
    /// backstop's re-drive is a no-op integration. It runs no gate, records
    /// integrated-unverified with the containment SHA, and returns the card to
    /// Human Review. Plain acceptance is refused; an operator override is not.
    /// The unpublished-lane gate and its cause card are covered by
    /// <see cref="ContainedDeliveryCauseCardTests"/>.
    /// </summary>
    [Fact]
    public async Task Backstop_CompletedAlreadyMergedWithoutGateEvidence_ReturnsToReviewUnverifiedWithoutAGate()
    {
        var deliverySha = PublishDelivery("ungated.txt", "pushed by an operator script\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "2 tests failed on the pushed tree");
        var deps = Build(deliverySha, gateRunner: gate);
        var completed = CompleteAsAlreadyMergedWithoutEvidence(deps);
        var before = deps.Integration.BuildLookup([completed])[completed.TaskKey];
        Assert.True(IntegrationStatuses.IsMerged(before.Status));
        Assert.Equal(IntegrationVerificationStates.Unverified, before.Verification?.State);
        Assert.False(IntegrationVerificationStates.PermitsCompletion(before.Verification));
        Assert.Equal(deliverySha, before.Verification?.Sha);
        Assert.Equal(AcceptedIntegrationRecoveryAction.Retry,
            deps.Integration.ResolveAcceptedIntegrationRecovery(completed, before).Action);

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
            deps.Pipeline,
            git: new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration));

        Assert.Equal(0, backstop.RunOnce());

        Assert.Equal(0, gate.Invocations);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, reviewed.State);
        var verification = IntegrationVerificationStore.Read(reviewed.FolderPath);
        Assert.NotNull(verification);
        Assert.Equal(IntegrationVerificationStates.Unverified, verification!.State);
        Assert.Equal(deliverySha, verification.Sha);
        Assert.Equal(deliverySha, verification.ContainmentSha);
        Assert.Equal(IntegrationVerificationEvidence.None, verification.Evidence);
        Assert.Null(verification.GateVerdict);
        Assert.False(verification.GateFailed);
        var step = deps.Pipeline.Read(reviewed.FolderPath)!.Steps.Last(
            item => item.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.Equal("already-merged", step.Verdict);
        Assert.Contains($"Containment proven by {deliverySha[..7]}", step.Reason);
        Assert.Contains("integrated-unverified", step.Reason);
        Assert.Contains(
            deps.Timeline.ReadAll(reviewed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationVerificationRecorded
                     && entry.Details?.GetValueOrDefault("state") == IntegrationVerificationStates.Unverified
                     && entry.Details?.GetValueOrDefault("containmentSha") == deliverySha);

        var projected = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        Assert.True(IntegrationStatuses.IsMerged(projected.Status));
        Assert.Equal(IntegrationVerificationStates.Unverified, projected.Verification?.State);
        Assert.False(projected.Verification!.GateFailed);

        // Back in Human Review the card is no longer a recovery candidate.
        backstop.RunOnce();
        Assert.Equal(0, gate.Invocations);
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);

        var refused = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.IntegrationFailed, refused.Status);
        Assert.Contains("An owner can record a verification", refused.Message);
        var overridden = await deps.Transitions.MoveAsync(
            Slug,
            TaskStates.Completed,
            _watchPath,
            reason: "Operator repaired develop by hand and takes responsibility for the tree.",
            operatorOverride: true);
        Assert.Equal(MoveJobStatus.Success, overridden.Status);
    }

    /// <summary>
    /// AGT-3103 - the accepted-integration worker never completes a no-op
    /// integration that is still integrated-unverified. It returns the card to
    /// Human Review with the missing verification as the named outcome.
    /// </summary>
    [Fact]
    public async Task Worker_NoOpIntegrationWithoutGateEvidence_DoesNotCompleteTheCard()
    {
        var deliverySha = PublishDelivery("worker-unverified.txt", "pushed before the review settled\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "must not run");
        var deps = Build(deliverySha, backgroundIntegration: true, gateRunner: gate);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        File.WriteAllText(Path.Combine(reviewed.FolderPath, "status.md"), "# Status\n\n- Result: Success\n");
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!,
            VerifyingRunner(deps, gate),
            deps.Scanner,
            deps.Mutations,
            deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance,
            deps.Transitions,
            deps.Timeline,
            git);

        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project,
            Slug,
            completed.FolderPath,
            _watchPath,
            "develop",
            IntegrationStrategies.DirectMerge));

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, result.Outcome);
        Assert.True(result.VerificationPending);
        Assert.Equal(deliverySha, result.ContainmentSha);
        Assert.Equal(0, gate.Invocations);
        var returned = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, returned.State);
        Assert.Contains(
            $"- Outcome: `{MergeIntoDevelopRunner.IntegrationUnverifiedFailureCode}`",
            File.ReadAllText(Path.Combine(returned.FolderPath, "status.md")));
    }

    [Fact]
    public void Backstop_CompletedAlreadyMergedWithStaleVerifiedRecord_StaysUnverifiedWithoutAGate()
    {
        var deliverySha = PublishDelivery("ungated-green.txt", "pushed by an operator script\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(deliverySha, gateRunner: gate);
        CompleteAsAlreadyMergedWithoutEvidence(deps);
        var before = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Null(IntegrationVerificationStore.Read(before.FolderPath));
        IntegrationVerificationStore.Write(before.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = new string('a', 40),
            IntegrationBranch = "develop",
            Evidence = IntegrationVerificationEvidence.GateRun,
            GateVerdict = nameof(BuildTestGateVerdict.Ok),
            Reason = "A gate passed on an older integration tree.",
        });
        var stale = deps.Integration.BuildLookup([before])[before.TaskKey].Verification;
        Assert.Equal(IntegrationVerificationStates.Unverified, stale?.State);
        Assert.Equal(deliverySha, stale?.Sha);
        Assert.Contains("differs", stale?.Reason);
        Assert.False(IntegrationVerificationStates.PermitsCompletion(
            stale));
        Assert.Equal(AcceptedIntegrationRecoveryAction.Retry,
            deps.Integration.ResolveAcceptedIntegrationRecovery(before,
                deps.Integration.BuildLookup([before])[before.TaskKey]).Action);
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
        backstop.RunOnce();

        // AGT-3103: a verdict for a tree the branch never carried proves
        // nothing, and the no-op re-drive produces no new evidence.
        Assert.Equal(0, gate.Invocations);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, reviewed.State);
        var verification = IntegrationVerificationStore.Read(reviewed.FolderPath);
        Assert.Equal(IntegrationVerificationStates.Unverified, verification?.State);
        Assert.Equal(IntegrationVerificationEvidence.None, verification?.Evidence);
        Assert.Equal(deliverySha, verification?.Sha);
        var projected = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        Assert.Equal(IntegrationVerificationStates.Unverified, projected.Verification?.State);
    }

    [Fact]
    public async Task ContainedDelivery_WithIntegratedVerifiedRecordForTheExactTree_CompletesWithoutAGateRun()
    {
        var deliverySha = PublishDelivery("recorded.txt", "verified by an earlier gate\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "must not run");
        var deps = Build(deliverySha, gateRunner: gate);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        TaskJsonFile.UpdateFieldOrThrow(
            card.FolderPath,
            "integrationRecords",
            new[]
            {
                new TaskIntegrationRecord
                {
                    Id = "gate-verified-" + deliverySha[..8],
                    Classification = IntegrationRecordClasses.IntegratedVerified,
                    RecordedAtUtc = VerificationFixtureAtUtc,
                    IntegrationBranch = "develop",
                    IntegrationSha = deliverySha,
                    Evidence = "The pre-develop gate passed on this exact tree.",
                },
            });
        var result = await VerifyingRunner(deps, gate).RunAsync(
            Project, Slug, card.FolderPath, _watchPath, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, result.Outcome);
        Assert.Equal(deliverySha, result.MergedSha);
        Assert.Equal(0, gate.Invocations);
        var verification = IntegrationVerificationStore.Read(card.FolderPath);
        Assert.Equal(IntegrationVerificationStates.Verified, verification?.State);
        Assert.Equal(IntegrationVerificationEvidence.IntegrationRecord, verification?.Evidence);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Acceptance_OwnGateSurvivesLaterPublications(
        bool gateFirstPublication, bool gateSecondPublication)
    {
        var deliverySha = PublishDelivery("ancestor-delivery.txt", "verified delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(deliverySha);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        IntegrationVerificationStore.Write(card.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = deliverySha,
            IntegrationBranch = "develop",
            DeliveryShas = [deliverySha],
            Evidence = IntegrationVerificationEvidence.MergeGate,
            GateVerdict = nameof(BuildTestGateVerdict.Ok),
            Reason = "The pre-develop build gate passed on this delivery tree.",
        });

        var first = PublishLaterCommit("later-first.txt");
        if (gateFirstPublication)
            Assert.True(PublishedGateEvidenceStore.Append(_watchPath,
                PassedPublishedGate(first, "AGT-LATER-1")));
        var second = PublishLaterCommit("later-second.txt");
        if (gateSecondPublication)
            Assert.True(PublishedGateEvidenceStore.Append(_watchPath,
                PassedPublishedGate(second, "AGT-LATER-2")));

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Contains(deliverySha, completed.CompletionClaim?.Evidence);
        Assert.Contains(IntegrationGateJournal.PreDevelopBuildGateStep, completed.CompletionClaim?.Evidence);
        Assert.Contains(TaskKey, completed.CompletionClaim?.Evidence);
    }

    [Theory]
    [InlineData("pass", true, true, true)]
    [InlineData("fail", true, true, false)]
    [InlineData("pass", false, true, false)]
    [InlineData("pass", true, false, false)]
    public void Acceptance_NetChangePublication_UsesExactFullSuiteBatchBaseVerdict(
        string outcome, bool currentProfile, bool evidenceExists, bool accepted)
    {
        var deliverySha = PublishDelivery("base-verdict-delivery.txt", "verified delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(deliverySha);
        deps.Settings.SetBatchGate(Project, new BatchGateFormationOptions(
            Enabled: true, DocumentationOnly: false, Scope: "code"));
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        var netChangeSha = PublishLaterCommit("net-change-publication.txt", deliverySha);
        var laterSha = PublishLaterCommit("after-net-change.txt");
        var batches = new BatchGateStore(Path.Combine(_tempDir, "net-change-base-gates"));
        var evidencePath = Path.Combine(_tempDir, "net-change-base-gate.json");
        if (evidenceExists) File.WriteAllText(evidencePath, "passed");
        var digest = BatchGatePilotService.GateProfile(deps.Settings.Get(Project).BuildProfile, _repo);
        batches.RecordBaseVerdict(new BatchGateBaseVerdict(Project, netChangeSha,
            currentProfile ? digest : "obsolete-profile", outcome, null,
            "verify gate passed; test-level=full; full-suite=required-and-run",
            evidencePath, DateTimeOffset.UnixEpoch.AddDays(1), BatchGateBaseCheckSources.FullSuite));
        var status = Service(deps, batches).BuildForAcceptance(card);
        Assert.Equal(accepted ? IntegrationVerificationStates.Verified
            : IntegrationVerificationStates.Unverified, status.Verification?.State);
        Assert.Equal(accepted ? netChangeSha : laterSha, status.Verification?.Sha);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Acceptance_BatchPublicationFollowedByManagedDocumentKeyCommit_IsAccepted(
        bool useManagedTrailer)
    {
        var (deps, keySha) = PublishVerifiedDescriptorAndKey(useManagedTrailer: useManagedTrailer);

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Contains(keySha, completed.CompletionClaim?.Evidence);
        Assert.Contains("Verification-neutral commits", completed.CompletionClaim?.Evidence);
    }

    [Fact]
    public async Task Acceptance_ManagedDocumentKeyCommitBetweenPassedBatches_IsAccepted()
    {
        var (deps, keySha) = PublishVerifiedDescriptorAndKey(useManagedTrailer: true);
        var laterBatch = PublishLaterCommit("later-gated-batch.txt");
        Assert.True(PublishedGateEvidenceStore.Append(_watchPath,
            PassedPublishedGate(laterBatch, "AGT-LATER-KEY")));

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Contains(laterBatch, completed.CompletionClaim?.Evidence);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Acceptance_WorkbenchOwnerDecisionCommit_IsGateNeutralOnlyForDecisionMetadata(
        bool changesDossierTitle, bool accepted)
    {
        const string path = "docs/acceptance-dossier/workbench.json";
        PublishVerifiedDescriptorAndKey(useManagedTrailer: true);
        RunGit(_repo, "checkout", "-q", "-B", "owner-decision", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, path), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "acceptance-dossier",
            title = changesDossierTitle ? "Changed" : "Before",
            key = "FIX-W1",
            status = "decided",
            decision = new { outcome = "feature-spawn" },
        }) + "\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "chore(workbench): record decision for acceptance-dossier\n\n"
            + ManagedRepositoryMutationService.DecisionReceiptCommitTrailer);
        var decisionSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");

        const string decision = "owner-decision-card";
        var decisionDeps = Build(decisionSha, batchGates: new BatchGateStore(Path.Combine(_tempDir, "batch-gates")),
            taskKey: "FIX-DECISION", slug: decision);
        var result = await decisionDeps.Transitions.MoveAsync(decision, TaskStates.Completed, _watchPath);

        Assert.Equal(accepted ? MoveJobStatus.Success : MoveJobStatus.IntegrationFailed, result.Status);
        if (accepted)
            Assert.Contains(decisionSha, decisionDeps.Scanner.FindJob(decision, _watchPath)?.CompletionClaim?.Evidence);
        else
            Assert.Contains(decisionSha[..7], result.Message);
    }

    [Fact]
    public async Task Acceptance_LaterPassedPublicationCoversAnEarlierUngatedCodeChange()
    {
        var (deps, _) = PublishVerifiedDescriptorAndKey(useManagedTrailer: true);
        PublishLaterCommit("still-ungated.txt");
        var later = PublishLaterCommit("later-gated-batch.txt");
        Assert.True(PublishedGateEvidenceStore.Append(_watchPath, PassedPublishedGate(later, "AGT-LATER-KEY")));

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        Assert.Contains(later, deps.Scanner.FindJob(Slug, _watchPath)?.CompletionClaim?.Evidence);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Acceptance_UnverifiedCodeDoesNotInheritKeyCommitReceipt(bool otherChangeInKeyCommit)
    {
        var (deps, keySha) = PublishVerifiedDescriptorAndKey(otherChangeInKeyCommit);
        var unverified = otherChangeInKeyCommit ? keySha : PublishLaterCommit("ungated-after-key.cs");
        var slug = Slug;
        if (!otherChangeInKeyCommit)
        {
            slug = "ungated-code";
            deps = Build(unverified, batchGates: new BatchGateStore(Path.Combine(_tempDir, "batch-gates")),
                taskKey: "FIX-CODE", slug: slug);
        }
        var refused = await deps.Transitions.MoveAsync(slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.IntegrationFailed, refused.Status);
        Assert.Contains($"An owner can record a verification for develop tip {unverified}", refused.Message);
    }

    [Fact]
    public async Task Acceptance_DocumentKeyCommitChangingAnotherDescriptorField_IsRefused()
    {
        var (deps, keySha) = PublishVerifiedDescriptorAndKey(alterTitle: true);

        var refused = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, refused.Status);
        // AGT-3753: the refusal names the uncovered commit instead of project.yml.
        Assert.Contains(keySha, refused.Message);
        Assert.DoesNotContain("`.agent-studio/project.yml`", refused.Message);
    }

    [Fact]
    public async Task Acceptance_BatchPublicationFollowedByManagedDecisionReceiptCommit_IsAccepted()
    {
        var (deps, receiptSha) = PublishVerifiedDescriptorAndDecisionReceipt();

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Contains(receiptSha, completed.CompletionClaim?.Evidence);
        Assert.Contains("Verification-neutral commits", completed.CompletionClaim?.Evidence);
    }

    [Theory]
    [InlineData("other-file")]
    [InlineData("title")]
    [InlineData("history-rewrite")]
    [InlineData("no-trailer")]
    public async Task Acceptance_DecisionReceiptCommitBeyondTheReceipt_IsRefused(string variant)
    {
        var (deps, receiptSha) = PublishVerifiedDescriptorAndDecisionReceipt(
            otherChange: variant == "other-file",
            alterTitle: variant == "title",
            rewriteHistory: variant == "history-rewrite",
            useManagedTrailer: variant != "no-trailer");

        var refused = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, refused.Status);
        Assert.Contains(receiptSha, refused.Message);
    }

    /// <summary>
    /// AGT-3703: the shape <see cref="WorkbenchDecisionService"/> commits for a
    /// rework request on top of a gated Dossier descriptor.
    /// </summary>
    private (Deps Deps, string ReceiptSha) PublishVerifiedDescriptorAndDecisionReceipt(
        bool otherChange = false, bool alterTitle = false, bool rewriteHistory = false,
        bool useManagedTrailer = true)
    {
        const string path = "docs/acceptance-dossier/workbench.json";
        var deliverySha = PublishDelivery(path,
            """
            {"schemaVersion":1,"id":"acceptance-dossier","title":"Before","key":"FIX-W1","status":"decision-pending","lifecycleHistory":[{"state":"in-progress","editedBy":"agent","editedAt":"2026-11-09T10:00:00Z","note":null}]}
            """ + "\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var batchSha = PublishLaterCommit("batch-publication.txt");
        var batches = new BatchGateStore(Path.Combine(_tempDir, "batch-gates"));
        WriteBatchEvidence(batches, "descriptor-batch", deliverySha, batchSha);
        RunGit(_repo, "checkout", "-q", "-B", "decision-receipt", "origin/develop");
        var history = rewriteHistory
            ? "[]"
            : """[{"state":"in-progress","editedBy":"agent","editedAt":"2026-11-09T10:00:00Z","note":null},{"state":"review-requested","editedBy":"Owner","editedAt":"2026-11-10T09:00:00Z","note":"Revision requested from FIX-1"}]""";
        File.WriteAllText(Path.Combine(_repo, path),
            $$"""
            {
              "schemaVersion": 1,
              "id": "acceptance-dossier",
              "title": "{{(alterTitle ? "After" : "Before")}}",
              "key": "FIX-W1",
              "status": "decision-pending",
              "lifecycleHistory": {{history}},
              "updatedAt": "2026-11-10T09:00:00Z",
              "editedBy": "Owner",
              "decision": {"outcome":"rework","action":"rework-requested","state":"pending","operationId":"workbench-ui-receipt","request":"Add a privacy section.","revisionTaskKey":"FIX-1"}
            }
            """ + "\n");
        if (otherChange) File.WriteAllText(Path.Combine(_repo, "other.txt"), "ungated\n");
        RunGit(_repo, "add", "-A");
        var message = "chore(workbench): request revision for acceptance-dossier"
            + (useManagedTrailer ? "\n\n" + ManagedRepositoryMutationService.DecisionReceiptCommitTrailer : "");
        RunGit(_repo, "commit", "-q", "-m", message);
        var receiptSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        return (Build(receiptSha, batchGates: batches), receiptSha);
    }

    private (Deps Deps, string KeySha) PublishVerifiedDescriptorAndKey(
        bool otherChange = false, bool useManagedTrailer = false, bool alterTitle = false)
    {
        const string path = "docs/acceptance-dossier/workbench.json";
        var deliverySha = PublishDelivery(path,
            """
            {"schemaVersion":1,"id":"acceptance-dossier","title":"Before"}
            """ + "\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var batchSha = PublishLaterCommit("batch-publication.txt");
        var batches = new BatchGateStore(Path.Combine(_tempDir, "batch-gates"));
        WriteBatchEvidence(batches, "descriptor-batch", deliverySha, batchSha);
        RunGit(_repo, "checkout", "-q", "-B", "document-keys", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, path),
            $$"""
            {
              "schemaVersion": 1,
              "id": "acceptance-dossier",
              "title": "{{(alterTitle ? "After" : "Before")}}",
              "key": "FIX-W1"
            }
            """ + "\n");
        if (otherChange) File.WriteAllText(Path.Combine(_repo, "other.txt"), "ungated\n");
        RunGit(_repo, "add", "-A");
        var message = "chore(workbench): assign document keys"
            + (useManagedTrailer ? "\n\n" + ManagedRepositoryMutationService.DocumentKeyCommitTrailer : "");
        if (useManagedTrailer)
            RunGit(_repo, "commit", "-q", "-m", message);
        else
            RunGit(_repo, "-c", "user.name=Agent Studio",
                "-c", "user.email=agent-studio@users.noreply.github.com",
                "commit", "-q", "-m", message);
        var keySha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        return (Build(keySha, batchGates: batches), keySha);
    }

    [Fact]
    public async Task Acceptance_VerificationTreeOutsideThePublishedBranch_IsRefused()
    {
        var deliverySha = PublishDelivery("different-tree.txt", "delivered\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(deliverySha);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        RunGit(_repo, "checkout", "-q", "-b", "unrelated-verification", "main");
        File.WriteAllText(Path.Combine(_repo, "unrelated-verification.txt"), "unrelated\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "unrelated verification tree");
        var unrelated = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "checkout", "-q", "main");
        IntegrationVerificationStore.Write(card.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = unrelated,
            IntegrationBranch = "develop",
            DeliveryShas = [deliverySha],
            Evidence = IntegrationVerificationEvidence.MergeGate,
            GateVerdict = nameof(BuildTestGateVerdict.Ok),
        });

        var refused = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, refused.Status);
        Assert.Contains("An owner can record a verification", refused.Message);
        // AGT-3756: the refusal names the recorded tree that does not carry the delivery.
        Assert.Contains($"verification tree {unrelated}", refused.Message);
    }

    [Fact]
    public void Acceptance_SideBranchReceiptRequiresAPassedPublishedCandidate()
    {
        var deliverySha = PublishDelivery("batch-side-delivery.txt", "delivered\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(deliverySha);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;

        RunGit(_repo, "checkout", "-q", "-b", "verified-side", deliverySha);
        File.WriteAllText(Path.Combine(_repo, "side.txt"), "verified side\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "verified side commit");
        var verifiedSide = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "checkout", "-q", "-B", "published-batch", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "verified-side", "-m", "batch publication");
        var batchSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");

        var batches = new BatchGateStore(Path.Combine(_tempDir, "batch-gates"));
        IntegrationVerificationStore.Write(card.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified, Evidence = IntegrationVerificationEvidence.MergeGate,
            GateVerdict = nameof(BuildTestGateVerdict.Ok), Sha = verifiedSide,
            IntegrationBranch = "develop", DeliveryShas = [deliverySha],
        });
        var service = Service(deps, batches);
        Assert.Equal(IntegrationVerificationStates.Unverified, service.BuildForAcceptance(card).Verification?.State);
        WriteBatchEvidence(batches, "side-batch", deliverySha, batchSha);
        Assert.Equal(batchSha, service.BuildForAcceptance(card).Verification?.Sha);
        Assert.Equal(IntegrationVerificationStates.Verified, service.BuildForAcceptance(card).Verification?.State);
    }

    [Fact]
    public void Acceptance_BatchGateCoversMappedVerifiedCommitOnFirstParentLine()
    {
        var deliverySha = PublishDelivery("mapped-batch-delivery.txt", "delivered\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(deliverySha);
        var replaySha = PublishLaterCommit("mapped-batch-replay.txt");
        var candidateSha = PublishLaterCommit("mapped-batch-candidate.txt");
        var batches = new BatchGateStore(Path.Combine(_tempDir, "batch-gates"));
        WriteBatchEvidence(batches, "mapped-batch", deliverySha, candidateSha);
        var card = deps.Scanner.FindJob(Slug, _watchPath)! with
        {
            IntegrationRecords =
            [
                new TaskIntegrationRecord
                {
                    Id = $"batch-map:mapped-batch:run:{TaskKey}",
                    Classification = IntegrationRecordClasses.CuratedMapping,
                    SourceSha = deliverySha,
                    IntegrationSha = replaySha,
                },
            ],
        };
        var service = Service(deps, batches);

        var status = service.BuildForAcceptance(card);

        Assert.Equal(IntegrationVerificationStates.Verified, status.Verification?.State);
        Assert.Contains("Batch gate mapped-batch run run", status.Verification?.Reason);
    }

    [Fact]
    public void Acceptance_MissingRepositoryOrTip_PreservesEarlierVerification()
    {
        var deliverySha = PublishDelivery("missing-facts.txt", "delivered\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(deliverySha);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        var service = new TaskIntegrationStatusService(git, deps.Settings, deps.Pipeline,
            NullLogger<TaskIntegrationStatusService>.Instance)
        {
            TestStatusOverride = _ => VerifiedStatus(deliverySha, deliverySha),
        };

        var missingRoot = service.BuildForAcceptance(card with { WatchPath = Path.Combine(_tempDir, "missing") });
        Assert.Equal(IntegrationVerificationStates.Verified, missingRoot.Verification?.State);

        RunGit(_repo, "update-ref", "-d", "refs/remotes/origin/develop");
        var missingTip = service.BuildForAcceptance(card);
        Assert.Equal(IntegrationVerificationStates.Verified, missingTip.Verification?.State);
    }

    [Fact]
    public void Acceptance_StaleGateEvidence_DoesNotAddGitCallsPerEntry()
    {
        var deliverySha = PublishDelivery("bounded-gates.txt", "delivered\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(deliverySha);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        var laterSha = PublishLaterCommit("bounded-later.txt");
        Assert.True(PublishedGateEvidenceStore.Append(_watchPath,
            PassedPublishedGate(laterSha, "AGT-LATER")));
        var batches = new BatchGateStore(Path.Combine(_tempDir, "batch-gates"));
        var service = Service(deps, batches);
        int CountCalls()
        {
            using var telemetry = GitProcessTelemetry.BeginRequest(
                "acceptance-publication-budget", NullLogger.Instance, includeNested: true);
            Assert.Equal(IntegrationVerificationStates.Verified,
                service.BuildForAcceptance(card).Verification?.State);
            return GitProcessTelemetry.CurrentTally()!.Value.Spawns;
        }
        var baseline = CountCalls();
        for (var i = 0; i < 40; i++)
        {
            var staleSha = i.ToString("x40");
            Assert.True(PublishedGateEvidenceStore.Append(_watchPath,
                PassedPublishedGate(staleSha, $"AGT-STALE-{i}")));
            WriteBatchEvidence(batches, $"stale-{i}", deliverySha, staleSha);
        }

        var withStaleEvidence = CountCalls();

        Assert.True(withStaleEvidence <= baseline,
            $"Stale evidence added Git calls: baseline={baseline}, with evidence={withStaleEvidence}.");
        Assert.InRange(withStaleEvidence, 0, baseline);
    }

    private static TaskIntegrationStatus VerifiedStatus(string deliverySha, string verificationSha) => new()
    {
        Status = IntegrationStatuses.Integrated,
        Sha = deliverySha,
        IntegrationBranch = "develop",
        Verification = new TaskIntegrationVerification
        {
            State = IntegrationVerificationStates.Verified,
            Sha = verificationSha,
            Evidence = IntegrationVerificationEvidence.MergeGate,
            GateVerdict = nameof(BuildTestGateVerdict.Ok),
            Reason = "Gate pre-develop-build-gate passed.",
        },
    };

    [Fact]
    public async Task Acceptance_CurrentGenerationCoveredByOwnVerifiedMerge_IsAccepted()
    {
        var older = PublishDelivery("earlier-generation.txt", "earlier delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{older}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deliverySha = PublishDelivery("current-generation.txt", "current delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        RunGit(_repo, "checkout", "-q", "-b", "fenced-result", deliverySha);
        RunGit(_repo, "commit", "-q", "--allow-empty", "-m", "fenced result snapshot");
        var fencedResult = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", $"{fencedResult}:refs/heads/{DeliveryRef}");
        RunGit(_repo, "checkout", "-q", "main");
        var deps = Build(fencedResult);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        TaskJsonFile.UpdateFieldOrThrow(card.FolderPath, "commits", new[]
        {
            card.Commits[0] with { Sha = older, DeliveryGeneration = 1, SupersededBySha = deliverySha },
            card.Commits[0] with { Sha = deliverySha, DeliveryGeneration = 4 },
        });
        IntegrationVerificationStore.Write(card.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = deliverySha,
            IntegrationBranch = "develop",
            DeliveryShas = [older],
            Evidence = IntegrationVerificationEvidence.MergeGate,
            GateVerdict = nameof(BuildTestGateVerdict.Ok),
            Reason = "Merge gate passed.",
        });
        var later = PublishLaterCommit("current-generation-later.txt");
        Assert.True(PublishedGateEvidenceStore.Append(_watchPath,
            PassedPublishedGate(later, "AGT-LATER")));

        var classified = deps.Integration.BuildForCompletion(deps.Scanner.FindJob(Slug, _watchPath)!);
        Assert.Contains("superseded by", classified.Detail);
        Assert.Equal(IntegrationVerificationStates.Verified, classified.Verification?.State);

        var moved = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.Success, moved.Status);
        Assert.Contains(deliverySha,
            deps.Scanner.FindJob(Slug, _watchPath)!.CompletionClaim?.Evidence);
    }

    [Fact]
    public async Task Acceptance_NewerDeliveryOutsideOwnVerifiedTree_IsRefused()
    {
        var oldTree = PublishDelivery("older-verified.txt", "older delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{oldTree}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var newerDelivery = PublishDelivery("newer-unverified.txt", "newer delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{newerDelivery}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(newerDelivery);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        IntegrationVerificationStore.Write(card.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = oldTree,
            IntegrationBranch = "develop",
            DeliveryShas = [oldTree],
            Evidence = IntegrationVerificationEvidence.MergeGate,
            GateVerdict = nameof(BuildTestGateVerdict.Ok),
        });

        var moved = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, moved.Status);
        Assert.Contains("An owner can record a verification", moved.Message);
    }

    [Theory]
    [InlineData("superseded-a")]
    [InlineData("superseded-b")]
    [InlineData("already-integrated")]
    public async Task Acceptance_ContainedDeliveryCoveredByPublishedBatchBaseVerdict_IsAccepted(string outcome)
    {
        var deliverySha = PublishDelivery($"{outcome}.txt", "delivered\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var verifiedTree = PublishLaterCommit($"{outcome}-batch.txt");
        var batches = new BatchGateStore(Path.Combine(_tempDir, "batch-gates"));
        batches.RecordBaseVerdict(new BatchGateBaseVerdict(Project, verifiedTree,
            "profile", "pass", null, $"batch fixture-{outcome} verified and published this tip",
            Path.Combine(_tempDir, "gate.log"), new DateTimeOffset(VerificationFixtureAtUtc),
            BatchGateBaseCheckSources.PublishedBatch, 0, verifiedTree));
        var deps = Build(deliverySha, batchGates: batches);
        if (outcome.Contains("superseded", StringComparison.Ordinal))
        {
            var card = deps.Scanner.FindJob(Slug, _watchPath)!;
            IntegrationVerificationStore.Write(card.FolderPath, new IntegrationVerificationRecord
            {
                State = IntegrationVerificationStates.Unverified,
                Sha = verifiedTree,
                IntegrationBranch = "develop",
                Reason = "The last merge outcome was superseded.",
            });
        }

        var moved = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.Success, moved.Status);
        var evidence = deps.Scanner.FindJob(Slug, _watchPath)!.CompletionClaim?.Evidence;
        Assert.Contains($"fixture-{outcome}", evidence);
        Assert.Contains(verifiedTree, evidence);
    }

    private static void WriteBatchEvidence(BatchGateStore batches, string batchId,
        string baseSha, string candidateSha, string? outcome = "pass", bool published = true)
    {
        var folder = batches.BatchDirectory(batchId);
        var runs = Path.Combine(folder, "runs");
        Directory.CreateDirectory(runs);
        var evidence = Path.Combine(folder, "gate.log");
        File.WriteAllText(evidence, "passed");
        var scope = new BatchGateScope(Project, "fixture", "develop", "profile", "digest", "version");
        var at = DateTimeOffset.UnixEpoch.AddDays(1);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(
            new BatchGateManifest(batchId, scope, baseSha, "membership", at, [], [], []), options));
        if (published)
            File.WriteAllText(Path.Combine(folder, "publication.json"), JsonSerializer.Serialize(
                new BatchGatePublication(batchId, "membership", "run", baseSha, candidateSha,
                    candidateSha, 1, 1, at), options));
        var runName = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("run")));
        File.WriteAllText(Path.Combine(runs, runName + ".json"), JsonSerializer.Serialize(
            new BatchGateRunRecord("run", batchId, "membership", baseSha, candidateSha,
                "profile", "digest", "gate-host", 1, ["dotnet test"], at, evidence), options));
        if (outcome is not null)
            File.WriteAllText(Path.Combine(runs, runName + ".verdict.json"), JsonSerializer.Serialize(
                new BatchGateRunVerdict("run", batchId, "membership", candidateSha, "digest",
                    outcome, outcome, evidence, at), options));
    }

    private string PublishLaterCommit(string name, string? netChangeOf = null)
    {
        RunGit(_repo, "checkout", "-q", "-B", "later-publications", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, name), name + "\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", netChangeOf is null
            ? "later published delivery"
            : $"Integrate net change from {netChangeOf[..8]}\n\nAgent-Studio-Net-Change-Of: {netChangeOf}");
        var sha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        return sha;
    }

    private static PublishedGateEvidence PassedPublishedGate(string sha, string sourceJobId)
        => new(Project, "develop", sha, IntegrationGateJournal.PreDevelopBuildGateStep,
            sourceJobId, nameof(BuildTestGateVerdict.Ok), "passed", sha,
            DateTimeOffset.UnixEpoch.AddDays(1));

    [Fact]
    public async Task OperatorAcceptance_SurvivesWorkerAndRestartBackstop()
    {
        var deliverySha = PublishDelivery("operator-durable.txt", "accepted candidate\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "must not run");
        var deps = Build(deliverySha, backgroundIntegration: true, gateRunner: gate);
        RunGit(_repo, "checkout", "-q", "-b", "stale-acceptance", "main");
        File.WriteAllText(Path.Combine(_repo, "stale-acceptance.txt"), "old publication\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "old accepted tree");
        var staleSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "checkout", "-q", "main");
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        TaskJsonFile.UpdateFieldOrThrow(reviewed.FolderPath, "integrationRecords",
            new[] { new TaskIntegrationRecord
            {
                Id = "operator-acceptance-stale",
                Classification = IntegrationRecordClasses.IntegratedVerified,
                RecordedAtUtc = VerificationFixtureAtUtc,
                IntegrationBranch = "develop",
                IntegrationSha = staleSha,
                SourceSha = deliverySha,
            } });
        deps.Scanner.InvalidateCache();
        const string reason = "Operator ran the full suite on the published candidate.";
        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
            cause: TimelineActors.Human("operator"), reason: reason, operatorOverride: true);
        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var record = Assert.Single(completed.IntegrationRecords,
            item => item.Id.StartsWith("operator-acceptance-", StringComparison.Ordinal)
                && item.IntegrationSha == deliverySha);
        Assert.Equal(IntegrationRecordClasses.IntegratedVerified, record.Classification);
        Assert.Equal(deliverySha, record.IntegrationSha);
        Assert.Equal(deliverySha, record.SourceSha);
        Assert.Equal(TimelineActors.Human("operator"), record.Actor);
        Assert.Equal(reason, record.Reason);

        RunGit(_repo, "push", "-q", "origin", "--delete", DeliveryRef);

        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        var worker = new AcceptedIntegrationWorker(deps.AcceptedQueue!, VerifyingRunner(deps, gate),
            deps.Scanner, deps.Mutations, deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance, deps.Transitions, deps.Timeline, git);
        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project, Slug, completed.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge));
        Assert.False(result.VerificationPending);
        Assert.Equal(TaskStates.Completed, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        var freshSummary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, deps.Configuration);
        var freshScanner = new TaskScannerService(deps.Configuration, NullLogger<TaskScannerService>.Instance, freshSummary);
        var freshGit = new GitService(NullLogger<GitService>.Instance, freshScanner, deps.Configuration);
        var freshStatus = new TaskIntegrationStatusService(freshGit, deps.Settings, deps.Pipeline,
            NullLogger<TaskIntegrationStatusService>.Instance);
        var backstop = new AcceptedIntegrationBackstopHostedService(
            freshScanner, deps.Settings, VerifyingRunner(deps, gate), freshStatus,
            deps.Mutations, deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions, deps.Timeline, deps.Pipeline, git: freshGit);
        backstop.RunOnce();
        Assert.Equal(0, gate.Invocations);
        Assert.Equal(TaskStates.Completed, freshScanner.FindJob(Slug, _watchPath)!.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OperatorAcceptance_ThreeRebasedRounds_UsesOnlyPublishedCurrentDelivery(
        bool publishCurrentDelivery)
    {
        var first = PublishDelivery("round-one.txt", "first round\n");
        RunGit(_repo, "checkout", "-q", "-b", "round-two", "main");
        File.WriteAllText(Path.Combine(_repo, "round-two.txt"), "second round\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "second round");
        var second = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "checkout", "-q", "main");
        RunGit(_repo, "checkout", "-q", "-b", "round-three", "main");
        File.WriteAllText(Path.Combine(_repo, "round-three.txt"), "final round\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "final round");
        var current = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "--force", "origin", $"HEAD:refs/heads/{DeliveryRef}");
        if (publishCurrentDelivery)
            RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "checkout", "-q", "main");

        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "must not run");
        var deps = Build(current, backgroundIntegration: true, gateRunner: gate, guarded: true);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        TaskJsonFile.UpdateFieldOrThrow(reviewed.FolderPath, "commits", new[]
        {
            new TaskCommitInfo { Sha = first, FilesChanged = 1 },
            new TaskCommitInfo { Sha = second, FilesChanged = 1 },
            new TaskCommitInfo { Sha = current, FilesChanged = 1 },
        });
        ReviewSubjectStore.Write(reviewed.FolderPath,
            ReviewSubjectStore.Read(reviewed.FolderPath)! with
            { BaseSha = Git(_repo, "rev-parse", "main").Out.Trim() });
        deps.Scanner.InvalidateCache();

        var outcome = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
            cause: TimelineActors.Human("operator"), reason: "Verified current published delivery.",
            operatorOverride: true);
        if (!publishCurrentDelivery)
        {
            Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
            Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
            return;
        }

        Assert.Equal(MoveJobStatus.Success, outcome.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var record = Assert.Single(completed.IntegrationRecords,
            item => item.Id.StartsWith("operator-acceptance-", StringComparison.Ordinal));
        Assert.Equal(current, record.SourceSha);
        Assert.Equal(new[] { current }, record.CommitShas);
        var projected = deps.Integration.BuildLookup([completed])[completed.TaskKey];
        Assert.Equal(IntegrationVerificationStates.Verified, projected.Verification?.State);

        RunGit(_repo, "push", "-q", "origin", "--delete", DeliveryRef);
        var freshSummary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, deps.Configuration);
        var freshScanner = new TaskScannerService(deps.Configuration, NullLogger<TaskScannerService>.Instance, freshSummary);
        var freshGit = new GitService(NullLogger<GitService>.Instance, freshScanner, deps.Configuration);
        var freshStatus = new TaskIntegrationStatusService(freshGit, deps.Settings, deps.Pipeline,
            NullLogger<TaskIntegrationStatusService>.Instance);
        var freshCard = freshScanner.FindJob(Slug, _watchPath)!;
        Assert.True(AcceptedIntegrationPublishedDeliveryGuard.HasPublishedCurrentAcceptance(
            freshCard, "develop", freshGit));
        var backstop = new AcceptedIntegrationBackstopHostedService(
            freshScanner, deps.Settings, VerifyingRunner(deps, gate), freshStatus,
            deps.Mutations, deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions, deps.Timeline, deps.Pipeline, git: freshGit);
        backstop.RunOnce();
        Assert.Equal(TaskStates.Completed, freshScanner.FindJob(Slug, _watchPath)!.State);
        Assert.Equal(0, gate.Invocations);
    }

    [Fact]
    public async Task OperatorAcceptance_LocalTaskFallbackWithDeletedBranch_RecoversFromPersistedSubject()
    {
        var deliverySha = PublishDelivery("fallback-accepted.txt", "accepted candidate\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "must not run");
        var deps = Build(deliverySha, backgroundIntegration: true, gateRunner: gate);
        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
            cause: TimelineActors.Human("operator"), reason: "Verified published delivery.",
            operatorOverride: true);
        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Contains(completed.IntegrationRecords, record =>
            record.Id.StartsWith("operator-acceptance-", StringComparison.Ordinal)
            && record.SourceSha == deliverySha);

        var subject = ReviewSubjectStore.Read(completed.FolderPath)!;
        ReviewSubjectStore.Write(completed.FolderPath, subject with
        {
            ImmutableResultRef = null,
            Executor = "",
        });
        RunGit(_repo, "push", "-q", "origin", "--delete", DeliveryRef);
        var delivery = DeliveryRefResolver.Resolve(Slug, completed.FolderPath);
        Assert.Equal(DeliveryRefSource.LocalTaskFallback, delivery.Source);
        Assert.Null(delivery.ExpectedResultSha);
        Assert.NotEqual(0, Git(_repo, "show-ref", "--verify", $"refs/heads/{delivery.Ref}").Code);

        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        Assert.True(AcceptedIntegrationPublishedDeliveryGuard.HasPublishedCurrentAcceptance(
            completed, "develop", git));
        Assert.Null(AcceptedIntegrationPublishedDeliveryGuard.LostOperatorAcceptance(
            completed, "develop", git));
        var worker = new AcceptedIntegrationWorker(deps.AcceptedQueue!, VerifyingRunner(deps, gate),
            deps.Scanner, deps.Mutations, deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance, deps.Transitions, deps.Timeline, git);
        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project, Slug, completed.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge));
        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, result.Outcome);
        Assert.Equal(TaskStates.Completed, deps.Scanner.FindJob(Slug, _watchPath)!.State);

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner, deps.Settings, VerifyingRunner(deps, gate), deps.Integration,
            deps.Mutations, deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions, deps.Timeline, deps.Pipeline, git: git);
        backstop.RunOnce();
        Assert.Equal(TaskStates.Completed, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.Equal(0, gate.Invocations);
    }

    [Fact]
    public async Task SubjectlessLocalOperatorAcceptance_UsesClaimAfterDeletedBranchAndDetectsRewrite()
    {
        var deliverySha = PublishLocalDelivery("accepted-local.txt", "accepted candidate\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "must not run");
        var deps = Build(deliverySha, backgroundIntegration: true, gateRunner: gate,
            writeReviewSubject: false);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Null(ReviewSubjectStore.Read(reviewed.FolderPath));
        Assert.Equal(DeliveryRefSource.LocalTaskFallback,
            DeliveryRefResolver.Resolve(Slug, reviewed.FolderPath).Source);

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
            cause: TimelineActors.Human("operator"),
            reason: "Operator verified the published local delivery.", operatorOverride: true);
        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(deliverySha, completed.CompletionClaim?.ResultSha);
        Assert.Contains(completed.IntegrationRecords, item =>
            item.Id.StartsWith("operator-acceptance-", StringComparison.Ordinal)
            && item.Classification == IntegrationRecordClasses.IntegratedVerified
            && item.SourceSha == deliverySha);

        RunGit(_repo, "branch", "-D", WorktreeTaskLifecycle.BranchFor(Slug));
        Assert.NotEqual(0, Git(_repo, "show-ref", "--verify", "--quiet",
            $"refs/heads/{WorktreeTaskLifecycle.BranchFor(Slug)}").Code);
        TaskJsonFile.UpdateFieldOrThrow(completed.FolderPath, "commits", Array.Empty<TaskCommitInfo>());
        TaskJsonFile.UpdateFieldOrThrow(completed.FolderPath, "commit", (TaskCommitInfo?)null);
        deps.Scanner.InvalidateCache();
        Assert.Empty(DeliveryRefResolver.AttributedCommitShas(completed.FolderPath));

        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        var current = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Null(ReviewSubjectStore.Read(current.FolderPath));
        Assert.Null(DeliveryRefResolver.Resolve(Slug, current.FolderPath).ExpectedResultSha);
        Assert.True(AcceptedIntegrationPublishedDeliveryGuard.HasPublishedCurrentAcceptance(
            current, "develop", git));
        Assert.Null(AcceptedIntegrationPublishedDeliveryGuard.LostOperatorAcceptance(
            current, "develop", git));
        var worker = new AcceptedIntegrationWorker(deps.AcceptedQueue!, VerifyingRunner(deps, gate),
            deps.Scanner, deps.Mutations, deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance, deps.Transitions, deps.Timeline, git);
        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project, Slug, completed.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge));
        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, result.Outcome);
        Assert.Equal(TaskStates.Completed, deps.Scanner.FindJob(Slug, _watchPath)!.State);

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner, deps.Settings, VerifyingRunner(deps, gate), deps.Integration,
            deps.Mutations, deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions, deps.Timeline, deps.Pipeline, git: git);
        backstop.RunOnce();
        Assert.Equal(TaskStates.Completed, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.Equal(0, gate.Invocations);

        var seed = Git(_repo, "rev-parse", "main").Out.Trim();
        RunGit(_repo, "push", "-q", "--force", "origin", $"{seed}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin");
        current = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.False(AcceptedIntegrationPublishedDeliveryGuard.HasPublishedCurrentAcceptance(
            current, "develop", git));
        Assert.NotNull(AcceptedIntegrationPublishedDeliveryGuard.LostOperatorAcceptance(
            current, "develop", git));
        backstop.RunOnce();
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.Equal(0, gate.Invocations);
    }

    [Fact]
    public async Task OperatorAcceptance_EquivalentPublishedTree_WritesDurableRecord()
    {
        var deliverySha = PublishDelivery("equivalent-candidate.txt", "accepted candidate\n");
        RunGit(_repo, "checkout", "-q", "-b", "equivalent", "main");
        RunGit(_repo, "cherry-pick", deliverySha);
        RunGit(_repo, "commit", "--amend", "-q", "-m", "equivalent published candidate");
        var published = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        Assert.NotEqual(deliverySha, published);
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "checkout", "-q", "main");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "must not run");
        var deps = Build(deliverySha, backgroundIntegration: true, gateRunner: gate);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var subject = ReviewSubjectStore.Read(reviewed.FolderPath)!;
        TaskJsonFile.UpdateFieldOrThrow(reviewed.FolderPath, "integrationRecords",
            new[] { new TaskIntegrationRecord
            {
                Id = "batch-contained-equivalent",
                Classification = IntegrationRecordClasses.CuratedMapping,
                RecordedAtUtc = VerificationFixtureAtUtc,
                IntegrationBranch = "develop",
                IntegrationSha = published,
                SourceSha = deliverySha,
                DeliveryEpoch = subject.RunAttemptId,
            } });
        deps.Scanner.InvalidateCache();

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
            cause: TimelineActors.Human("operator"), reason: "Verified equivalent published tree.",
            operatorOverride: true);

        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var record = Assert.Single(completed.IntegrationRecords,
            item => item.Id.StartsWith("operator-acceptance-", StringComparison.Ordinal));
        Assert.Equal(published, record.IntegrationSha);
        Assert.Equal(deliverySha, record.SourceSha);
        RunGit(_repo, "push", "-q", "origin", "--delete", DeliveryRef);
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        var worker = new AcceptedIntegrationWorker(deps.AcceptedQueue!, VerifyingRunner(deps, gate),
            deps.Scanner, deps.Mutations, deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance, deps.Transitions, deps.Timeline, git);
        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project, Slug, completed.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge));
        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, result.Outcome);
        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner, deps.Settings, VerifyingRunner(deps, gate), deps.Integration,
            deps.Mutations, deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions, deps.Timeline, deps.Pipeline, git: git);
        backstop.RunOnce();
        Assert.Equal(0, gate.Invocations);
        Assert.Equal(TaskStates.Completed, deps.Scanner.FindJob(Slug, _watchPath)!.State);
    }

    [Fact]
    public async Task ExternalSuiteRecord_VerifiesEveryDeliveryInPublishedCandidateWithoutGate()
    {
        var deliverySha = PublishDelivery("external-suite.txt", "verified candidate\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "must not run");
        var deps = Build(deliverySha, gateRunner: gate);
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _tempDir,
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _repo,
                ["WatchPaths:0:RepositoryPath"] = _repo,
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<ProjectSettingsService>();
                services.AddSingleton(deps.Settings);
            });
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var projectId = factory.Services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>()
            .FindByStorageLocation(_watchPath)!.Id;
        using var response = await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/external-verifications",
            new AttachExternalPublishedVerificationRequest(deliverySha, "verification-host",
                "Full build and test suite passed.", new string('a', 64))).WaitAsync(AsyncTestDeadline);
        response.EnsureSuccessStatusCode();
        Assert.Equal(deliverySha, Assert.Single(ExternalPublishedVerificationStore.Read(_watchPath)).CandidateSha);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        var result = await VerifyingRunner(deps, gate).RunAsync(
            Project, Slug, card.FolderPath, _watchPath, "develop", CancellationToken.None);
        Assert.False(result.VerificationPending);
        Assert.Equal(0, gate.Invocations);
        var status = deps.Integration.BuildLookup([card])[card.TaskKey];
        Assert.Equal(IntegrationVerificationStates.Verified, status.Verification?.State);
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);
        RunGit(_repo, "push", "-q", "origin", "--delete", DeliveryRef);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        var worker = new AcceptedIntegrationWorker(new AcceptedIntegrationQueue(), VerifyingRunner(deps, gate),
            deps.Scanner, deps.Mutations, deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance, deps.Transitions, deps.Timeline, git);
        var recovered = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project, Slug, completed.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge));
        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, recovered.Outcome);
        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner, deps.Settings, VerifyingRunner(deps, gate), deps.Integration,
            deps.Mutations, deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions, deps.Timeline, deps.Pipeline, git: git);
        backstop.RunOnce();
        Assert.Equal(TaskStates.Completed, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.Equal(0, gate.Invocations);
    }

    [Fact]
    public async Task OperatorAcceptance_ReissuedDeliveryLosesCurrentTree_DespiteOlderPublishedAcceptance()
    {
        var deliveryA = PublishDelivery("delivery-a.txt", "first candidate\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliveryA}:refs/heads/develop");
        var deps = Build(deliveryA, backgroundIntegration: true);
        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
            cause: TimelineActors.Human("operator"), reason: "First delivery accepted.", operatorOverride: true);
        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var first = Assert.Single(completed.IntegrationRecords,
            record => record.Id.StartsWith("operator-acceptance-", StringComparison.Ordinal));

        RunGit(_repo, "checkout", "-q", "-b", "reissued", deliveryA);
        File.WriteAllText(Path.Combine(_repo, "delivery-b.txt"), "second candidate\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "second delivery");
        var deliveryB = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "checkout", "-q", "main");
        ReviewSubjectStore.Write(completed.FolderPath,
            ReviewSubjectStore.Read(completed.FolderPath)! with { ResultSha = deliveryB });
        TaskJsonFile.UpdateFieldOrThrow(completed.FolderPath, "integrationRecords",
            new[] { first, first with
            {
                Id = $"operator-acceptance-{deliveryB[..12]}-{deliveryB[..12]}",
                IntegrationSha = deliveryB,
                SourceSha = deliveryB,
            } });
        deps.Scanner.InvalidateCache();

        RunGit(_repo, "push", "-q", "--force", "origin", $"{deliveryA}:refs/heads/develop");
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        var current = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.NotNull(AcceptedIntegrationPublishedDeliveryGuard.LostOperatorAcceptance(current, "develop", git));
        Assert.False(AcceptedIntegrationPublishedDeliveryGuard.HasPublishedCurrentAcceptance(current, "develop", git));
        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner, deps.Settings, VerifyingRunner(deps, new CountingBuildTestGateRunner()), deps.Integration,
            deps.Mutations, deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions, deps.Timeline, deps.Pipeline, git: git);
        backstop.RunOnce();
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
    }

    [Fact]
    public async Task OperatorAcceptance_WhenPublishedBranchLosesContainingTree_FallsBack()
    {
        var deliverySha = PublishDelivery("rewritten-candidate.txt", "lost candidate\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "rewritten branch");
        var deps = Build(deliverySha, backgroundIntegration: true, gateRunner: gate);
        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
            cause: TimelineActors.Human("operator"), reason: "Operator verified the published tree.", operatorOverride: true);
        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var seed = Git(_repo, "rev-parse", "main").Out.Trim();
        RunGit(_repo, "push", "-q", "--force", "origin", $"{seed}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin");
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var projected = deps.Integration.BuildLookup([completed])[completed.TaskKey];
        Assert.False(IntegrationVerificationStates.PermitsCompletion(projected.Verification));
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        var worker = new AcceptedIntegrationWorker(deps.AcceptedQueue!, VerifyingRunner(deps, gate),
            deps.Scanner, deps.Mutations, deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance, deps.Transitions, deps.Timeline, git);
        await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project, Slug, completed.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge));
        var returned = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, returned.State);
        Assert.Contains("no longer in published develop",
            File.ReadAllText(Path.Combine(returned.FolderPath, "status.md")));
        Assert.Equal(0, gate.Invocations);
    }

    [Fact]
    public async Task Backstop_OperatorAcceptanceAfterPublishedRewrite_ReturnsToReviewWithoutReintegration()
    {
        var deliverySha = PublishDelivery("rewritten-backstop.txt", "lost candidate\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "must not run");
        var deps = Build(deliverySha, gateRunner: gate);
        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
            cause: TimelineActors.Human("operator"), reason: "Operator verified the published tree.", operatorOverride: true);
        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var seed = Git(_repo, "rev-parse", "main").Out.Trim();
        RunGit(_repo, "push", "-q", "--force", "origin", $"{seed}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin");
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner, deps.Settings, VerifyingRunner(deps, gate), deps.Integration,
            deps.Mutations, deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions, deps.Timeline, deps.Pipeline, git: git);
        backstop.RunOnce();
        var returned = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, returned.State);
        Assert.Contains("no longer in published develop",
            File.ReadAllText(Path.Combine(returned.FolderPath, "status.md")));
        Assert.Equal(0, gate.Invocations);
    }

    /// <summary>
    /// The state the old lane left behind: Completed with a Passed
    /// <c>already-merged</c> step that carries no gate verdict.
    /// </summary>
    /// <summary>
    /// AGT-3002 - once a gate passed on a tree carrying this delivery, later
    /// commits on develop belong to other cards. The card keeps its verdict for
    /// that exact tree, so the backstop neither re-gates every completed card
    /// on each tip change nor lets a red tip it did not cause reopen it.
    /// </summary>
    [Fact]
    public void Backstop_VerifiedCardStaysVerifiedAfterDevelopAdvances_WithoutAnotherGate()
    {
        var deliverySha = PublishDelivery("verified-then-advanced.txt", "gated delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(deliverySha, gateRunner: gate);
        var completed = CompleteAsAlreadyMergedWithoutEvidence(deps);
        // The exact-tree gate receipt the lane's own merge gate left behind.
        var evidenceDir = Path.Combine(completed.FolderPath, "post-steps");
        Directory.CreateDirectory(evidenceDir);
        File.WriteAllText(
            Path.Combine(evidenceDir, "pre-develop-build-gate-1.log"),
            $"verdict=Ok exit=0 durationMs=20\n" +
            $"expectedSha={deliverySha} testedSha={deliverySha}\n" +
            "reason=the merge gate passed on this exact tree\n");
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
        var verified = deps.Scanner.FindJob(Slug, _watchPath)!;
        var record = IntegrationVerificationStore.Read(verified.FolderPath);
        Assert.Equal(IntegrationVerificationStates.Verified, record?.State);
        Assert.Equal(deliverySha, record?.Sha);
        Assert.Contains(deliverySha, record!.DeliveryShas);

        // Another card's commit lands on develop after the verification.
        RunGit(_repo, "fetch", "-q", "origin");
        RunGit(_repo, "checkout", "-q", "-B", "advance-develop", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "someone-else.txt"), "a later card\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "feat(OTHER-1): a later delivery");
        var laterTip = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin");
        RunGit(_repo, "checkout", "-q", "main");
        RunGit(_repo, "branch", "-D", "advance-develop");
        Assert.NotEqual(deliverySha, laterTip);

        var projected = deps.Integration.BuildLookup([verified])[verified.TaskKey];
        Assert.True(IntegrationStatuses.IsMerged(projected.Status));
        Assert.Equal(IntegrationVerificationStates.Verified, projected.Verification?.State);
        Assert.Equal(deliverySha, projected.Verification?.Sha);
        Assert.Contains(laterTip, projected.Verification?.Reason);
        Assert.Equal(AcceptedIntegrationRecoveryAction.Finalize,
            deps.Integration.ResolveAcceptedIntegrationRecovery(verified, projected).Action);

        backstop.RunOnce();

        Assert.Equal(0, gate.Invocations);
        Assert.Equal(TaskStates.Completed, deps.Scanner.FindJob(Slug, _watchPath)!.State);
    }

    private TaskInfo CompleteAsAlreadyMergedWithoutEvidence(Deps deps)
    {
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        deps.Pipeline.RecordStep(completed.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Passed,
            StartedAt = VerificationFixtureAtUtc,
            CompletedAt = VerificationFixtureAtUtc.AddSeconds(1),
            Verdict = "already-merged",
            Reason = "Task branch already contained in develop; no merge needed.",
        });
        return deps.Scanner.FindJob(Slug, _watchPath)!;
    }

    /// <summary>The harness runner plus the task scanner and timeline the verification reads and writes.</summary>
    private static MergeIntoDevelopRunner VerifyingRunner(Deps deps, IBuildTestGateRunner gate,
        TimeProvider? timeProvider = null)
        => new(
            new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration),
            deps.Pipeline,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: deps.Settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gate),
            preDevelopTimeout: TimeSpan.FromSeconds(30),
            attemptAuthority: deps.Authority,
            taskScanner: deps.Scanner,
            timeline: deps.Timeline,
            timeProvider: timeProvider);

    /// <summary>
    /// Publishes the remote delivery: origin's <see cref="DeliveryRef"/> gets one
    /// commit on top of <c>origin/develop</c> that adds <paramref name="relativePath"/>.
    /// The local repository keeps the commit object without a ref to it and
    /// stays on its clean <c>main</c>. The same <c>git fast-import</c> stream
    /// runs in both repositories and writes the same commit there (AGT-3567:
    /// three processes instead of a checkout, commit, push and clean-up of nine,
    /// in 71 tests). A path may name subdirectories; the import creates them.
    /// </summary>
    private string PublishDelivery(string relativePath, string content)
    {
        Assert.Equal("ref: refs/heads/main", File.ReadAllText(Path.Combine(_repo, ".git", "HEAD")).Trim());
        Assert.DoesNotContain(relativePath, c => char.IsWhiteSpace(c) || c is '"' or '\\');
        // The commit carries its parent's time, so both imports write the same commit.
        var parentFacts = Git(_repo, "show", "-s", "--format=%H %ct", "refs/remotes/origin/develop").Out.Trim();
        var (parent, committed) = (parentFacts.Split(' ')[0], parentFacts.Split(' ')[1]);
        string Import(string targetRef) => string.Join('\n',
            "feature done",
            $"commit {targetRef}",
            "mark :1",
            $"committer test <test@example.com> {committed} +0000",
            Data($"feat({TaskKey}): remote delivery\n") + $"from {parent}",
            $"M 100644 inline {relativePath}",
            Data(content),
            "get-mark :1",
            "");
        const string scratch = "refs/fixture/delivery";
        var local = GitWithInput(_repo, Import(scratch) + $"reset {scratch}\ndone\n",
            "fast-import", "--quiet");
        var published = GitWithInput(_repo, Import($"refs/heads/{DeliveryRef}") + "done\n",
            $"--git-dir={_origin}", "fast-import", "--quiet");
        Assert.True(local.Code == 0, $"local fast-import failed: {local.Err}");
        Assert.True(published.Code == 0, $"origin fast-import failed: {published.Err}");
        var sha = local.Out.Trim();
        Assert.Equal(sha, published.Out.Trim());
        return sha;
    }

    private static string Data(string text) => $"data {Encoding.UTF8.GetByteCount(text)}\n{text}";

    private string PublishLocalDelivery(string relativePath, string content)
    {
        var branch = WorktreeTaskLifecycle.BranchFor(Slug);
        RunGit(_repo, "branch", "develop", "origin/develop");
        RunGit(_repo, "checkout", "-q", "-b", branch, "develop");
        File.WriteAllText(Path.Combine(_repo, relativePath), content);
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", $"feat({TaskKey}): local delivery");
        var sha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "checkout", "-q", "main");
        return sha;
    }

    private Deps Build(
        string deliverySha,
        string integrationStrategy = IntegrationStrategies.DirectMerge,
        bool backgroundIntegration = false,
        IBuildTestGateRunner? gateRunner = null,
        bool writeReviewSubject = true,
        IntegrationPushQueue? pushQueue = null,
        BatchIntegrationReservationService? reservations = null,
        bool configureIntegrationBranch = true,
        string? recordedIntegrationBranch = null,
        string initialState = TaskStates.HumanReview,
        string mode = TaskModes.Coding,
        string? briefVersion = null,
        bool seedContent = true,
        Contract.ReviewPlanDto? reviewPlan = null,
        IReadOnlyList<Contract.ReviewVerdictDto>? reviewVerdicts = null,
        bool authorityRebuilt = false,
        bool guarded = false,
        bool engineMode = false,
        Func<DateTime>? authorityClock = null,
        BatchGateStore? batchGates = null,
        string contentStatus = "pass",
        string contentSummary = "The fixture delivery answers its brief.",
        string taskKey = TaskKey,
        string slug = Slug,
        PostMergeRunStore? postMergeRuns = null,
        bool canonicalRepository = false,
        Func<ProcessStartInfo, string?, TimeSpan, CancellationToken, GitProcessResult>? integrationGit = null)
    {
        var repositoryId = canonicalRepository ? Contract.RepositoryIdentityContract.FromUrl(_origin)! : "PROJ-FIXTURE";
        var deliveryRef = taskKey == TaskKey ? DeliveryRef : $"runner/agent-runner-01/{taskKey}";
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _repo,
                ["WatchPaths:0:RepositoryPath"] = _repo,
                ["TaskRepository"] = _tempDir,
                ["DeliveryChain:Guarded"] = guarded ? "true" : "false",
                ["Orchestration:Transitions:CodingCompletion"] = engineMode ? "Engine" : "Monolith",
                ["Orchestration:Transitions:ReviewReport"] = engineMode ? "Engine" : "Monolith",
            })
            .Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        // The state machine writes the lane_changed rows; the same ledger
        // instance is read back by the integration assertions below.
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance, timeline: timeline);
        var notifier = new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance);
        var mutations = new TaskMutationService(
            scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            notifier,
            NullLogger<TaskMutationService>.Instance);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        if (configureIntegrationBranch)
            settings.SetIntegrationBranch(Project, "develop");
        settings.SetIntegrationStrategy(Project, integrationStrategy);
        settings.SetAutoPushStrategy(Project, AutoPushStrategies.Never);
        if (gateRunner != null)
            settings.SetBuildProfile(Project, new BuildProfile { BuildCmds = ["cd ."] });
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        if (integrationGit is not null) git.IntegrationGitForTesting = integrationGit;
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var authority = new AttemptAuthorityService(
            config,
            NullLogger<AttemptAuthorityService>.Instance,
            authorityClock);
        var deliveryBriefVersion = briefVersion ?? RunDispositionPolicy.BriefVersion("Fixture brief");
        var sourceRun = authority.AcquireRun(
            taskKey,
            repositoryId,
            null,
            "agent-runner-01",
            "host-fixture",
            60,
            "claim-fixture",
            briefVersion: deliveryBriefVersion).RunAttempt!;
        var settled = authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                sourceRun.AttemptId,
                sourceRun.LastFence,
                sourceRun.AuthorityEpoch,
                "settle-fixture"),
            Outcome = "done",
            ResultSha = deliverySha,
            ResultEnvelope = new AgentStudio.TaskServer.Contracts.ImmutableResultEnvelope(
                repositoryId,
                sourceRun.AttemptId,
                Git(_repo, "rev-parse", $"{deliverySha}^").Out.Trim(),
                deliverySha,
                $"refs/heads/{deliveryRef}",
                null,
                new string('a', 64),
                RepositoryUrl: _origin),
        });
        Assert.True(settled.Accepted);
        var merge = new MergeIntoDevelopRunner(
            git,
            pipeline,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: pushQueue,
            batchReservations: reservations,
            attemptAuthority: authority,
            projectSettings: settings,
            preMainTestGate: gateRunner == null ? null : new PreMainTestGate(gateRunner),
            preDevelopBuildGate: gateRunner == null ? null : new PreDevelopBuildGate(gateRunner),
            preDevelopTimeout: TimeSpan.FromSeconds(30));
        var registry = postMergeRuns is null ? null : new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        registry?.EnsureProjectForStorage(_watchPath, Project, DefaultWorkspace.Id);
        var integration = new TaskIntegrationStatusService(git, settings, pipeline,
            NullLogger<TaskIntegrationStatusService>.Instance, new FakeTimeProvider(new DateTimeOffset(VerificationFixtureAtUtc)),
            registry, batchGates: batchGates, postMerge: postMergeRuns);
        var provenance = new TaskProvenanceService(
            git,
            settings,
            mutations,
            NullLogger<TaskProvenanceService>.Instance);
        var acceptedQueue = backgroundIntegration ? new AcceptedIntegrationQueue() : null;

        var jobFolder = Path.Combine(_watchPath, initialState, slug);
        Directory.CreateDirectory(jobFolder);
        BriefVersionStore.Record(jobFolder, "Fixture brief");
        var job = new
        {
            id = slug,
            key = taskKey,
            title = "Remote delivery",
            state = initialState,
            order = 1,
            agent = "codex",
            cliType = "codex",
            mode,
            projectName = Project,
            integrationBranch = recordedIntegrationBranch,
            codeActivityDetected = true,
            tags = initialState == TaskStates.HumanReview
                ? new[] { IntegrationStatuses.PendingTag }
                : Array.Empty<string>(),
            commit = Commit(deliverySha),
            commits = new[] { Commit(deliverySha) },
        };
        File.WriteAllText(
            Path.Combine(jobFolder, "task.json"),
            JsonSerializer.Serialize(job, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        if (writeReviewSubject)
        {
            ReviewSubjectStore.Write(jobFolder, new ReviewSubjectRecord
            {
                TaskKey = taskKey,
                RunAttemptId = sourceRun.AttemptId,
                Project = Project,
                Repository = _origin,
                ResultSha = deliverySha,
                ResultRef = deliveryRef,
                BaseSha = canonicalRepository ? settled.RunAttempt!.ResultEnvelope!.BaseSha : null,
                AttemptChainId = sourceRun.Lease!.LeaseId,
                Executor = "agent-runner-01",
                LeaseId = sourceRun.Lease.LeaseId,
                FencingToken = sourceRun.LastFence,
                ImmutableResultRef = $"refs/heads/{deliveryRef}",
                IntegrationBranch = recordedIntegrationBranch,
                CompletedAtUtc = DateTimeOffset.UtcNow,
            });
        }
        if (seedContent)
            SeedPassedContentReview(authority, sourceRun, jobFolder, deliverySha, deliveryBriefVersion,
                reviewPlan, reviewVerdicts, contentStatus, contentSummary, taskKey, deliveryRef);
        pipeline.Begin(jobFolder, PipelineCatalogue.Standard, Project, slug);
        Assert.NotNull(scanner.FindJob(slug, _watchPath));
        // AGT-3076: the 11.10. crash rebuilt the attempt authority store into
        // epoch 2; the card keeps its review subject and delivery evidence,
        // but the store no longer holds the RunAttempt the subject names.
        if (authorityRebuilt) authority = RebuiltAuthority();

        var transitions = new TaskTransitionService(
            scanner,
            states,
            mutations,
            git,
            settings,
            NullLogger<TaskTransitionService>.Instance,
            provenance: provenance,
            integrationStatus: integration,
            timeline: timeline,
            pipelineLog: pipeline,
            attemptAuthority: authority,
            configuration: config);
        return new Deps(
            scanner,
            states,
            mutations,
            transitions,
            pipeline,
            integration,
            settings,
            merge,
            config,
            timeline,
            provenance,
            acceptedQueue,
            authority,
            notifier);
    }

    private AttemptAuthorityService RebuiltAuthority()
    {
        var root = Path.Combine(_tempDir, "rebuilt-authority");
        var store = Path.Combine(root, AttemptAuthorityService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(store)!);
        File.WriteAllText(store, """{"authorityEpoch":2}""");
        var rebuilt = new AttemptAuthorityService(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = root })
                .Build(),
            NullLogger<AttemptAuthorityService>.Instance);
        Assert.Equal(2, rebuilt.AuthorityEpoch);
        return rebuilt;
    }

    private static object Commit(string sha) => new
    {
        sha,
        shortSha = sha[..8],
        message = "remote delivery",
        filesChanged = 1,
        files = Array.Empty<object>(),
        at = DateTimeOffset.UtcNow,
        attribution = "automatic",
        confidence = 1,
    };

    private void SeedPassedContentReview(
        AttemptAuthorityService authority, RunAttemptDto sourceRun,
        string folder, string deliverySha, string briefVersion,
        Contract.ReviewPlanDto? plan = null, IReadOnlyList<Contract.ReviewVerdictDto>? verdicts = null,
        string contentStatus = "pass", string contentSummary = "The fixture delivery answers its brief.",
        string taskKey = TaskKey, string deliveryRef = DeliveryRef)
    {
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, sourceRun.RepositoryId, deliverySha, sourceRun.AttemptId,
            briefVersion, AttemptAuthorityService.Hash("fixture-review-policy"), [],
            $"content-fixture:{sourceRun.AttemptId}", RepositoryUrl: _origin, ResultRef: deliveryRef, Plan: plan));
        Assert.True(created.Accepted, created.Message);
        var claimed = authority.ClaimReview(created.AttemptId, "fixture-reviewer", "fixture-host",
            60, $"claim-content-fixture:{sourceRun.AttemptId}");
        Assert.True(claimed.Accepted, claimed.Message);
        var review = claimed.ReviewAttempt!;
        var report = new Contract.ReviewReportRequest(
            "fixture-reviewer", "fixture-instance", review.Lease!.LeaseId,
            review.LastFence, $"settle-content-fixture:{sourceRun.AttemptId}", "Pass", null, "Content fits the brief.",
            new Contract.ReviewWorkspaceProofDto(sourceRun.RepositoryId, deliverySha, deliverySha,
                "fixture-tree", false, false, "fixture-workspace", "fixture-namespace"),
            new Contract.ReviewEnvironmentDto("fixture-host", "fixture-reviewer", "fixture-instance",
                "fixture-os", "fixture-arch", "fixture-runtime",
                new Dictionary<string, string>(), new Dictionary<string, string>()),
            [], [], verdicts ?? [new Contract.ReviewVerdictDto("requirement-fit", contentStatus, "Product",
                contentSummary, Missing: contentStatus == "pass" ? null : "The fixture names no missing file.")],
            AuthorityEpoch: review.AuthorityEpoch, BriefSha256: briefVersion);
        var entry = new RemoteReviewSettlementEntry
        {
            AttemptId = review.AttemptId,
            TaskKey = taskKey,
            IdempotencyKey = report.IdempotencyKey,
            ReportSha256 = RemoteReviewSettlementJournal.Hash(report),
            Report = report,
            ReceivedAtUtc = VerificationFixtureAtUtc,
        };
        RemoteReviewSettlementJournal.Write(folder, entry);
        var settled = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(review.AttemptId, review.LastFence,
                review.AuthorityEpoch, report.IdempotencyKey),
            deliverySha, ReviewTerminalOutcome.Pass));
        Assert.True(settled.Accepted, settled.Message);
    }

    private static IntegrationAgentRoundService AgentRounds(Deps deps)
        => new(
            deps.Scanner,
            deps.Mutations,
            deps.States,
            deps.Timeline,
            NullLogger<IntegrationAgentRoundService>.Instance);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static void RunGit(string cwd, params string[] args)
    {
        var result = Git(cwd, args);
        Assert.True(result.Code == 0, $"git {string.Join(' ', args)} failed: {result.Err}");
    }

    private static bool IsRetryableFileSharingViolation(IOException exception)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var nativeErrorCode = exception.HResult & 0xffff;
        return nativeErrorCode is 32 or 33;
    }

    private static (string Out, string Err, int Code) Git(string cwd, params string[] args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (stdout, stderr, process.ExitCode);
    }

    private static (string Out, string Err, int Code) GitWithInput(string cwd, string input, params string[] args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        process.WaitForExit();
        return (stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult(), process.ExitCode);
    }

    private sealed record Deps(
        TaskScannerService Scanner,
        TaskStateMachine States,
        TaskMutationService Mutations,
        TaskTransitionService Transitions,
        PipelineExecutionLog Pipeline,
        TaskIntegrationStatusService Integration,
        ProjectSettingsService Settings,
        MergeIntoDevelopRunner Merge,
        IConfiguration Configuration,
        TimelineLog Timeline,
        TaskProvenanceService Provenance,
        AcceptedIntegrationQueue? AcceptedQueue,
        AttemptAuthorityService Authority,
        TaskChangeNotifier Notifier);

    private sealed class BlockingBuildTestGateRunner(BuildTestGateResult result)
        : IBuildTestGateRunner
    {
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public BuildTestGateRequest? Request { get; private set; }

        public void Release() => _released.TrySetResult();

        public async Task<BuildTestGateResult> RunAsync(
            BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles,
            BuildProfile? profile,
            PostStepMode mode,
            TimeSpan timeout,
            CancellationToken ct)
        {
            Request = request;
            _entered.TrySetResult();
            await _released.Task.WaitAsync(ct);
            return result with
            {
                ExpectedSha = request.ExpectedSha,
                TestedSha = request.ExpectedSha,
            };
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly TaskCompletionSource _logged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        /// <summary>Completes on the first entry, for loggers written off the test thread.</summary>
        public Task Logged => _logged.Task;

        public IReadOnlyList<(LogLevel Level, string Message)> Snapshot()
        {
            lock (Entries) return [.. Entries];
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
            _logged.TrySetResult();
        }
    }

    private sealed class CountingBuildTestGateRunner(
        BuildTestGateVerdict verdict = BuildTestGateVerdict.Ok,
        string reason = "gate passed") : IBuildTestGateRunner
    {
        public int Invocations { get; private set; }

        public Task<BuildTestGateResult> RunAsync(
            BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles,
            BuildProfile? profile,
            PostStepMode mode,
            TimeSpan timeout,
            CancellationToken ct)
        {
            Invocations++;
            return Task.FromResult(new BuildTestGateResult(
                verdict,
                verdict == BuildTestGateVerdict.Ok ? 0 : 1,
                0,
                string.Empty,
                reason,
                true,
                false)
            {
                ExpectedSha = request.ExpectedSha,
                TestedSha = request.ExpectedSha,
                TestSelection = new TestSelectionAudit
                {
                    Level = TestExecutionLevels.Full,
                    FullSuiteRequired = true,
                    FullSuiteRan = true,
                },
            });
        }
    }
}
