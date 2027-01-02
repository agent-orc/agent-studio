using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Security;
using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3810 (playthrough AGT-3795): a Remote delivery of a project without a
/// server checkout failed with <c>server-checkout-missing</c>, but the card
/// never showed the AGT-3673 remedy. The Git state index skips a project that
/// names no repository, so every cache-only card read carried no integration
/// verdict and lost the recorded failure code. After the owner configured the
/// checkout, only a reissue (a full new coding run) moved the card on.
/// <para>
/// These tests drive the real merge runner exactly as the Remote delivery
/// integration does, then read the card the way the board and the detail read
/// it, and replay the same delivery through the operator "Retry integration".
/// </para>
/// </summary>
[Trait("Category", "MachineBound")]
public sealed class ServerCheckoutIntegrationRecoveryTests : IDisposable
{
    private const string Project = "Tally";
    private const string Id = "AGT-3810-card";
    private static readonly DateTimeOffset DeliveredAt = new(2026, 11, 15, 21, 40, 26, TimeSpan.Zero);
    private readonly string _root;
    private readonly string _watchPath;
    private readonly string _repo;

    public ServerCheckoutIntegrationRecoveryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "server-checkout-recovery-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_root, "project-store");
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_root);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));

        Git(_root, "init", "-q", "-b", "develop", _repo);
        Git(_repo, "config", "user.email", "test@example.com");
        Git(_repo, "config", "user.name", "Server Checkout Recovery Test");
        File.WriteAllText(Path.Combine(_repo, "base.txt"), "base\n");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-q", "-m", "seed");
        // The server checkout tracks the project's origin, where a Remote
        // runner publishes its immutable result ref.
        var origin = Path.Combine(_root, "origin.git");
        Git(_root, "init", "-q", "--bare", "-b", "develop", origin);
        Git(_repo, "remote", "add", "origin", origin);
        Git(_repo, "push", "-q", "origin", "develop");
        Git(_repo, "fetch", "-q", "origin");
    }

    [Fact]
    public async Task RemoteDelivery_WithoutServerCheckout_KeepsTheFailureCodeOnTheCard()
    {
        var stack = Build(withCheckout: false);
        var delivery = SeedDelivery(stack);
        var job = stack.Scanner.FindJob(Id, _watchPath)!;

        var result = await stack.Runner.RunAsync(Project, job.Id, job.FolderPath, job.WatchPath,
            "develop", CancellationToken.None, reviewedResultSha: delivery);

        Assert.Equal(AcceptedIntegrationFailureCodes.ServerCheckoutMissing, result.FailureCode);
        // The Git state index has no repository to read for this project, so
        // the cache-only projection the board and the detail fold is empty.
        Assert.Empty(new TaskListGitProjectionCache().ReadCacheOnly([job]).Integration);

        var card = Assert.Single(new[] { job }.WithRecordedIntegrationFailure(stack.Integration));
        Assert.Equal(IntegrationStatuses.ConflictSkipped, card.Integration?.Status);
        Assert.Equal(AcceptedIntegrationFailureCodes.ServerCheckoutMissing, card.Integration!.Failure?.Code);
        // Without a checkout there is nothing to replay yet; setup is the remedy.
        Assert.False(card.Integration.Failure!.ReplayAvailable);

        var refused = await stack.Retries.RetryNowAsync(job);
        Assert.Equal(GateEnvironmentRetryStatus.NotApplicable, refused.Status);
        Assert.False(IsAncestor(delivery, "develop"));
    }

    [Fact]
    public async Task RetryIntegration_AfterTheCheckoutExists_MergesTheSameDeliveryWithoutANewRun()
    {
        var missing = Build(withCheckout: false);
        var delivery = SeedDelivery(missing);
        var failed = missing.Scanner.FindJob(Id, _watchPath)!;
        await missing.Runner.RunAsync(Project, failed.Id, failed.FolderPath, failed.WatchPath,
            "develop", CancellationToken.None, reviewedResultSha: delivery);

        // The owner configures the checkout in Project Settings.
        var stack = Build(withCheckout: true);
        var job = stack.Scanner.FindJob(Id, _watchPath)!;
        var status = stack.Integration.BuildLookup([job])[job.TaskKey];
        Assert.Equal(AcceptedIntegrationFailureCodes.ServerCheckoutMissing, status.Failure?.Code);
        Assert.True(status.Failure!.ReplayAvailable);

        // A missing checkout is not a gate-environment fault: the automatic
        // ladder leaves it to the owner who configured the checkout.
        var sweep = await stack.Retries.RunOnceAsync();
        Assert.Equal(0, sweep.Candidates);

        var projection = stack.Authority.GetTaskProjection(TaskKey(stack));
        var runsBefore = projection.RunAttempts.Count;
        var reviewsBefore = projection.ReviewAttempts.Count;

        var result = await stack.Retries.RetryNowAsync(job);

        Assert.Equal(GateEnvironmentRetryStatus.Replayed, result.Status);
        Assert.Equal(delivery, result.DeliverySha);
        var merge = stack.Integration.ReadLatestMergeStep(stack.Scanner.FindJob(Id, _watchPath)!);
        Assert.True(result.Outcome!.Value.IsSuccessfulIntegration(),
            $"{result.Outcome}: {merge?.FailureCode} {merge?.Reason}");
        Assert.True(IsAncestor(delivery, "develop"), "the replay did not merge the reviewed delivery");
        var after = stack.Authority.GetTaskProjection(TaskKey(stack));
        Assert.Equal(runsBefore, after.RunAttempts.Count);
        Assert.Equal(reviewsBefore, after.ReviewAttempts.Count);
    }

    [Fact]
    public async Task Retry_endpoint_moves_only_an_integrated_escalated_card_to_human_review()
    {
        var missing = Build(withCheckout: false);
        var delivery = SeedDelivery(missing);
        var job = missing.Scanner.FindJob(Id, _watchPath)!;
        await missing.Runner.RunAsync(Project, job.Id, job.FolderPath, job.WatchPath,
            "develop", CancellationToken.None, reviewedResultSha: delivery);

        var failing = Build(withCheckout: true, gateFails: true);
        string sessionToken;
        using (var factory = EndpointFactory(failing, withCheckout: true))
        using (var client = factory.CreateClient())
        {
            sessionToken = factory.Services.GetRequiredService<AccessSecurityStore>()
                .Bootstrap(new BootstrapRequest("retry.owner", "correct horse battery staple!", null)).SessionToken;
            client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
            client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={sessionToken}");
            client.DefaultRequestHeaders.Add("Origin", "http://localhost");
            using var failedRetry = await client.PostAsync(RetryUrl(), null);
            Assert.Equal(HttpStatusCode.Accepted, failedRetry.StatusCode);
            var failedBody = await failedRetry.Content.ReadFromJsonAsync<JsonElement>();
            var replayId = failedBody.GetProperty("replayId").GetString();
            Assert.False(string.IsNullOrEmpty(replayId));
            await GateEnvironmentRetryServiceTests.WaitForReplayAsync(failing.Retries, job);
            using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
            Assert.Contains(timeline.ReadAll(job.FolderPath), entry => entry.Kind == TimelineEventKinds.IntegrationFailed
                && entry.Details?.GetValueOrDefault("replayId") == replayId);
            Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, Id)));
        }

        var configured = Build(withCheckout: true);
        using var readyFactory = EndpointFactory(configured, withCheckout: true);
        using var readyClient = readyFactory.CreateClient();
        readyClient.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        readyClient.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={sessionToken}");
        readyClient.DefaultRequestHeaders.Add("Origin", "http://localhost");
        // Only origin has the base. The queued retry must still discover it.
        Git(_repo, "update-ref", "-d", "refs/remotes/origin/develop");
        using var response = await readyClient.PostAsync(RetryUrl(), null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("queued", body.GetProperty("status").GetString());
        await GateEnvironmentRetryServiceTests.WaitForReplayAsync(configured.Retries, job);
        Assert.Equal(TaskStates.HumanReview,
            readyFactory.Services.GetRequiredService<TaskScannerService>().FindJob(Id, _watchPath)!.State);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task Inconclusive_gate_evidence_replays_once_then_offers_retry_integration(
        bool greenLog, bool replayLogMissing, bool interruptedBeforeMerge)
    {
        var gate = new InconclusiveGate();
        var stack = Build(withCheckout: true, gate: gate);
        var delivery = SeedDelivery(stack, TaskStates.AutoReview);
        var job = stack.Scanner.FindJob(Id, _watchPath)!;
        var initial = await stack.Runner.RunAsync(Project, job.Id, job.FolderPath, job.WatchPath,
            "develop", CancellationToken.None, reviewedResultSha: delivery);
        Assert.Equal(MergeIntoIntegrationOutcome.GateFailed, initial.Outcome);

        var log = Path.Combine(job.FolderPath, "post-steps", "pre-develop-build-gate-newest.log");
        if (greenLog)
        {
            var previous = GateFailureRouter.NewestGateLog(job.FolderPath)!;
            File.WriteAllText(log, $"verdict=Ok failureKind=None\nexpectedSha={delivery} testedSha={delivery} deliverySha={delivery}\nreason=Gate passed.\n");
            File.SetLastWriteTimeUtc(log, File.GetLastWriteTimeUtc(previous).AddSeconds(1));
        }

        stack.Scanner.InvalidateCache();
        var current = stack.Scanner.FindJob(Id, _watchPath)!;
        Assert.Equal(LifecyclePhases.Integrating, current.Phase);
        await stack.Reconciler.RunOnceAsync();
        Assert.Equal(TaskStates.AutoReview, stack.Scanner.FindJob(Id, _watchPath)!.State);
        var classified = stack.Integration.BuildLookup([current])[current.TaskKey].Failure;
        Assert.Contains($"pipeline-execution.json records {PipelineCatalogue.MergeIntoDevelopStepId} as failed", classified?.Reason);
        if (greenLog)
            Assert.Contains("post-steps/pre-develop-build-gate-newest.log) records verdict Ok", classified?.Reason);
        File.Delete(log);

        if (interruptedBeforeMerge)
        {
            // Persist only the receipt, as a stopped process would before starting the merge.
            using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
            Assert.True(GateEnvironmentRetryReceipts.RecordRetry(timeline, job.FolderPath, delivery,
                GateEnvironmentRetrySources.GateEvidence, 1, "Replaying integration after inconclusive gate evidence."));
            stack = Build(withCheckout: true, gate: gate);
            await stack.Reconciler.RunOnceAsync();
            Assert.Equal(TaskStates.AutoReview, stack.Scanner.FindJob(Id, _watchPath)!.State);
            Assert.Equal(1, gate.Calls);
        }

        var replay = await stack.Retries.RunOnceAsync();
        Assert.Equal(1, replay.Retried);
        Assert.Equal(2, gate.Calls);
        if (replayLogMissing)
        {
            while (GateFailureRouter.NewestGateLog(job.FolderPath) is { } gateLog)
                File.Delete(gateLog);
        }
        await stack.Reconciler.RunOnceAsync();
        var parked = stack.Scanner.FindJob(Id, _watchPath)!;
        Assert.Equal(TaskStates.Escalated, parked.State);
        Assert.Contains("Use Retry integration", parked.ParkedBlocker?.Reason);
        Assert.True(stack.Integration.BuildLookup([parked])[parked.TaskKey].Failure?.ReplayAvailable);
        Assert.Equal(0, (await stack.Retries.RunOnceAsync()).Retried);
        Assert.Equal(2, gate.Calls);
        Assert.False(IsAncestor(delivery, "develop"));

        using var factory = EndpointFactory(stack, withCheckout: true);
        using var client = CreateRetryClient(factory);
        using var response = await client.PostAsync(RetryUrl(), null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("queued", body.GetProperty("status").GetString());
        Assert.Equal(delivery, body.GetProperty("deliverySha").GetString());
        Assert.True(body.GetProperty("reviewReused").GetBoolean());
        await GateEnvironmentRetryServiceTests.WaitForReplayAsync(stack.Retries, parked);
        Assert.Equal(TaskStates.HumanReview, stack.Scanner.FindJob(Id, _watchPath)!.State);
        Assert.Equal(3, gate.Calls);
        Assert.True(IsAncestor(delivery, "develop"));
        var attempts = stack.Authority.GetTaskProjection(Id);
        Assert.Single(attempts.RunAttempts);
        Assert.Single(attempts.ReviewAttempts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Inconclusive_gate_park_without_passed_review_does_not_offer_retry_integration(bool hasReviewSubject)
    {
        var gate = new InconclusiveGate();
        var stack = Build(withCheckout: true, gate: gate);
        var delivery = SeedDelivery(stack, TaskStates.AutoReview, seedPassedReview: false);
        var job = stack.Scanner.FindJob(Id, _watchPath)!;
        var initial = await stack.Runner.RunAsync(Project, job.Id, job.FolderPath, job.WatchPath,
            "develop", CancellationToken.None, reviewedResultSha: delivery);
        Assert.Equal(MergeIntoIntegrationOutcome.GateFailed, initial.Outcome);
        if (!hasReviewSubject)
            File.Delete(ReviewSubjectStore.PathFor(job.FolderPath));

        await stack.Reconciler.RunOnceAsync();
        var parked = stack.Scanner.FindJob(Id, _watchPath)!;
        Assert.Equal(TaskStates.Escalated, parked.State);
        Assert.Contains("A passed review of this delivery is required", parked.ParkedBlocker?.Reason);
        Assert.DoesNotContain("Use Retry integration", parked.ParkedBlocker?.Reason ?? string.Empty);
        var failure = stack.Integration.BuildLookup([parked])[parked.TaskKey].Failure;
        Assert.Equal(AcceptedIntegrationFailureCodes.GateEvidenceUndecidable, failure?.Code);
        Assert.False(failure!.ReplayAvailable);

        using var factory = EndpointFactory(stack, withCheckout: true);
        using var client = CreateRetryClient(factory);
        using var response = await client.PostAsync(RetryUrl(), null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(GateEnvironmentRetryReasons.NoPassedReview, body.GetProperty("code").GetString());
        Assert.Equal(1, gate.Calls);
    }

    [Fact]
    public async Task Inconclusive_gate_park_offers_retry_after_review_lookup_recovers()
    {
        var gate = new InconclusiveGate();
        var failReviewLookup = false;
        var stack = Build(withCheckout: true, gate: gate, authorityClock: () =>
            failReviewLookup ? throw new IOException("Review authority temporarily unavailable.") : DeliveredAt.UtcDateTime);
        var delivery = SeedDelivery(stack, TaskStates.AutoReview);
        var job = stack.Scanner.FindJob(Id, _watchPath)!;
        var initial = await stack.Runner.RunAsync(Project, job.Id, job.FolderPath, job.WatchPath,
            "develop", CancellationToken.None, reviewedResultSha: delivery);
        Assert.Equal(MergeIntoIntegrationOutcome.GateFailed, initial.Outcome);

        // Warm the archive index so its next history read checks the injected clock.
        stack.Authority.WarmArchiveIndex();
        failReviewLookup = true;
        await stack.Reconciler.RunOnceAsync();
        var parked = stack.Scanner.FindJob(Id, _watchPath)!;
        Assert.Equal(TaskStates.Escalated, parked.State);
        var receipt = GateFailureRouter.ReadReceipt(parked.FolderPath);
        Assert.Equal(GateFailureRoutingPolicy.EvidenceRetryWithoutPassedReview, receipt?.Route?.Reason);
        Assert.Equal(delivery, receipt?.DeliverySha);
        var unavailable = stack.Integration.BuildProjectionLookup([parked])[parked.TaskKey];
        Assert.False(unavailable.Failure!.ReplayAvailable);

        failReviewLookup = false;
        Assert.True(GitStateIndexService.ParkedGateEvidenceReviewChanged(parked, unavailable,
            stack.Integration.HasCurrentPassedReview));
        var recovered = stack.Integration.BuildProjectionLookup([parked])[parked.TaskKey];
        Assert.True(recovered.Failure!.ReplayAvailable);
        Assert.False(GitStateIndexService.ParkedGateEvidenceReviewChanged(parked, recovered,
            stack.Integration.HasCurrentPassedReview));
        using var factory = EndpointFactory(stack, withCheckout: true);
        using var client = CreateRetryClient(factory);
        using var response = await client.PostAsync(RetryUrl(), null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(delivery, body.GetProperty("deliverySha").GetString());
        Assert.True(body.GetProperty("reviewReused").GetBoolean());
        await GateEnvironmentRetryServiceTests.WaitForReplayAsync(stack.Retries, parked);
        Assert.Equal(2, gate.Calls);
        Assert.Single(stack.Authority.GetTaskProjection(Id).ReviewAttempts);
    }

    [Fact]
    public async Task Inconclusive_gate_park_with_passed_review_withdraws_retry_when_the_pass_is_overturned()
    {
        var gate = new InconclusiveGate();
        var stack = Build(withCheckout: true, gate: gate);
        var delivery = SeedDelivery(stack, TaskStates.AutoReview);
        var job = stack.Scanner.FindJob(Id, _watchPath)!;
        var initial = await stack.Runner.RunAsync(Project, job.Id, job.FolderPath, job.WatchPath,
            "develop", CancellationToken.None, reviewedResultSha: delivery);
        Assert.Equal(MergeIntoIntegrationOutcome.GateFailed, initial.Outcome);
        await stack.Reconciler.RunOnceAsync();
        Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Retried);
        await stack.Reconciler.RunOnceAsync();

        var parked = stack.Scanner.FindJob(Id, _watchPath)!;
        Assert.Equal(TaskStates.Escalated, parked.State);
        Assert.Contains("Use Retry integration", parked.ParkedBlocker?.Reason);
        var passed = stack.Integration.BuildProjectionLookup([parked])[parked.TaskKey];
        Assert.True(passed.Failure!.ReplayAvailable);

        var run = stack.Authority.GetTaskProjection(TaskKey(stack)).CurrentRunAttempt!;
        SettleReview(stack, delivery, run.AttemptId, ReviewTerminalOutcome.ProductFailure);

        Assert.True(GitStateIndexService.ParkedGateEvidenceReviewChanged(parked, passed,
            stack.Integration.HasCurrentPassedReview));
        var failure = stack.Integration.BuildProjectionLookup([parked])[parked.TaskKey].Failure;
        Assert.Equal(AcceptedIntegrationFailureCodes.GateEvidenceUndecidable, failure?.Code);
        Assert.False(failure!.ReplayAvailable);
        using var factory = EndpointFactory(stack, withCheckout: true);
        using var client = CreateRetryClient(factory);
        using var response = await client.PostAsync(RetryUrl(), null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(GateEnvironmentRetryReasons.NoPassedReview, body.GetProperty("code").GetString());
        Assert.Equal(2, gate.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_inconclusive_gate_park_offers_retry_only_with_a_passed_review(bool passedReview)
    {
        var gate = new InconclusiveGate();
        var stack = Build(withCheckout: true, gate: gate);
        var delivery = SeedDelivery(stack, TaskStates.Escalated, seedPassedReview: passedReview);
        var job = stack.Scanner.FindJob(Id, _watchPath)!;
        var initial = await stack.Runner.RunAsync(Project, job.Id, job.FolderPath, job.WatchPath,
            "develop", CancellationToken.None, reviewedResultSha: delivery);
        Assert.Equal(MergeIntoIntegrationOutcome.GateFailed, initial.Outcome);

        // Pre-replay parks have the original failure and no triage receipt.
        ParkedBlockerMarker.Write(job.FolderPath, new ParkedBlockerRecord
        {
            BlockerType = GateFailureParkCategories.Undecidable,
            Cause = LaneChangeCauses.AcceptanceIntegrationFailed,
            Lane = TaskStates.Escalated,
        });
        stack.Scanner.InvalidateCache();
        var parked = stack.Scanner.FindJob(Id, _watchPath)!;
        Assert.Null(GateFailureRouter.ReadReceipt(parked.FolderPath));

        var failure = stack.Integration.BuildLookup([parked])[parked.TaskKey].Failure;
        Assert.Equal(AcceptedIntegrationFailureCodes.GateEvidenceUndecidable, failure?.Code);
        Assert.Equal(passedReview, failure!.ReplayAvailable);

        var retry = await stack.Retries.RetryNowAsync(parked);
        Assert.Equal(passedReview ? GateEnvironmentRetryStatus.Replayed : GateEnvironmentRetryStatus.NoPassedReview,
            retry.Status);
        Assert.Equal(passedReview ? 2 : 1, gate.Calls);
    }

    private string RetryUrl() => $"/api/tasks/{Id}/integration/retry?watchPath={Uri.EscapeDataString(_watchPath)}";

    private static HttpClient CreateRetryClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        var token = factory.Services.GetRequiredService<AccessSecurityStore>()
            .Bootstrap(new BootstrapRequest("retry.owner", "correct horse battery staple!", null)).SessionToken;
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={token}");
        client.DefaultRequestHeaders.Add("Origin", "http://localhost");
        return client;
    }

    private WebApplicationFactory<Program> EndpointFactory(Stack stack, bool withCheckout)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = "local",
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = withCheckout ? _repo : null,
                ["WatchPaths:0:RepositoryPath"] = withCheckout ? _repo : null,
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<GateEnvironmentRetryService>();
                services.AddSingleton(stack.Retries);
                services.RemoveAll<TaskIntegrationStatusService>();
                services.AddSingleton(stack.Integration);
            });
        });

    [Fact]
    public async Task MissingIntegrationBase_StaysUnreplayableUntilOriginCarriesTheBranch()
    {
        var stack = Build(withCheckout: true);
        var delivery = SeedDelivery(stack);
        // Keep the checkout and its local develop branch, but remove the
        // published integration base from both origin and its tracking refs.
        Git(_root, "--git-dir", Path.Combine(_root, "origin.git"), "update-ref", "-d", "refs/heads/develop");
        Git(_repo, "update-ref", "-d", "refs/remotes/origin/develop");
        var job = stack.Scanner.FindJob(Id, _watchPath)!;

        var result = await stack.Runner.RunAsync(Project, job.Id, job.FolderPath, job.WatchPath,
            "develop", CancellationToken.None, reviewedResultSha: delivery);

        Assert.Equal(AcceptedIntegrationFailureCodes.ServerCheckoutMissing, result.FailureCode);
        var missing = stack.Integration.BuildLookup([job])[job.TaskKey];
        Assert.Contains("refs/remotes/origin/develop", missing.Failure!.Reason);
        Assert.False(missing.Failure.ReplayAvailable);

        Git(_repo, "push", "-q", "origin", "develop");
        // The card lookup must discover a newly published base without a
        // separate manual fetch before it offers Retry integration.
        var ready = stack.Integration.BuildLookup([job])[job.TaskKey];
        Assert.True(ready.Failure!.ReplayAvailable);
    }

    private string SeedDelivery(Stack stack, string state = TaskStates.Escalated, bool seedPassedReview = true)
    {
        Git(_repo, "checkout", "-q", "-b", "task/" + Id, "develop");
        File.WriteAllText(Path.Combine(_repo, "mean.txt"), "mean\n");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-q", "-m", "feat: mean helper");
        var deliverySha = Git(_repo, "rev-parse", "HEAD");
        Git(_repo, "push", "-q", "origin", "task/" + Id);
        Git(_repo, "checkout", "-q", "develop");

        var folder = Path.Combine(_watchPath, state, Id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = Id,
            key = Id,
            title = "Add mean() helper",
            state,
            phase = state == TaskStates.AutoReview ? LifecyclePhases.Integrating : null,
            order = 1,
            agent = "claude",
            cliType = "claude",
            mode = TaskModes.Coding,
            projectName = Project,
            ownerClientId = DefaultClientIdentity.Id,
            commit = Commit(deliverySha),
            commits = new[] { Commit(deliverySha) },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Add a mean() helper.\n");
        File.WriteAllText(Path.Combine(folder, "status.md"), "- Result: delivered.\n");
        ReviewSubjectStore.Write(folder, new ReviewSubjectRecord
        {
            TaskKey = Id,
            RunAttemptId = "run-" + Id,
            Project = Project,
            Repository = _repo,
            ResultSha = deliverySha,
            ResultRef = "task/" + Id,
            // A Remote delivery integrates its immutable result ref.
            ImmutableResultRef = "task/" + Id,
            AttemptChainId = "chain-" + Id,
            IntegrationBranch = "develop",
            CompletedAtUtc = DeliveredAt,
        });
        stack.Pipeline.Begin(folder, PipelineCatalogue.Standard, Project, Id);
        if (seedPassedReview)
            SeedPassedReview(stack, deliverySha);
        return deliverySha;
    }

    private static void SeedPassedReview(Stack stack, string deliverySha)
    {
        var taskKey = TaskKey(stack);
        var run = stack.Authority.AcquireRun(
            taskKey, "PROJ-002", null, "runner", "host", 600, "run-create-" + Id).RunAttempt!;
        stack.Authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId, run.LastFence, run.AuthorityEpoch, "run-complete-" + Id),
            Outcome = "done",
            ResultSha = deliverySha,
        });
        SettleReview(stack, deliverySha, run.AttemptId, ReviewTerminalOutcome.Pass);
    }

    private static void SettleReview(Stack stack, string deliverySha, string runAttemptId, ReviewTerminalOutcome outcome)
    {
        var suffix = $"{Id}-{outcome}";
        var review = stack.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            TaskKey(stack), "PROJ-002", deliverySha, runAttemptId,
            "requirements", "policy", [], "review-create-" + suffix)).ReviewAttempt!;
        var claimed = stack.Authority.ClaimReview(
            review.AttemptId, "reviewer", "review-host", 600, "review-claim-" + suffix).ReviewAttempt!;
        var settled = stack.Authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(
                claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "review-settle-" + suffix),
            deliverySha,
            outcome));
        Assert.Equal(AttemptWriteStatus.Accepted, settled.Status);
    }

    private static string TaskKey(Stack stack)
    {
        var job = stack.Scanner.FindJob(Id, stack.WatchPath)!;
        return job.Key ?? job.TaskKey;
    }

    private Stack Build(bool withCheckout, bool gateFails = false, IBuildTestGateRunner? gate = null,
        Func<DateTime>? authorityClock = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["TaskRepository"] = _root,
        };
        if (withCheckout)
        {
            values["WatchPaths:0:RootPath"] = _repo;
            values["WatchPaths:0:RepositoryPath"] = _repo;
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var scanner = new TaskScannerService(
            configuration,
            NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, configuration);
        settings.SetIntegrationBranch(Project, "develop");
        settings.SetAutoPushStrategy(Project, AutoPushStrategies.Never);
        settings.SetBuildProfile(Project, new BuildProfile { BuildCmds = ["cd ."] });
        var git = new GitService(NullLogger<GitService>.Instance, scanner, configuration);
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var authority = new AttemptAuthorityService(configuration, NullLogger<AttemptAuthorityService>.Instance,
            authorityClock);
        var integration = new TaskIntegrationStatusService(
            git, settings, pipeline, NullLogger<TaskIntegrationStatusService>.Instance, attemptAuthority: authority);
        var runner = new MergeIntoDevelopRunner(
            git,
            pipeline,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: new IntegrationPushQueue(),
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gate ?? (gateFails ? new FailingGate() : new PassingGate())),
            batchReservations: new BatchIntegrationReservationService(Path.Combine(_root, "reservations")),
            refMutationLeases: new RefMutationLeaseService(Path.Combine(_root, "ref-leases")));
        var mutations = new TaskMutationService(
            scanner,
            new ClientIdentityStore(configuration, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(configuration, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance);
        var retries = new GateEnvironmentRetryService(
            scanner,
            settings,
            integration,
            pipeline,
            runner,
            timeline,
            authority,
            new TaskProvenanceService(git, settings, mutations, NullLogger<TaskProvenanceService>.Instance),
            configuration,
            NullLogger<GateEnvironmentRetryService>.Instance);
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance,
            integrationStatus: integration, configuration: configuration);
        var transitions = new TaskTransitionService(scanner, states, mutations, git, settings,
            NullLogger<TaskTransitionService>.Instance, integrationStatus: integration, configuration: configuration);
        var router = new GateFailureRouter(integration, pipeline, settings, timeline, configuration,
            NullLogger<GateFailureRouter>.Instance, retries: retries);
        var reconciler = new DeliveryChainReconciler(scanner, integration, transitions, configuration,
            NullLogger<DeliveryChainReconciler>.Instance, router);
        return new Stack(scanner, pipeline, integration, authority, runner, retries, reconciler, _watchPath);
    }

    private bool IsAncestor(string sha, string branch)
        => Run(_repo, "merge-base", "--is-ancestor", sha, GitService.IntegrationLaneRef(branch)).Code == 0;

    private static object Commit(string sha) => new
    {
        sha,
        shortSha = sha[..8],
        message = "delivery",
        filesChanged = 1,
        files = Array.Empty<object>(),
        at = DeliveredAt,
        attribution = "automatic",
        confidence = 1,
    };

    private static string Git(string cwd, params string[] args)
    {
        var (stdout, stderr, code) = Run(cwd, args);
        Assert.True(code == 0, $"git {string.Join(' ', args)} failed: {stderr}");
        return stdout.Trim();
    }

    private static (string Out, string Err, int Code) Run(string cwd, params string[] args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (stdout, stderr, process.ExitCode);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) { SilentCatch.Note(ex, "Server checkout recovery test cleanup is best-effort."); }
    }

    private sealed record Stack(
        TaskScannerService Scanner,
        PipelineExecutionLog Pipeline,
        TaskIntegrationStatusService Integration,
        AttemptAuthorityService Authority,
        MergeIntoDevelopRunner Runner,
        GateEnvironmentRetryService Retries,
        DeliveryChainReconciler Reconciler,
        string WatchPath);

    private sealed class PassingGate : IBuildTestGateRunner
    {
        public Task<BuildTestGateResult> RunAsync(
            BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles,
            BuildProfile? profile,
            PostStepMode mode,
            TimeSpan timeout,
            CancellationToken ct)
            => Task.FromResult(new BuildTestGateResult(
                BuildTestGateVerdict.Ok, 0, 5, string.Empty, "gate passed", true, false)
            {
                ExpectedSha = request.ExpectedSha,
            });
    }

    private sealed class InconclusiveGate : IBuildTestGateRunner
    {
        public int Calls { get; private set; }

        public Task<BuildTestGateResult> RunAsync(
            BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles,
            BuildProfile? profile, PostStepMode mode, TimeSpan timeout, CancellationToken ct)
        {
            Calls++;
            if (Calls == 3)
                return new PassingGate().RunAsync(request, changedFiles, profile, mode, timeout, ct);
            return Task.FromResult(new BuildTestGateResult(
                BuildTestGateVerdict.Fail, 1, 5, string.Empty, "Gate failed without command output.", true, false)
            {
                ExpectedSha = request.ExpectedSha,
                FailureKind = BuildTestGateFailureKind.Code,
            });
        }
    }

    private sealed class FailingGate : IBuildTestGateRunner
    {
        public Task<BuildTestGateResult> RunAsync(
            BuildTestGateRequest request, IReadOnlyList<string>? changedFiles,
            BuildProfile? profile, PostStepMode mode, TimeSpan timeout, CancellationToken ct)
            => Task.FromResult(new BuildTestGateResult(
                BuildTestGateVerdict.Fail, 1, 5, string.Empty, "gate environment failed", false, false)
            {
                ExpectedSha = request.ExpectedSha,
                FailureKind = BuildTestGateFailureKind.Environment,
            });
    }
}
