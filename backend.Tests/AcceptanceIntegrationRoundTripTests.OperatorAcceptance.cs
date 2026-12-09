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
}
