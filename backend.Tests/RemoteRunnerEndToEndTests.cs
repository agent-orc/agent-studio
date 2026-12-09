extern alias Runner;

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Net.Http.Json;
using System.Net;
using System.Diagnostics;
using AgentStudio.TestSupport;
using AgentStudio.Pipeline;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Xunit;

// The standalone runner's wire types, aliased so its re-declared WireModels
// (RunLeaseAcquireRequest, LogIngestRequest, ArtifactIngestRequest, ...) never
// collide with the backend's own same-named server records, which this test
// project imports globally. The whole point of the test is that these two
// independently-declared shapes are wire-compatible.
using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;
using RAcquire = Runner::AgentRunner.RunLeaseAcquireRequest;
using RHeartbeat = Runner::AgentRunner.RunLeaseHeartbeatRequest;
using RRelease = Runner::AgentRunner.RunLeaseReleaseRequest;
using RClaim = Runner::AgentRunner.RunnerClaimRequest;
using RTelemetry = Runner::AgentRunner.HostTelemetrySample;
using RClaimStatus = Runner::AgentRunner.RunnerClaimStatus;
using RGitCapability = Runner::AgentRunner.RunnerGitCapabilityRequest;
using RLogIngest = Runner::AgentRunner.LogIngestRequest;
using RResultPushOutbox = Runner::AgentRunner.MonolithResultPushOutbox;
using RCliLine = Runner::AgentRunner.CliOutputLine;
using RArtifactIngest = Runner::AgentRunner.ArtifactIngestRequest;
using RArtifact = Runner::AgentRunner.RunnerArtifactUpload;
using RArtifactIssue = Runner::AgentRunner.ArtifactTransferIssue;
using RArtifactReport = Runner::AgentRunner.ArtifactTransferReportRequest;
using RRemoteComplete = Runner::AgentRunner.RemoteRunCompletionRequest;
using ROptions = Runner::AgentRunner.RunnerOptions;
using RTaskRunner = Runner::AgentRunner.RemoteTaskRunner;
using RDurableAgentProcess = Runner::AgentRunner.DurableAgentProcess;
using RRemoteCompletionResponse = Runner::AgentRunner.RemoteRunCompletionResponse;
using RReviewDaemon = Runner::AgentRunner.RemoteReviewDaemon;
using RReviewStateStore = Runner::AgentRunner.ReviewStateStore;
using RReviewWorkspace = Runner::AgentRunner.RemoteReviewWorkspace;

namespace AgentStudio.Tests;

/// <summary>
/// RM-5 acceptance, proven in-process: the standalone runner's <b>real</b>
/// <see cref="RClient"/> drives one task through the whole remote lifecycle
/// against the <b>real</b> Task Server endpoints hosted by
/// <see cref="WebApplicationFactory{TEntryPoint}"/> — fenced lease → heartbeat →
/// prompt fetch → log ship → artifact upload → out-of-band completion → release.
///
/// <para>
/// This closes the gap the code review flagged: the transport hinges on the
/// RM-3/RM-4 endpoints and record shapes matching <c>runner/WireModels.cs</c>,
/// which unit tests on either side cannot prove alone. Here the runner's own
/// HTTP client + its independently-declared wire records round-trip through the
/// server's serialization and endpoint logic, and the task physically re-enters
/// the board in <c>5-human-review</c> with the runner's logs and evidence — the
/// acceptance shape ("result + logs appear in the local board"), minus only the
/// physical Hetzner host, which is a deployment detail the runbook covers.
/// </para>
///
/// <para>
/// The project is named <c>agent-runner-01</c> (the acceptance project) but has
/// no saved runner mode, so the in-process <c>TaskRunnerService</c> stays in
/// manual mode and never races the runner for the seeded card.
/// </para>
/// </summary>
// MachineBound: real server/API, git processes, persisted timestamps, and host
// scheduling make these end-to-end cases intentionally machine-dependent.
[Collection(RemoteRunnerSerialCollection.Name)]
[Trait("Category", "MachineBound")]
[Trait("Category", "ReviewFlaky")]
public sealed partial class RemoteRunnerEndToEndTests : IDisposable
{
    private static readonly JsonSerializerOptions ApiJson = CreateApiJson();
    private const string ProjectName = "agent-runner-01";
    private const string RunnerId = "agent-runner-e2e";
    private const string TaskKey = "AGT-RUNNER-E2E";

    private readonly string _workspace;
    private readonly string _watchPath;

    [Fact]
    public async Task Stop_resolves_public_key_and_card_id_to_the_held_remote_attempt()
    {
        const string cardKey = "AGT-3160";
        const string cardId = "remote-stop-card-slug";
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 6, 31, 0, TimeSpan.Zero));
        SeedTask(TaskStates.Progress, cardId, "Remote stop", "Prompt.", publicKey: cardKey);
        SeedTask(TaskStates.Ready, "idle-card", "Idle", "Prompt.");
        using var factory = BuildFactory(
            authorityNow: () => clock.GetUtcNow().UtcDateTime,
            leaseNow: () => clock.GetUtcNow().UtcDateTime,
            clock: clock);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        var acquired = leases.TryAcquire(new RunLeaseAcquireRequest(
            cardKey, RunnerId, "remote runner", "remote-host", 42, "codex"));
        Assert.True(acquired.Granted);
        Assert.Equal("Held", leases.Peek(cardKey).Outcome);
        Assert.NotEqual(cardKey, factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(cardKey)!.TaskKey);

        using var byKey = await http.PostAsync(
            $"/api/tasks/{cardKey}/stop?project={ProjectName}&reason=user&commandId=stop-by-key", null);
        Assert.Equal(HttpStatusCode.Accepted, byKey.StatusCode);
        var receipt = (await byKey.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("taskKey").GetString();
        Assert.Equal(cardKey, receipt);

        using var byId = await http.PostAsync(
            $"/api/tasks/{cardId}/stop?reason=user&commandId=stop-by-id", null);
        Assert.Equal(HttpStatusCode.Accepted, byId.StatusCode);
        Assert.Equal(cardKey, (await byId.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("taskKey").GetString());
        using var byIdReceipt = await http.GetAsync($"/api/tasks/{cardId}/stop/stop-by-id");
        Assert.Equal(HttpStatusCode.OK, byIdReceipt.StatusCode);

        using var renewal = await http.PostAsJsonAsync("/api/runner/lease/renew",
            new RunLeaseHeartbeatRequest(cardKey, acquired.Lease!.LeaseId,
                acquired.Lease.FencingToken, RunnerId,
                AttemptId: acquired.Lease.AttemptId,
                AuthorityEpoch: acquired.Lease.AuthorityEpoch,
                IdempotencyKey: "stop-renewal"));
        Assert.Equal(HttpStatusCode.OK, renewal.StatusCode);
        var renewed = await renewal.Content.ReadFromJsonAsync<RunLeaseResponse>();
        Assert.True(renewed!.Granted);
        Assert.Equal("stop-by-id", renewed.StopRequest?.CommandId);
        Assert.Equal(cardKey, renewed.StopRequest?.TaskKey);

        using var idle = await http.PostAsync("/api/tasks/idle-card/stop", null);
        Assert.Equal(HttpStatusCode.Conflict, idle.StatusCode);
        Assert.Contains("No running attempt", await idle.Content.ReadAsStringAsync());
        using var missing = await http.PostAsync("/api/tasks/missing-card/stop", null);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("Job not found", await missing.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Stop_endpoint_settles_a_local_lease_between_pipeline_steps()
    {
        const string cardKey = "AGT-LOCAL-STOP";
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 6, 31, 0, TimeSpan.Zero));
        SeedTask(TaskStates.Progress, "local-stop-card", "Local stop", "Prompt.", publicKey: cardKey);
        using var factory = BuildFactory(
            authorityNow: () => clock.GetUtcNow().UtcDateTime,
            leaseNow: () => clock.GetUtcNow().UtcDateTime,
            clock: clock);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        var stops = factory.Services.GetRequiredService<RemoteRunStopRequestStore>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var local = new LocalRunClaimAdapter(leases,
            new RunnerIdentity("local-test", "local", "host", "backend", "token", "1"),
            NullLogger.Instance, stops);
        var acquired = local.TryAcquire(cardKey, () => { });
        Assert.True(acquired.Granted);

        using var response = await http.PostAsync(
            $"/api/tasks/{cardKey}/stop?project={ProjectName}&commandId=local-between-steps", null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(local.StopRequested(cardKey));
        local.Release(cardKey);

        Assert.Equal("Free", leases.Peek(cardKey).Outcome);
        Assert.Equal("stopped", authority.GetTaskProjection(cardKey).CurrentRunAttempt?.TerminalOutcome);
        Assert.Equal("settled", stops.GetReceipt("local-between-steps")?.TerminalReason);
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(cardKey)!;
        var feedback = new SteeringFeedbackProjection(authority, stops).Build(card);
        Assert.Contains(feedback.History,
            fact => fact.CommandId == "local-between-steps" && fact.State == "consumed");
    }

    public RemoteRunnerEndToEndTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "atp-runner-e2e-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); }
        catch (Exception ex) { SilentCatch.Note(ex, "Remote runner end-to-end cleanup is best-effort."); }
    }

    [Fact]
    public async Task Server_advertises_artifact_limit_and_records_partial_board_fact()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Artifact policy", "Deliver bounded evidence.");
        // Keep the seeded Progress card stable while this endpoint acceptance
        // inspects the operator timeline, rather than allowing the unrelated
        // boot liveness sweep to move it during server startup.
        var authorityNow = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var factory = BuildFactory(authorityNow: () => authorityNow);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        _ = await client.RegisterAsync("artifact policy runner", "service", ct);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "artifact-host", 4242, "codex"), ct);
        Assert.True(lease.Granted);

        var limits = await client.GetArtifactTransferLimitsAsync(TaskKey, ct);
        Assert.Equal(25L * 1024 * 1024, limits.MaxRequestBodyBytes);
        Assert.True(limits.MaxFileBytes < 20L * 1024 * 1024);

        await client.ReportArtifactTransferAsync(new RArtifactReport(
            TaskKey,
            "partial",
            [new RArtifactIssue(
                "results/playwright/archive/trace.zip",
                18L * 1024 * 1024,
                "upload failed after 3 attempt(s) (HTTP 503)",
                "ArtifactTransferFailed",
                Attempts: 3)],
            lease.Lease!.RunnerId,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            lease.Lease.AttemptId), ct);

        var reportedTask = Assert.Single(factory.Services
            .GetRequiredService<ITaskScanner>()
            .ScanAllJobs()
            .Where(task => string.Equals(task.TaskKey, TaskKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(task.Id, TaskKey, StringComparison.OrdinalIgnoreCase)));
        var partial = Assert.Single(ReadTimelineAt(reportedTask.FolderPath)
            .Where(entry => entry.GetProperty("kind").GetString()
                            == TimelineEventKinds.ResultArtifactsPartial));
        var details = partial.GetProperty("details");
        Assert.Equal("ArtifactTransferFailed", details.GetProperty("typedOutcome").GetString());
        Assert.Equal("3", details.GetProperty("attempts").GetString());
        Assert.Equal("2", details.GetProperty("retryAttempts").GetString());
        Assert.Equal("1", details.GetProperty("notTransferredCount").GetString());
    }

    /// <summary>
    /// AGT-3056: the claim of a review fix round hands the reviewed fenced
    /// result to the runner with its reason, through the runner's own wire
    /// types, and the base stays on the card until a run of it completes.
    /// </summary>
    [Fact]
    public async Task Remote_claim_of_a_fix_round_carries_the_reviewed_result_as_continuation_base()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Fix round", "Original prompt.");
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        var reviewedSha = new string('a', 40);
        var resultRef = Contract.FencedGitRefs.ImmutableResult("run_reviewed", 4, reviewedSha);
        Assert.True(AgentStudio.Runner.ContinuationBaseStore.Save(readyFolder,
            AgentStudio.Runner.ReviewFixRoundBase.Decide(
                "rev_reviewed", resultRef, reviewedSha, new DateTime(2026, 10, 13, 8, 0, 0, DateTimeKind.Utc))!));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/fix-round.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal(resultRef, claim.ContinuationBaseRef);
        Assert.Equal(reviewedSha, claim.ContinuationBaseSha);
        Assert.Equal(Contract.ContinuationBaseReasons.ReviewFixRound, claim.ContinuationBaseReason);
        var progressFolder = Path.Combine(_watchPath, TaskStates.Progress, TaskKey);
        Assert.Equal(resultRef, AgentStudio.Runner.ContinuationBaseStore.Read(progressFolder)?.Ref);
    }

    /// <summary>
    /// AGT-3483: an operator continue without a ref in the prompt starts the
    /// next run from the card's latest result ref. The continue route answers
    /// with that base, and the runner's own claim receives it as the run base
    /// SHA.
    /// </summary>
    [Fact]
    public async Task Remote_claim_after_a_plain_continue_starts_from_the_cards_latest_result()
    {
        SeedTask(TaskStates.HumanReview, TaskKey, "Continue round", "Original prompt.");
        var reviewFolder = Path.Combine(_watchPath, TaskStates.HumanReview, TaskKey);
        var resultSha = new string('d', 40);
        var resultRef = Contract.FencedGitRefs.ImmutableResult("run_delivered", 2, resultSha);
        ReviewSubjectStore.Write(reviewFolder, new ReviewSubjectRecord
        {
            TaskKey = TaskKey,
            RunAttemptId = "run_delivered",
            AttemptChainId = "chain-delivered",
            Project = ProjectName,
            ResultSha = resultSha,
            ImmutableResultRef = resultRef,
            // clock-independent: persisted metadata, never compared with the clock.
            CompletedAtUtc = new DateTimeOffset(2026, 11, 4, 8, 0, 0, TimeSpan.Zero),
        });
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/continue-round.git");

        var continued = await http.PostAsJsonAsync(
            $"/api/tasks/{TaskKey}/continue?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { prompt = "Tighten the error messages.", mode = "steer" });
        Assert.Equal(HttpStatusCode.Accepted, continued.StatusCode);
        var resolved = (await continued.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("base");
        Assert.Equal(resultSha, resolved.GetProperty("sha").GetString());

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal(resultRef, claim.ContinuationBaseRef);
        Assert.Equal(resultSha, claim.ContinuationBaseSha);
        Assert.Equal(Contract.ContinuationBaseReasons.ContinueRoundResult, claim.ContinuationBaseReason);
        Assert.Equal("Tighten the error messages.", claim.RunSpec!.FollowUp!.Prompt.Trim());
    }

    [Fact]
    public async Task A_runner_credential_claims_no_card_outside_its_bound_projects()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Bound elsewhere", "Original prompt.");
        // SM-9: the credential is bound to another project, so this ready card is not its work.
        var runner = new AgentStudio.Security.RunnerPrincipal(RunnerId, ProjectName, "cred-coding",
            new HashSet<string>([AgentStudio.Security.RunnerScopes.Claim], StringComparer.Ordinal))
        {
            Projects = ["another-project"],
        };
        using var factory = BuildFactory(claimingRunner: runner);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/bound-elsewhere.git");

        var claim = await client.ClaimAsync(new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner"), CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));
    }

    [Fact]
    public async Task Continue_during_live_run_preserves_the_brief_and_claims_from_its_delivery()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Queued second continuation", "Original prompt.");
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        var previousSha = new string('a', 40);
        var previousRef = Contract.FencedGitRefs.ImmutableResult("run_reviewed", 1, previousSha);
        Assert.True(ContinuationBaseStore.Save(readyFolder,
            ReviewFixRoundBase.Decide("rev_previous", previousRef, previousSha, DateTime.UnixEpoch)!));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "coding-host", 4242, "codex"));
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal(previousRef, claim.ContinuationBaseRef);

        var continued = await http.PostAsJsonAsync(
            $"/api/tasks/{TaskKey}/continue?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { prompt = "Run the second continuation" });
        Assert.True(continued.StatusCode == HttpStatusCode.Accepted, await continued.Content.ReadAsStringAsync());
        var queued = (await continued.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("queued");
        Assert.Equal("remote-execution", queued.GetProperty("reason").GetString());
        Assert.Equal(1, queued.GetProperty("position").GetInt32());

        var continuedAgain = await http.PostAsJsonAsync(
            $"/api/tasks/{TaskKey}/continue?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { prompt = "Use the final continuation instruction." });
        Assert.True(continuedAgain.StatusCode == HttpStatusCode.Accepted, await continuedAgain.Content.ReadAsStringAsync());
        Assert.Equal("Original prompt.", File.ReadAllText(Path.Combine(readyFolder, "prompt.md")));
        Assert.Equal(claim.RunSpec!.BriefVersion, BriefVersionStore.ReadCurrent(readyFolder));

        var sha = new string('b', 40);
        var completionRequest = new RRemoteComplete(
            claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken,
            RunnerId, "Done", ResultSha: sha, AttemptChainId: claim.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: claim.Lease.AttemptId, AuthorityEpoch: claim.Lease.AuthorityEpoch,
            IdempotencyKey: "older-continuation-completion",
            BaseSha: new string('a', 40),
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                claim.Lease.AttemptId!, claim.Lease.FencingToken, sha),
            ArtifactManifestDigest: new string('c', 64));
        var completion = await client.CompleteRunAsync(completionRequest, CancellationToken.None);

        Assert.Equal(TaskStates.Ready, completion!.TargetState);
        Assert.Null(OlderBriefDeliveryStore.Read(readyFolder));
        var settled = factory.Services.GetRequiredService<AttemptAuthorityService>().GetRun(claim.Lease.AttemptId!);
        Assert.Equal(AttemptLifecycleState.Completed, settled!.State);
        Assert.Equal(sha, settled.ResultSha);
        Assert.Contains("Use the final continuation instruction.", File.ReadAllText(Path.Combine(
            _watchPath, TaskStates.Ready, TaskKey, "pending-intent.json")));
        Assert.Contains(ReadTimelineAt(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)),
            item => item.GetProperty("kind").GetString() == "run-completion-superseded");
        Assert.Null(factory.Services.GetRequiredService<AttemptAuthorityService>()
            .GetTaskProjection(TaskKey).CurrentReviewAttempt);
        var queuedBase = ContinuationBaseStore.Read(Path.Combine(_watchPath, TaskStates.Ready, TaskKey));
        Assert.Equal(completionRequest.ImmutableResultRef, queuedBase?.Ref);
        Assert.Equal(sha, queuedBase?.CommitSha);
        var readyReplay = await client.CompleteRunAsync(completionRequest, CancellationToken.None);
        Assert.Equal(TaskStates.Ready, readyReplay!.TargetState);

        await client.ReleaseLeaseAsync(new RRelease(
            claim.TaskKey!, claim.Lease.LeaseId, claim.Lease.FencingToken, RunnerId,
            claim.Lease.AttemptId, claim.Lease.AuthorityEpoch,
            "older-continuation-release"), CancellationToken.None);
        var next = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "coding-host", 4242, "codex",
            IdempotencyKey: "second-continuation-claim"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, next.Status);
        Assert.Equal("Use the final continuation instruction.", next.RunSpec!.FollowUp!.Prompt);
        Assert.Equal(completionRequest.ImmutableResultRef, next.ContinuationBaseRef);
        Assert.Equal(sha, next.ContinuationBaseSha);
        var oldReplay = await http.PostAsJsonAsync("/api/runner/completion", completionRequest);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, oldReplay.StatusCode);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));
    }

    [Fact]
    public async Task Claim_skips_live_leased_ready_card_and_claims_next_card()
    {
        const string nextKey = "AGT-READY-NEXT";
        SeedTask(TaskStates.Ready, TaskKey, "Live earlier run", "First prompt.", order: 1);
        SeedTask(TaskStates.Ready, nextKey, "Next card", "Second prompt.", order: 2);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var first = scanner.FindJob(TaskKey, _watchPath)!;
        var firstKey = first.Key ?? first.TaskKey ?? first.Id;
        var second = scanner.FindJob(nextKey, _watchPath)!;
        var secondKey = second.Key ?? second.TaskKey ?? second.Id;
        var earlier = factory.Services.GetRequiredService<RunLeaseService>().TryAcquire(
            new RunLeaseAcquireRequest(firstKey, "earlier-runner", "earlier runner", "other-host", 42, "remote-runner"));
        Assert.True(earlier.Granted);

        var claimed = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "coding-host", 4242, "codex", IdempotencyKey: "skip-live-ready"));

        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Equal(secondKey, claimed.TaskKey);
        var rejection = RemoteDispatchRejectionStore.Read(Path.Combine(_watchPath, TaskStates.Ready, TaskKey));
        Assert.Equal("earlier-run-still-leased", rejection?.Code);
        Assert.Contains(earlier.Lease!.AttemptId!, rejection!.Reason);
        Assert.Contains(earlier.Lease.ExpiresAt.ToString("O"), rejection.Reason);
    }

    [Fact]
    public async Task Claim_skips_completion_pending_ready_card_and_claims_next_card_in_same_request()
    {
        // AGT-4774 replay of 6 December: AGT-4745 owned a pending completion
        // at the head of Ready and every claim came back empty.
        const string nextKey = "AGT-READY-NEXT";
        SeedTask(TaskStates.Ready, TaskKey, "Pending completion", "First prompt.", order: 1);
        SeedTask(TaskStates.Ready, nextKey, "Next card", "Second prompt.", order: 2);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var first = ClaimKey(scanner.FindJob(TaskKey, _watchPath)!);
        var secondKey = ClaimKey(scanner.FindJob(nextKey, _watchPath)!);
        var pending = SettleWithPendingCompletion(factory, first);

        var claimed = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "coding-host", 4242, "codex", IdempotencyKey: "skip-completion-pending"));

        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Equal(secondKey, claimed.TaskKey);
        var rejection = RemoteDispatchRejectionStore.Read(Path.Combine(_watchPath, TaskStates.Ready, TaskKey));
        Assert.Equal(RemoteDispatchRejection.CompletionPendingCode, rejection?.Code);
        Assert.Contains(pending.AttemptId, rejection!.Reason);
        Assert.Contains(pending.CompletionPendingSince!.Value.ToString("O"), rejection.Reason);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));

        // AGT-4780: the operator reads both decisions of this claim over the route, not the log.
        using var decisions = JsonDocument.Parse(await http.GetStringAsync(
            $"/api/operator/claim-decisions?runner={RunnerId}&sinceSeconds=900"));
        var entries = decisions.RootElement.GetProperty("decisions").EnumerateArray()
            .Select(entry => (Kind: entry.GetProperty("kind").GetString(), Task: entry.GetProperty("taskKey").GetString(),
                Code: entry.GetProperty("code").GetString())).ToArray();
        Assert.Contains(("rejected", (string?)first, (string?)RemoteDispatchRejection.CompletionPendingCode), entries);
        Assert.Contains(("claimed", (string?)secondKey, (string?)null), entries);
    }

    [Fact]
    public async Task Claim_continues_scan_after_refused_lease_acquire()
    {
        const string nextKey = "AGT-READY-NEXT";
        SeedTask(TaskStates.Ready, TaskKey, "Raced card", "First prompt.", order: 1);
        SeedTask(TaskStates.Ready, nextKey, "Next card", "Second prompt.", order: 2);
        var race = new LeaseRace();
        using var factory = BuildFactory(leaseRace: race);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var first = ClaimKey(scanner.FindJob(TaskKey, _watchPath)!);
        var secondKey = ClaimKey(scanner.FindJob(nextKey, _watchPath)!);
        var request = new RClaim(RunnerId, ProjectName, "coding-host", 4242, "codex",
            IdempotencyKey: "continue-after-refusal");
        var offered = await PreflightOfferAsync(client, request);
        Assert.Equal(first, offered.TaskKey ?? first);

        // Another claimant takes the first card after the scan chose it and
        // before this claim acquires its lease.
        race.Arm("continue-after-refusal", first);
        var claimed = await client.ClaimAsync(WithPreflight(request, offered), CancellationToken.None);

        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Equal(secondKey, claimed.TaskKey);
        Assert.Equal(1, race.Raced);
        var rejection = RemoteDispatchRejectionStore.Read(Path.Combine(_watchPath, TaskStates.Ready, TaskKey));
        Assert.Equal("lease-acquire-refused", rejection?.Code);
        Assert.Contains("racing-runner", rejection!.Reason);
        var replay = await client.ClaimAsync(WithPreflight(request, offered), CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, replay.Status);
        Assert.Equal(claimed.Lease!.AttemptId, replay.Lease!.AttemptId);
    }

    [Fact]
    public async Task Claim_scan_bound_holds_across_a_refused_lease_acquire()
    {
        var pendingKeys = Enumerable.Range(0, RemoteClaimScan.MaxCandidates - 1)
            .Select(index => $"AGT-PENDING-{index:D3}").ToArray();
        const string racedKey = "AGT-RACED";
        const string outsideKey = "AGT-OUTSIDE";
        for (var index = 0; index < pendingKeys.Length; index++)
            SeedTask(TaskStates.Ready, pendingKeys[index], $"Pending {index}", "Prompt.", order: index + 1);
        SeedTask(TaskStates.Ready, racedKey, "Last scanned card", "Prompt.", order: pendingKeys.Length + 1);
        SeedTask(TaskStates.Ready, outsideKey, "Beyond the bound", "Prompt.", order: pendingKeys.Length + 2);
        var race = new LeaseRace();
        using var factory = BuildFactory(leaseRace: race);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        foreach (var key in pendingKeys)
            SettleWithPendingCompletion(factory, ClaimKey(scanner.FindJob(key, _watchPath)!));
        var raced = ClaimKey(scanner.FindJob(racedKey, _watchPath)!);
        var request = new RClaim(RunnerId, ProjectName, "coding-host", 4242, "codex", IdempotencyKey: "bounded-scan");
        var offered = await PreflightOfferAsync(client, request);
        Assert.Equal(raced, offered.TaskKey ?? raced);

        race.Arm("bounded-scan", raced);
        var answer = await client.ClaimAsync(WithPreflight(request, offered), CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, answer.Status);
        Assert.Equal(1, race.Raced);
        Assert.Equal("lease-acquire-refused",
            RemoteDispatchRejectionStore.Read(Path.Combine(_watchPath, TaskStates.Ready, racedKey))?.Code);
        Assert.All(pendingKeys, key => Assert.Equal(RemoteDispatchRejection.CompletionPendingCode,
            RemoteDispatchRejectionStore.Read(Path.Combine(_watchPath, TaskStates.Ready, key))?.Code));
        Assert.Null(RemoteDispatchRejectionStore.Read(Path.Combine(_watchPath, TaskStates.Ready, outsideKey)));
    }

    [Fact]
    public async Task Claim_offers_the_card_behind_two_conflict_held_head_cards_in_the_first_scan()
    {
        // AGT-4815 replay of 8 December: AGT-4797 (conflict owned by its repair)
        // and AGT-4791 (own conflict waiting for its fenced resolution) headed
        // Ready, and AGT-4813 behind them was never offered with 16 free slots.
        const string ownedByRepairKey = "AGT-HELD-BY-REPAIR";
        const string waitingResolutionKey = "AGT-HELD-OWN-RESOLUTION";
        const string claimableKey = "AGT-CLAIMABLE-BEHIND";
        SeedTask(TaskStates.Ready, ownedByRepairKey, "Conflict owned by repair", "Prompt.", order: 10);
        SeedTask(TaskStates.Ready, waitingResolutionKey, "Own conflict waits", "Prompt.", order: 20);
        SeedTask(TaskStates.Ready, claimableKey, "New repair card", "Prompt.", order: 620);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var branch = factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .Get(ProjectName).IntegrationBranch;
        var ownedByRepair = scanner.FindJob(ownedByRepairKey, _watchPath)!;
        var waitingResolution = scanner.FindJob(waitingResolutionKey, _watchPath)!;
        var claimable = ClaimKey(scanner.FindJob(claimableKey, _watchPath)!);

        var repair = LinkIntegrationConflict(ownedByRepair, branch);
        Assert.True(leases.GuardClaim(repair, branch, () => leases.TryAcquire(new RunLeaseAcquireRequest(
            repair.TaskKey, "repair-runner", "repair runner", "other-host", 7, "remote-runner"))).Granted);
        LinkIntegrationConflict(waitingResolution, branch);
        var waitingKey = ClaimKey(waitingResolution);
        var earlier = leases.GuardClaim(waitingResolution, branch, () => leases.TryAcquire(new RunLeaseAcquireRequest(
            waitingKey, "earlier-runner", "earlier runner", "other-host", 42, "remote-runner"))).Lease!;
        leases.Release(new RunLeaseReleaseRequest(earlier.TaskKey, earlier.LeaseId, earlier.FencingToken,
            earlier.RunnerId, earlier.AttemptId, earlier.AuthorityEpoch, "earlier-release"));
        IntegrationConflictOwnershipTests.RecordPublicationCandidate(waitingResolution);

        var request = new RClaim(RunnerId, ProjectName, "coding-host", 4242, "codex", IdempotencyKey: "first-scan");
        var claimed = await ClaimWithSuccessfulPreflightAsync(client, request);

        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Equal(claimable, claimed.TaskKey);
        var byRepair = RemoteDispatchRejectionStore.Read(Path.Combine(_watchPath, TaskStates.Ready, ownedByRepairKey));
        Assert.Equal("linked-integration-conflict", byRepair?.Code);
        Assert.Contains($"owned by card {repair.Id}", byRepair!.Reason);
        var ownResolution = RemoteDispatchRejectionStore.Read(
            Path.Combine(_watchPath, TaskStates.Ready, waitingResolutionKey));
        Assert.Equal("linked-integration-conflict", ownResolution?.Code);
        Assert.Equal(IntegrationConflictOwnership.FencedResolutionHold, ownResolution!.Reason);
        // No lease was taken and released for the waiting card: its attempt is the earlier one.
        Assert.Equal(earlier.AttemptId, authority.GetTaskProjection(waitingKey).CurrentRunAttempt?.AttemptId);

        // The next poll leaves both held cards where they are and spends no attempt on them.
        var next = await client.ClaimAsync(request with { IdempotencyKey = "second-scan" }, CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, next.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, ownedByRepairKey)));
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, waitingResolutionKey)));
        Assert.Equal(earlier.AttemptId, authority.GetTaskProjection(waitingKey).CurrentRunAttempt?.AttemptId);
        using var decisions = JsonDocument.Parse(await http.GetStringAsync(
            $"/api/operator/claim-decisions?runner={RunnerId}&sinceSeconds=900"));
        var entries = decisions.RootElement.GetProperty("decisions").EnumerateArray()
            .Select(entry => (Kind: entry.GetProperty("kind").GetString(), Task: entry.GetProperty("taskKey").GetString(),
                Code: entry.GetProperty("code").GetString())).ToArray();
        Assert.Contains(("rejected", (string?)ClaimKey(ownedByRepair), (string?)"linked-integration-conflict"), entries);
        Assert.Contains(("rejected", (string?)waitingKey, (string?)"linked-integration-conflict"), entries);
        Assert.DoesNotContain(entries, entry => entry.Code == "lease-acquire-refused");
        Assert.Contains(("claimed", (string?)claimable, (string?)null), entries);
    }

    [Fact]
    public async Task Claim_dispatches_the_source_when_its_repair_owner_is_completed()
    {
        const string sourceKey = "AGT-SOURCE-WITH-SETTLED-REPAIR";
        SeedTask(TaskStates.Ready, sourceKey, "Source with settled repair", "Prompt.", order: 10);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        var branch = factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .Get(ProjectName).IntegrationBranch;
        var original = scanner.FindJob(sourceKey, _watchPath)!;
        var repair = LinkIntegrationConflict(original, branch);
        Assert.True(leases.GuardClaim(repair, branch, () => leases.TryAcquire(new RunLeaseAcquireRequest(
            repair.TaskKey, "repair-runner", "repair runner", "other-host", 7, "remote-runner"))).Granted);
        // Simulate a settled repair in a workspace from before ownership cleanup.
        var completed = Path.Combine(_watchPath, TaskStates.Completed, repair.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(completed)!);
        Directory.Move(repair.FolderPath, completed);
        TaskJsonFile.UpdateFieldOrThrow(completed, "state", TaskStates.Completed);
        scanner.InvalidateCache();
        var healed = await ClaimWithSuccessfulPreflightAsync(client,
            new RClaim(RunnerId, ProjectName, "coding-host", 4242, "codex", IdempotencyKey: "released-owner"));
        Assert.Equal(RClaimStatus.Claimed, healed.Status);
        Assert.Equal(ClaimKey(original), healed.TaskKey);
    }

    /// <summary>
    /// A linked integration conflict on a Ready card and its repair card, whose
    /// folder sits outside the lanes so the claim scan never sees it.
    /// </summary>
    private TaskInfo LinkIntegrationConflict(TaskInfo original, string branch)
    {
        var source = IntegrationConflictOwnership.SourceFor(original, branch);
        var repairId = $"repair-integration-delivery-for-{original.Id.ToLowerInvariant()}";
        var folder = Path.Combine(_workspace, "repair-cards", repairId);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = repairId, key = repairId, title = repairId, state = TaskStates.Progress, creationSource = source,
        }));
        var repair = new TaskInfo
        {
            Id = repairId, Key = repairId, TaskKey = repairId, FolderPath = folder, WatchPath = _watchPath,
            ProjectName = ProjectName, State = TaskStates.Progress, CreationSource = source,
        };
        IntegrationConflictOwnership.LinkRepair(repair, original);
        var delivery = new ReviewSubjectRecord
        {
            TaskKey = original.TaskKey, RunAttemptId = $"reviewed-{original.Id}", AttemptChainId = "reviewed-chain",
            ResultSha = new string('a', 40), ImmutableResultRef = $"refs/heads/results/{original.Id}",
        };
        IntegrationConflictOwnership.WriteQuarantine(original, new QuarantinedIntegrationDelivery(
            1, "repair-recorded", delivery, MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Conflict)
                with { PreviousIntegrationSha = new string('b', 40) }, branch, ["shared.txt"], repair.Id,
            source, null));
        foreach (var card in new[] { original, repair })
            Assert.True(AgentStudio.Runner.ContinuationBaseStore.Save(card.FolderPath,
                new AgentStudio.Runner.ContinuationBaseRecord(delivery.ImmutableResultRef!, delivery.ResultSha,
                    "continue-round-result", delivery.RunAttemptId, DateTime.UnixEpoch, RetainUntilIntegrated: true)));
        return repair;
    }

    private static string ClaimKey(TaskInfo task) => task.Key ?? task.TaskKey ?? task.Id;

    /// <summary>A settled attempt whose completion the server has not acknowledged.</summary>
    private static RunAttemptDto SettleWithPendingCompletion(WebApplicationFactory<Program> factory, string taskKey)
    {
        var lease = factory.Services.GetRequiredService<RunLeaseService>().TryAcquire(
            new RunLeaseAcquireRequest(taskKey, "earlier-runner", "earlier runner", "other-host", 42, "remote-runner"));
        Assert.True(lease.Granted);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var settled = authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(lease.Lease!.AttemptId!, lease.Lease.FencingToken,
                lease.Lease.AuthorityEpoch, $"completion:{taskKey}"),
            Outcome = "failed",
            ExecutorId = "earlier-runner",
            LeaseId = lease.Lease.LeaseId,
            RequiresCompletionReceipt = true,
        });
        Assert.Equal(AttemptWriteStatus.Accepted, settled.Status);
        Assert.True(settled.RunAttempt!.CompletionPending);
        return settled.RunAttempt;
    }

    private static async Task<Runner::AgentRunner.RunnerClaimResponse> PreflightOfferAsync(RClient client, RClaim request)
    {
        var offered = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, offered.Status);
        return offered;
    }

    private static RClaim WithPreflight(RClaim request, Runner::AgentRunner.RunnerClaimResponse offered) => request with
    {
        ProjectPreflight = new Runner::AgentRunner.RunnerProjectPreflightReport(
            offered.ProjectId!, offered.RegistrationFingerprint!, true,
            "clone/fetch URLs match registration; write probe succeeded",
            DateTime.UtcNow, offered.RepositoryUrl!, offered.RepositoryUrl!),
    };

    /// <summary>
    /// AGT-4774: lets another claimant take an armed card between the claim
    /// scan's model selection for it and that claim's lease acquire.
    /// </summary>
    internal sealed class LeaseRace
    {
        private readonly object _gate = new();
        private string? _decisionKey;
        private string? _taskKey;

        public int Raced { get; private set; }

        public void Arm(string decisionKey, string taskKey)
        {
            lock (_gate) (_decisionKey, _taskKey) = (decisionKey, taskKey);
        }

        public void RaceIfArmed(AgentStudio.Cli.ModelSelectionCall call, RunLeaseService leases)
        {
            lock (_gate)
            {
                if (_taskKey is null || call.DecisionKey != _decisionKey
                    || !string.Equals(call.Request.TaskKey, _taskKey, StringComparison.OrdinalIgnoreCase))
                    return;
                Assert.True(leases.TryAcquire(new RunLeaseAcquireRequest(
                    _taskKey, "racing-runner", "racing runner", "other-host", 7, "remote-runner")).Granted);
                _taskKey = null;
                Raced++;
            }
        }
    }

    private sealed class LeaseRaceSelection(
        AgentStudio.Cli.IModelSelectionService inner, Func<RunLeaseService> leases, LeaseRace race)
        : AgentStudio.Cli.IModelSelectionService
    {
        public AgentStudio.Cli.ModelSelectionDecision Select(AgentStudio.Cli.ModelSelectionCall call)
        {
            race.RaceIfArmed(call, leases());
            return inner.Select(call);
        }

        public bool IsOperatorSwitchActive(string? cliType) => inner.IsOperatorSwitchActive(cliType);

        public bool RecordExecution(string? selectionId, string? provider = null, bool providerFailure = false)
            => inner.RecordExecution(selectionId, provider, providerFailure);

        public void RecordCodingStart(string? selectionId, DateTime startedAt)
            => inner.RecordCodingStart(selectionId, startedAt);
    }

    [Fact]
    public async Task Claim_with_only_live_leased_ready_card_returns_empty_and_records_rejection_once()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Live earlier run", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var key = task.Key ?? task.TaskKey ?? task.Id;
        var lease = factory.Services.GetRequiredService<RunLeaseService>().TryAcquire(
            new RunLeaseAcquireRequest(key, "earlier-runner", "earlier runner", "other-host", 42, "remote-runner"));
        Assert.True(lease.Granted);

        var request = new RClaim(RunnerId, ProjectName, "coding-host", 4242, "codex");
        Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(request, CancellationToken.None)).Status);
        var first = RemoteDispatchRejectionStore.Read(Path.Combine(_watchPath, TaskStates.Ready, TaskKey));
        Assert.Equal("earlier-run-still-leased", first?.Code);
        Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(request, CancellationToken.None)).Status);
        Assert.Equal(first?.RejectedAtUtc,
            RemoteDispatchRejectionStore.Read(Path.Combine(_watchPath, TaskStates.Ready, TaskKey))?.RejectedAtUtc);
    }

    [Fact]
    public async Task Expired_ready_lease_allows_a_new_claim()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Expired earlier run", "Prompt.");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 6, 31, 0, TimeSpan.Zero));
        using var factory = BuildFactory(
            authorityNow: () => clock.GetUtcNow().UtcDateTime,
            leaseNow: () => clock.GetUtcNow().UtcDateTime,
            clock: clock);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http,
            advertisedAt: clock.GetUtcNow().UtcDateTime);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var key = task.Key ?? task.TaskKey ?? task.Id;
        var lease = factory.Services.GetRequiredService<RunLeaseService>().TryAcquire(
            new RunLeaseAcquireRequest(key, "earlier-runner", "earlier runner", "other-host", 42,
                "remote-runner", RequestedTtlSeconds: 30));
        Assert.True(lease.Granted);
        clock.Advance(TimeSpan.FromSeconds(31));

        var claimed = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "coding-host", 4242, "codex", IdempotencyKey: "expired-ready-takeover"));
        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Equal(key, claimed.TaskKey);
        Assert.NotEqual(lease.Lease!.AttemptId, claimed.Lease?.AttemptId);
        Assert.Null(RemoteDispatchRejectionStore.Read(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));
    }

    [Fact]
    public async Task Ready_card_with_this_hosts_live_lease_occupies_a_host_slot()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Live earlier run", "First prompt.", order: 1);
        SeedTask(TaskStates.Ready, "AGT-HOST-NEXT", "Next card", "Second prompt.", order: 2);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var key = task.Key ?? task.TaskKey ?? task.Id;
        var lease = factory.Services.GetRequiredService<RunLeaseService>().TryAcquire(
            new RunLeaseAcquireRequest(key, RunnerId, ProjectName, "coding-host", 4242,
                "remote-runner") { ClientId = client.ClientId });
        Assert.True(lease.Granted);

        var held = await client.ClaimAsync(new RClaim(RunnerId, ProjectName, "coding-host", 4242,
            "codex") { BootstrapMaxParallelism = 1 }, CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, held.Status);
        Assert.Equal(HostAdmissionReasons.CeilingReached, held.AdmissionReason);
    }

    [Fact]
    public async Task Red_gate_then_second_continuation_then_late_completion_keeps_second_prompt()
    {
        var clock = new FakeTimeProvider();
        var gate = new DelayedRedGate();
        SeedTask(TaskStates.AutoReview, TaskKey, "Two fix rounds", "Original prompt.",
            enteredLaneAt: clock.GetUtcNow().UtcDateTime);
        using var factory = BuildFactory(clock: clock, gateRunner: gate);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http,
            advertisedAt: clock.GetUtcNow().UtcDateTime);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var oldSha = new string('a', 40);
        var reviewFolder = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        ReviewSubjectStore.Write(reviewFolder, new ReviewSubjectRecord
        {
            TaskKey = TaskKey,
            RunAttemptId = "run-old-delivery",
            Project = ProjectName,
            Repository = "https://example.invalid/agent-studio.git",
            ResultSha = oldSha,
            AttemptChainId = "old-delivery",
            Executor = RunnerId,
            LeaseId = "old-delivery",
            FencingToken = 1,
            CompletedAtUtc = clock.GetUtcNow(),
        });
        File.WriteAllText(Path.Combine(reviewFolder, "status.md"),
            "## Summary\nDone.\n\nResult: Success\n\n## Open Items\nNone\n");
        Directory.CreateDirectory(Path.Combine(reviewFolder, "logs"));
        File.WriteAllText(Path.Combine(reviewFolder, "logs", "cli-output.log"),
            "[12:00:00.000] [stdout] [[TASK_DONE]]\n");

        var orchestrator = factory.Services.GetRequiredService<ReviewDecisionOrchestrator>();
        var gateTask = orchestrator.TickOnceAsync(_workspace, CancellationToken.None);
        var gateRequest = await gate.Started.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(oldSha, gateRequest.ExpectedSha);
        var states = factory.Services.GetRequiredService<TaskStateMachine>();
        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        Assert.Equal(MoveJobStatus.Success,
            states.MoveJob(TaskKey, TaskStates.Ready, _watchPath,
                TimelineActors.Human("operator")).Status);
        Assert.NotNull(mutations.SavePendingIntent(TaskKey, ContinueModes.Continue,
            "First fix round", "operator", null, _watchPath));
        var active = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "coding-host", 4242, "codex",
            IdempotencyKey: "first-fix-claim"));
        Assert.Equal(RClaimStatus.Claimed, active.Status);
        Assert.Equal("First fix round", active.RunSpec!.FollowUp!.Prompt);
        gate.Release();
        await gateTask;
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));
        Assert.Contains(ReadTimelineAt(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)),
            item => item.GetProperty("kind").GetString() == "gate-result-superseded");

        Assert.Equal(MoveJobStatus.Success,
            states.MoveJob(TaskKey, TaskStates.Ready, _watchPath,
                TimelineActors.Human("operator")).Status);
        Assert.NotNull(mutations.SavePendingIntent(TaskKey, ContinueModes.Continue,
            "Second fix round", "operator", null, _watchPath));
        var reviewedRef = Contract.FencedGitRefs.ImmutableResult("run-old-delivery", 1, oldSha);
        Assert.True(AgentStudio.Runner.ContinuationBaseStore.Save(
            Path.Combine(_watchPath, TaskStates.Ready, TaskKey),
            AgentStudio.Runner.ReviewFixRoundBase.Decide(
                "rev-old-delivery", reviewedRef, oldSha, clock.GetUtcNow().UtcDateTime)!));
        var newSha = new string('b', 40);
        var lateCompletion = await client.CompleteRunAsync(new RRemoteComplete(
            active.TaskKey!, active.Lease!.LeaseId, active.Lease.FencingToken,
            RunnerId, "Done", ResultSha: newSha, AttemptChainId: active.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: active.Lease.AttemptId, AuthorityEpoch: active.Lease.AuthorityEpoch,
            IdempotencyKey: "late-first-fix-completion", BaseSha: oldSha,
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                active.Lease.AttemptId!, active.Lease.FencingToken, newSha),
            ArtifactManifestDigest: new string('d', 64)), CancellationToken.None);
        Assert.Equal(TaskStates.Ready, lateCompletion!.TargetState);
        Assert.Contains("Second fix round", File.ReadAllText(Path.Combine(
            _watchPath, TaskStates.Ready, TaskKey, "pending-intent.json")));
        Assert.Equal(reviewedRef, AgentStudio.Runner.ContinuationBaseStore.Read(
            Path.Combine(_watchPath, TaskStates.Ready, TaskKey))?.Ref);
        await client.ReleaseLeaseAsync(new RRelease(
            active.TaskKey!, active.Lease.LeaseId, active.Lease.FencingToken, RunnerId,
            active.Lease.AttemptId, active.Lease.AuthorityEpoch,
            "first-fix-release"), CancellationToken.None);
        var next = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "coding-host", 4242, "codex",
            IdempotencyKey: "second-fix-claim"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, next.Status);
        Assert.Equal("Second fix round", next.RunSpec!.FollowUp!.Prompt);
        Assert.Equal(reviewedRef, next.ContinuationBaseRef);
        Assert.Equal(oldSha, next.ContinuationBaseSha);
    }

    [Theory]
    [InlineData("Stopped")]
    [InlineData("MechanicalFallback")]
    [InlineData("EnvironmentFailure")]
    public async Task Ready_completion_preserves_the_review_base_for_the_next_claim(string outcome)
    {
        SeedTask(TaskStates.Ready, TaskKey, "Fix round retry", "Prompt.");
        var resultRef = Contract.FencedGitRefs.ImmutableResult("run_reviewed", 4, new string('a', 40));
        // clock-independent: SavedAtUtc is persisted metadata, never compared with the clock.
        var record = AgentStudio.Runner.ReviewFixRoundBase.Decide(
            "rev_reviewed", resultRef, new string('a', 40), new DateTime(2026, 10, 13, 8, 0, 0, DateTimeKind.Utc))!;
        Assert.True(AgentStudio.Runner.ContinuationBaseStore.Save(
            Path.Combine(_watchPath, TaskStates.Ready, TaskKey), record));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/fix-round.git");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId, outcome,
            Source: ProjectName, AttemptId: claim.Lease.AttemptId,
            AuthorityEpoch: claim.Lease.AuthorityEpoch, IdempotencyKey: "fix-round-complete"), CancellationToken.None);
        Assert.Equal(TaskStates.Ready, completion!.TargetState);
        await client.ReleaseLeaseAsync(new RRelease(
            claim.TaskKey!, claim.Lease.LeaseId, claim.Lease.FencingToken, RunnerId,
            claim.Lease.AttemptId, claim.Lease.AuthorityEpoch, "fix-round-release"), CancellationToken.None);
        var next = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", IdempotencyKey: "next-fix-round"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, next.Status);
        Assert.Equal(resultRef, next.ContinuationBaseRef);
        Assert.Equal(record.CommitSha, next.ContinuationBaseSha);
    }

    [Theory]
    [InlineData("continuation-base-missing")]
    [InlineData("continuation-base-moved")]
    public async Task Unavailable_review_base_escalates_without_another_claim(string reason)
    {
        SeedTask(TaskStates.Ready, TaskKey, "Missing reviewed delivery", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/fix-round.git");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));
        await client.ReleaseLeaseAsync(new RRelease(
            claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId,
            claim.Lease.AttemptId, claim.Lease.AuthorityEpoch, "base-unavailable-release",
            Outcome: reason, Detail: "The reviewed ref is unavailable."), CancellationToken.None);
        var folder = Path.Combine(_watchPath, TaskStates.Escalated, TaskKey);
        Assert.True(Directory.Exists(folder));
        Assert.Contains(reason, File.ReadAllText(Path.Combine(folder, "status.md")));
        var next = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, next.Status);
    }

    [Fact]
    public async Task Remote_claim_stashes_follow_up_and_start_hash_consumes_it_into_run_history()
    {
        const string prompt = "Continue with the operator-approved recovery.";
        SeedTask(TaskStates.Ready, TaskKey, "Remote follow-up", "Original prompt.");
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        File.WriteAllText(
            Path.Combine(readyFolder, "pending-intent.json"),
            JsonSerializer.Serialize(new PendingIntent
            {
                Prompt = prompt,
                Mode = ContinueModes.Steer,
                SavedAt = DateTime.UtcNow.AddMinutes(-1),
                SavedReason = FollowUpQueueReasons.RemoteExecution,
                Author = "human:owner",
            }));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/follow-up.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal("Remote follow-up", claim.RunSpec?.TaskTitle);
        Assert.Equal(prompt, claim.RunSpec!.FollowUp!.Prompt);
        Assert.Equal(claim.Lease!.AttemptId, claim.RunSpec.FollowUp.ClaimId);
        var progressFolder = Path.Combine(_watchPath, TaskStates.Progress, TaskKey);
        Assert.False(File.Exists(Path.Combine(progressFolder, "pending-intent.json")));
        Assert.True(File.Exists(Path.Combine(progressFolder, "pending-intent.consumed.json")));

        var renew = await client.RenewLeaseAsync(new RHeartbeat(
            TaskKey,
            claim.Lease!.LeaseId,
            claim.Lease.FencingToken,
            RunnerId,
            AttemptId: claim.Lease.AttemptId,
            AuthorityEpoch: claim.Lease.AuthorityEpoch,
            IdempotencyKey: $"worker-start:{claim.Lease.AttemptId}",
            StartedPromptSha256: claim.RunSpec.FollowUp.PromptSha256), CancellationToken.None);

        Assert.True(renew.Granted, renew.Message);
        Assert.False(File.Exists(Path.Combine(progressFolder, "pending-intent.consumed.json")));
        var startedRun = Assert.Single(
            factory.Services.GetRequiredService<TaskSessionLog>()
                .ReadSessionEvents(TaskKey, _watchPath),
            row => row.RunAttemptId == claim.Lease.AttemptId);
        Assert.Equal(claim.RunSpec.FollowUp.PromptSha256, startedRun.StartedPromptSha256);
        var timeline = factory.Services.GetRequiredService<TimelineLog>().ReadAll(progressFolder);
        var delivered = Assert.Single(
            timeline,
            row => row.Kind == TimelineEventKinds.FollowUpConsumed);
        Assert.Equal(claim.Lease.AttemptId, delivered.RunId);
        Assert.Equal("steer", delivered.Details!["mode"]);
        Assert.Equal("human:owner", delivered.Details["author"]);
    }

    [Fact]
    public async Task Rejected_worker_start_hash_does_not_renew_backend_lease()
    {
        const string prompt = "Deliver the exact queued follow-up.";
        SeedTask(TaskStates.Ready, TaskKey, "Rejected start hash", "Original prompt.");
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        File.WriteAllText(Path.Combine(readyFolder, "pending-intent.json"),
            JsonSerializer.Serialize(new PendingIntent
            {
                Prompt = prompt,
                Mode = ContinueModes.Steer,
                SavedAt = DateTime.UtcNow.AddMinutes(-1),
                SavedReason = FollowUpQueueReasons.RemoteExecution,
            }));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/rejected-start.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        var lease = claim.Lease!;
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        var originalExpiry = leases.Peek(lease.TaskKey).Lease!.ExpiresAt;
        var heartbeat = new RHeartbeat(
            TaskKey, lease.LeaseId, lease.FencingToken, RunnerId,
            RequestedTtlSeconds: 600,
            AttemptId: lease.AttemptId,
            AuthorityEpoch: lease.AuthorityEpoch,
            IdempotencyKey: $"worker-start:{lease.AttemptId}",
            StartedPromptSha256: new string('0', 64));

        using var rejected = await http.PostAsJsonAsync(
            "/api/runner/lease/renew", heartbeat, ApiJson);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal(originalExpiry, leases.Peek(lease.TaskKey).Lease!.ExpiresAt);
        var progressFolder = Path.Combine(_watchPath, TaskStates.Progress, TaskKey);
        Assert.True(File.Exists(Path.Combine(progressFolder, "pending-intent.consumed.json")));

        var timelinePath = TaskPaths.TimelineLog(progressFolder);
        var originalTimeline = File.Exists(timelinePath) ? File.ReadAllText(timelinePath) : string.Empty;
        if (File.Exists(timelinePath)) File.Delete(timelinePath);
        Directory.CreateDirectory(timelinePath);
        using (var unpersistable = await http.PostAsJsonAsync(
                   "/api/runner/lease/renew", heartbeat with
                   {
                       StartedPromptSha256 = claim.RunSpec!.FollowUp!.PromptSha256,
                   }, ApiJson))
        {
            Assert.Equal(HttpStatusCode.Conflict, unpersistable.StatusCode);
        }
        Assert.Equal(originalExpiry, leases.Peek(lease.TaskKey).Lease!.ExpiresAt);
        Directory.Delete(timelinePath);
        File.WriteAllText(timelinePath, originalTimeline);

        var accepted = await client.RenewLeaseAsync(heartbeat with
        {
            StartedPromptSha256 = claim.RunSpec!.FollowUp!.PromptSha256,
        }, CancellationToken.None);
        Assert.True(accepted.Granted, accepted.Message);
        Assert.True(leases.Peek(lease.TaskKey).Lease!.ExpiresAt > originalExpiry);
        Assert.False(File.Exists(Path.Combine(progressFolder, "pending-intent.consumed.json")));
    }

    [Fact]
    public async Task Remote_claim_transition_failure_rolls_follow_up_back_for_retry()
    {
        const string prompt = "Do not lose this failed claim prompt.";
        SeedTask(TaskStates.Ready, TaskKey, "Failed remote claim", "Original prompt.");
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        File.WriteAllText(
            Path.Combine(readyFolder, "pending-intent.json"),
            JsonSerializer.Serialize(new PendingIntent
            {
                Prompt = prompt,
                Mode = ContinueModes.Continue,
                SavedAt = DateTime.UtcNow,
                SavedReason = FollowUpQueueReasons.RemoteExecution,
            }));
        // A non-directory target is the state machine's explicit, recoverable
        // lane-transition refusal. It occurs after lease acquisition and intent
        // reservation, which exercises the claim rollback boundary.
        File.WriteAllText(Path.Combine(_watchPath, TaskStates.Progress, TaskKey), "blocked");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/follow-up-rollback.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.Contains("claim move refused", claim.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(readyFolder, "pending-intent.json")));
        Assert.False(File.Exists(Path.Combine(readyFolder, "pending-intent.consumed.json")));
    }

    [Fact]
    public async Task Lost_remote_worker_before_start_restores_follow_up_for_the_next_claim()
    {
        const string prompt = "Retry after the lost worker.";
        SeedTask(TaskStates.Ready, TaskKey, "Lost remote worker", "Original prompt.");
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        File.WriteAllText(
            Path.Combine(readyFolder, "pending-intent.json"),
            JsonSerializer.Serialize(new PendingIntent
            {
                Prompt = prompt,
                Mode = ContinueModes.Continue,
                SavedAt = DateTime.UtcNow,
                SavedReason = FollowUpQueueReasons.RemoteExecution,
            }));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/follow-up-retry.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal(claim.Lease!.AttemptId, claim.RunSpec!.FollowUp!.ClaimId);

        var release = await client.ReleaseLeaseAsync(new RRelease(
            TaskKey,
            claim.Lease.LeaseId,
            claim.Lease.FencingToken,
            RunnerId,
            claim.Lease.AttemptId,
            claim.Lease.AuthorityEpoch,
            $"lost-before-start:{claim.Lease.AttemptId}"), CancellationToken.None);

        Assert.Equal("Released", release.Outcome);
        var task = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(TaskKey, _watchPath);
        Assert.NotNull(task);
        Assert.Equal(prompt, task!.PendingIntent!.Prompt);
        Assert.True(File.Exists(Path.Combine(task.FolderPath, "pending-intent.json")));
        Assert.False(File.Exists(Path.Combine(task.FolderPath, "pending-intent.consumed.json")));

    }

    [Fact]
    public async Task Runner_drives_one_task_end_to_end_through_the_server_api()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote runner smoke",
            "Do the remote thing and stop.");
        Directory.CreateDirectory(Path.Combine(_watchPath, "docs", "concepts"));
        File.WriteAllText(
            Path.Combine(_watchPath, "docs", "concepts", "remote-runner.md"),
            "# Remote runner\n");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;

        // 0a. Register the runner identity. The server's X-Client-Id boundary
        //     rejects every write from an unregistered id with 401, so the runner
        //     adopts the server-assigned id before it touches the lease.
        var clientId = await client.RegisterAsync("agent-runner-01 remote", "service", ct);
        Assert.False(string.IsNullOrWhiteSpace(clientId));
        Assert.Equal(clientId, client.ClientId);

        // 0b. Prompt fetch. The runner reads prompt.md over the API (code itself
        //     arrives via git origin, out of scope for an in-process test).
        var prompt = await client.ReadTaskFileAsync(TaskKey, "prompt.md", ct);
        Assert.Equal("Do the remote thing and stop.", prompt);

        // 1. Acquire the fenced lease → this runner may proceed, with a token.
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "claude"), ct);
        Assert.True(lease.Granted, $"lease not granted: {lease.Outcome} {lease.Message}");
        Assert.NotNull(lease.Lease);
        Assert.True(lease.Lease!.FencingToken > 0);
        var leaseId = lease.Lease.LeaseId;
        var token = lease.Lease.FencingToken;
        var noveltyMarker = new Contract.ProtocolNoveltyTelemetry(
            "codex",
            "0.7.0",
            "future.frame",
            1,
            1,
            new string('a', 64)).ToMarker();

        // 2. Heartbeat renews the lease with the fencing token.
        var renew = await client.RenewLeaseAsync(new RHeartbeat(
            TaskKey, leaseId, token, RunnerId, null,
            lease.Lease.AttemptId, lease.Lease.AuthorityEpoch, "e2e-renew-1"), ct);
        Assert.True(renew.Granted, $"renew not granted: {renew.Outcome} {renew.Message}");

        // 3. Ship CLI output — appended to the task's durable logs/cli-output.log.
        var logResp = await client.IngestLogsAsync(new RLogIngest(TaskKey,
        [
            new RCliLine(DateTime.UtcNow, "stdout", "remote runner: starting task"),
            new RCliLine(DateTime.UtcNow, "stdout", "● Read docs/concepts/remote-runner.md"),
            new RCliLine(DateTime.UtcNow, "system", noveltyMarker),
            new RCliLine(DateTime.UtcNow, "stdout", "remote runner: [[TASK_DONE]]"),
        ],
            RunnerId: lease.Lease.RunnerId,
            LeaseId: leaseId,
            FencingToken: token,
            AttemptId: lease.Lease.AttemptId,
            Fence: token,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "e2e-logs-1"), ct);
        Assert.NotNull(logResp);
        Assert.Equal(4, logResp!.Appended);

        // 4. Upload evidence — decoded under the task's results/ folder.
        var content = Convert.ToBase64String(Encoding.UTF8.GetBytes("evidence bytes"));
        var artResp = await client.UploadArtifactsAsync(new RArtifactIngest(TaskKey,
        [
            new RArtifact("runner-evidence--real.txt", content),
        ],
            RunnerId: lease.Lease.RunnerId,
            LeaseId: leaseId,
            FencingToken: token,
            AttemptId: lease.Lease.AttemptId,
            Fence: token,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "e2e-artifacts-1"), ct);
        Assert.NotNull(artResp);
        Assert.Equal(1, artResp!.Uploaded);
        Assert.Contains("results/runner-evidence--real.txt", artResp.Files);

        // 5. Reconcile out-of-band: the card re-enters the local board. AGT-2820
        //    retired the runner-side client for this endpoint - a delivered run
        //    without a terminal sentinel now completes as a delivery bound for
        //    review instead - so the transport is exercised directly here, where
        //    operator chat and external agents still use it.
        var completionResponse = await http.PostAsJsonAsync(
            $"/api/tasks/{TaskKey}/external-completion",
            new ExternalCompletionRequest
            {
                Summary = "Ran on the remote runner; evidence uploaded.",
                Deliverables =
                [
                    new ExternalDeliverable
                    {
                        Path = "results/runner-evidence--real.txt",
                        Note = "runner evidence",
                    },
                ],
                Source = ProjectName,
            },
            ct);
        completionResponse.EnsureSuccessStatusCode();
        var completion = await completionResponse.Content
            .ReadFromJsonAsync<ExternalCompletionResponse>(ct);
        Assert.NotNull(completion);
        Assert.Equal(TaskStates.HumanReview, completion!.TargetState);

        // 6. Release the lease so the slot is free for the next run.
        var release = await client.ReleaseLeaseAsync(new RRelease(
            TaskKey, leaseId, token, RunnerId, lease.Lease.AttemptId, lease.Lease.AuthorityEpoch, "e2e-release-1"), ct);
        Assert.Equal("Released", release.Outcome);

        // The board now shows the finished card in 5-human-review, carrying the
        // runner's shipped logs and uploaded evidence — RM-5 acceptance, proven
        // against the real API rather than asserted from the diff.
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));
        var moved = Path.Combine(_watchPath, TaskStates.HumanReview, TaskKey);
        Assert.True(Directory.Exists(moved), "card did not move to 5-human-review");

        var cliLog = File.ReadAllText(Path.Combine(moved, "logs", "cli-output.log"));
        Assert.Contains("remote runner: starting task", cliLog);
        Assert.Contains("[[TASK_DONE]]", cliLog);
        var protocolDiagnostic = Assert.Single(
            RunnerEventSource.ReadRecords(new TaskInfo { Id = TaskKey, FolderPath = moved }),
            recorded => recorded.Code == "cli-frame-unknown");
        Assert.Equal("diagnostic", protocolDiagnostic.Kind);
        Assert.Equal("codex", protocolDiagnostic.Cli);
        Assert.Equal("warning", protocolDiagnostic.Severity);
        Assert.Contains("future.frame", protocolDiagnostic.Message, StringComparison.Ordinal);

        using var agentReadState = JsonDocument.Parse(File.ReadAllText(WikiAgentReadStore.StatePathFor(
            Path.Combine(_watchPath, "docs"), "concepts/remote-runner.md")));
        var agentReads = agentReadState.RootElement;
        using var movedTask = JsonDocument.Parse(File.ReadAllText(Path.Combine(moved, "task.json")));
        var displayTaskKey = movedTask.RootElement.GetProperty("key").GetString();
        Assert.Equal(1, agentReads.GetProperty("total").GetInt32());
        Assert.Equal(displayTaskKey, agentReads.GetProperty("recent")[0].GetProperty("taskKey").GetString());

        var evidence = File.ReadAllText(Path.Combine(moved, "results", "runner-evidence--real.txt"));
        Assert.Equal("evidence bytes", evidence);

        var status = File.ReadAllText(Path.Combine(moved, "status.md"));
        Assert.Contains(ProjectName, status);
    }

    [Fact]
    public async Task Health_probe_reports_reachable_against_the_live_server()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);

        // The connectivity preflight hits the server's open /healthz route. A live
        // server returns a null reason (reachable); the runbook's readiness check
        // (agent-host --health-check) and the run preflight both branch on this.
        var reason = await client.ProbeHealthAsync(CancellationToken.None);

        Assert.Null(reason);
    }

    [Fact]
    public async Task Recognized_remote_task_done_uses_regular_runner_completion_not_external_completion()
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        SeedTask(TaskStates.Progress, TaskKey, "Remote done", "Make a trivial change.");
        File.Delete(Path.Combine(_watchPath, TaskStates.Progress, TaskKey, "status.md"));

        ReviewRepositoryCompatibilityFixture.Write(_watchPath, "futureCompletionField");
        var summaryOneShot = new StubSummaryOneShot(false, true);
        var writer = new ControllableAtomicJsonFileWriter();
        using var factory = BuildFactory(writer: writer, summaryOneShot: summaryOneShot);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);

        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);
        var commandCounts = new Contract.StatusCommandSummary(20, 4, 5);

        var loggedAt = DateTime.UtcNow;
        await client.IngestLogsAsync(new RLogIngest(TaskKey,
        [
            new RCliLine(loggedAt, "stdout", "Implemented and verified."),
            new RCliLine(loggedAt, "stdout", "[[TASK_DONE]]"),
            new RCliLine(loggedAt, "system",
                new Contract.StatusCommandRunSummary(lease.Lease!.AttemptId!, commandCounts).ToLogLine()),
        ],
            RunnerId: lease.Lease!.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-done-logs"), ct);

        var upload = new RArtifactIngest(TaskKey,
        [
            new RArtifact(
                "deliverables.md",
                Convert.ToBase64String(Encoding.UTF8.GetBytes("# Remote deliverables\n"))),
            new RArtifact(
                "nested/proof.txt",
                Convert.ToBase64String(Encoding.UTF8.GetBytes("remote proof"))),
        ],
            RunnerId: lease.Lease.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-done-artifacts",
            FinalizeResult: true,
            ResultSha: resultSha);
        var artifactUpload = await client.UploadArtifactsAsync(upload, ct);
        Assert.NotNull(artifactUpload);
        Assert.Equal(2, artifactUpload!.Uploaded);
        Assert.True(artifactUpload.ResultDocumentGenerated, artifactUpload.ResultDocumentStatus);
        Assert.Equal("generated", artifactUpload.ResultDocumentStatus);
        Assert.Equal(2, summaryOneShot.Calls);
        Assert.Equal(
            ["results/deliverables.md", "results/nested/proof.txt"],
            artifactUpload.Files);
        var activeFolder = Assert.Single(Directory.GetDirectories(
            _watchPath, TaskKey, SearchOption.AllDirectories));
        var progressStatus = File.ReadAllText(Path.Combine(activeFolder, "status.md"));
        Assert.Contains("Done and verified by the remote result fixture.", progressStatus);
        Assert.DoesNotContain(TaskTransitionService.ResultScaffoldMarker, progressStatus);
        Assert.Equal(resultSha, SummaryAssessmentStore.ReadFor(activeFolder, progressStatus)?.EvidenceVersion?.ResultSha);

        var acknowledgement = await client.UploadArtifactsAsync(upload, ct);
        Assert.True(acknowledgement!.ResultDocumentGenerated, acknowledgement.ResultDocumentStatus);
        Assert.Equal(2, summaryOneShot.Calls);

        var completionRequest = new RRemoteComplete(
            TaskKey,
            lease.Lease!.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            ExitCode: 0,
            ResultSha: resultSha,
            AttemptChainId: lease.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-done-completion",
            BaseSha: "4136f00d4136f00d4136f00d4136f00d4136f00d",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                lease.Lease.AttemptId!,
                lease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            IntegrationBranch: "refs/heads/main");

        var missingAuthority = await http.PostAsJsonAsync(
            "/api/runner/completion", completionRequest with { AttemptId = null }, ct);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, missingAuthority.StatusCode);
        var wrongLease = await http.PostAsJsonAsync(
            "/api/runner/completion", completionRequest with
            {
                LeaseId = "lease-from-another-holder",
                AttemptChainId = "lease-from-another-holder",
                IdempotencyKey = "remote-done-wrong-lease",
            }, ct);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, wrongLease.StatusCode);
        var wrongLeaseResult = await wrongLease.Content.ReadFromJsonAsync<RRemoteCompletionResponse>(ApiJson, ct);
        Assert.Equal(AttemptWriteStatus.StaleFence.ToString(), wrongLeaseResult!.FailureClassification);

        var salvageIsNotResultAuthority = await http.PostAsJsonAsync(
            "/api/runner/completion", completionRequest with
            {
                ResultSha = null,
                SalvageCommitSha = "salvage-is-evidence-only",
                IdempotencyKey = "remote-done-missing-result-sha",
            }, ct);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, salvageIsNotResultAuthority.StatusCode);
        var missingResult = await salvageIsNotResultAuthority.Content.ReadFromJsonAsync<RRemoteCompletionResponse>(ApiJson, ct);
        Assert.Equal(AttemptWriteStatus.Invalid.ToString(), missingResult!.FailureClassification);

        var cardPath = Path.Combine(activeFolder, "task.json");
        var beforeReceipt = File.ReadAllText(cardPath);
        writer.ShouldFail = (path, _) => path == cardPath;
        var failedReceipt = await http.PostAsJsonAsync("/api/runner/completion", completionRequest, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failedReceipt.StatusCode);
        Assert.Equal(beforeReceipt, File.ReadAllText(cardPath));
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        Assert.Equal(AttemptLifecycleState.Leased, authority.GetRun(lease.Lease.AttemptId!)!.State);
        writer.ShouldFail = null;

        var completion = await client.CompleteRunAsync(completionRequest, ct);

        Assert.NotNull(completion);
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        Assert.Equal(lease.Lease.AttemptId, completion.RunAttemptId);
        Assert.False(string.IsNullOrWhiteSpace(completion.ReviewAttemptId));
        Assert.False(string.IsNullOrWhiteSpace(completion.ReviewSubjectId));

        var projection = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{TaskKey}", ApiJson, ct);
        Assert.Equal(resultSha, projection!.CurrentRunAttempt!.ResultSha);
        Assert.Equal(resultSha, projection.CurrentReviewSubject!.ExpectedResultSha);

        ReviewRepositoryCompatibilityFixture.AssertRead(projection.CurrentReviewSubject.Plan!, "futureCompletionField");
        var duplicate = await client.CompleteRunAsync(completionRequest, ct);
        Assert.Equal(completion.ReviewAttemptId, duplicate!.ReviewAttemptId);
        Assert.Equal("duplicate delivery", duplicate.Message);
        var cardReceipt = JsonNode.Parse(File.ReadAllText(
            Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey, "task.json")))!;
        var commandReceipts = cardReceipt["tokenSummary"]!["StatusCommandsByRun"]!.AsObject();
        Assert.Single(commandReceipts);
        Assert.Equal(commandCounts, commandReceipts[lease.Lease.AttemptId!]!.Deserialize<Contract.StatusCommandSummary>());

        var claimReviewResponse = await http.PostAsJsonAsync(
            $"/api/attempts/reviews/{completion.ReviewAttemptId}/claim",
            new ClaimReviewAttemptRequest(completion.ReviewAttemptId!, "review-worker", "review-host", "claim-review", 60), ct);
        claimReviewResponse.EnsureSuccessStatusCode();
        var claimReview = await claimReviewResponse.Content.ReadFromJsonAsync<AttemptWriteResult>(ApiJson, ct);
        Assert.NotNull(claimReview?.ReviewAttempt);

        var reviewWrite = new AttemptWriteReference(
            completion.ReviewAttemptId!,
            claimReview!.ReviewAttempt!.LastFence,
            claimReview.ReviewAttempt.AuthorityEpoch,
            "settle-review-mismatched-sha");
        var mismatchResponse = await http.PostAsJsonAsync(
            $"/api/attempts/reviews/{completion.ReviewAttemptId}/settle",
            new SettleReviewAttemptRequest(reviewWrite, "61306343", ReviewTerminalOutcome.Pass), ct);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, mismatchResponse.StatusCode);
        using (var refused = JsonDocument.Parse(await mismatchResponse.Content.ReadAsStringAsync(ct)))
            Assert.Equal("review-delivery-required", refused.RootElement.GetProperty("code").GetString());
        var stillPending = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{TaskKey}", ApiJson, ct);
        Assert.Equal(AttemptLifecycleState.Leased, stillPending!.CurrentReviewAttempt!.State);
        var moved = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        Assert.True(Directory.Exists(moved));
        Assert.Equal(
            lease.Lease.AttemptId,
            ReviewSubjectStore.Read(moved)!.RunAttemptId);
        Assert.Equal(
            "refs/heads/main",
            ReviewSubjectStore.Read(moved)!.IntegrationBranch);

        var taskJson = File.ReadAllText(Path.Combine(moved, "task.json"));
        using (var completedJson = JsonDocument.Parse(taskJson))
        {
            Assert.Equal(
                "refs/heads/main",
                completedJson.RootElement.GetProperty("integrationBranch").GetString());
        }
        Assert.DoesNotContain("externalCompletion", taskJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(LifecyclePhases.PostProcessingRunning, taskJson, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(moved, "lifecycle.json")));
        var timeline = File.ReadAllText(Path.Combine(moved, "logs", "timeline.jsonl"));
        Assert.Contains("agent_run_finished", timeline);
        Assert.Contains("resultSha", timeline);
        Assert.Contains("idempotencyKey", timeline);
        Assert.Contains($"\"runId\":\"{lease.Lease.AttemptId}\"", timeline, StringComparison.Ordinal);
        Assert.Contains("\"idempotencyKey\":\"lane-completion:remote-done-completion\"", timeline, StringComparison.Ordinal);
        Assert.DoesNotContain("external_completion", timeline);
        Assert.Equal(1, timeline.Split("agent_run_finished", StringSplitOptions.None).Length - 1);
        var status = File.ReadAllText(Path.Combine(moved, "status.md"));
        Assert.Contains("Done and verified by the remote result fixture.", status);
        Assert.DoesNotContain(TaskTransitionService.ResultScaffoldMarker, status);
        Assert.Equal(
            "# Remote deliverables\n",
            File.ReadAllText(Path.Combine(moved, "results", "deliverables.md")));
        Assert.Equal(
            "remote proof",
            File.ReadAllText(Path.Combine(moved, "results", "nested", "proof.txt")));
        Assert.Equal(
            0,
            factory.Services.GetRequiredService<TaskTransitionService>().ResultScaffoldCreatedCount);
    }

    [Fact]
    public async Task In_repo_main_delivery_projects_receive_commits_tokens_and_sha_bound_test_evidence()
    {
        const string teKey = "TE-41";
        var origin = await SeedOriginAsync();
        var repo = Path.Combine(_workspace, "token-economy-repo");
        await GitAsync(_workspace, "clone", origin, repo);
        // -B, not -b: the clone already checked out a local "main" (the bare
        // origin's HEAD points at it), so creating it again must not fail.
        await GitAsync(repo, "checkout", "-B", "main", "origin/main");
        await GitAsync(repo, "config", "user.email", "test@example.invalid");
        await GitAsync(repo, "config", "user.name", "Test");
        var baseSha = (await GitAsync(repo, "rev-parse", "HEAD")).StdOut.Trim();
        await File.WriteAllTextAsync(Path.Combine(repo, "release.txt"), "v0.3.2");
        await GitAsync(repo, "add", "--all");
        await GitAsync(repo, "commit", "-m", "fix(TE-41): publish v0.3.2");
        var resultSha = (await GitAsync(repo, "rev-parse", "HEAD")).StdOut.Trim();
        // Reproduce TE: the task itself publishes main before completion.
        await GitAsync(repo, "push", "origin", "HEAD:main");

        var teWatchPath = Path.Combine(repo, ".orchestrator", "jobs");
        var progressFolder = Path.Combine(teWatchPath, "tasks", "000", teKey);
        Directory.CreateDirectory(progressFolder);
        await File.WriteAllTextAsync(Path.Combine(progressFolder, "task.json"), JsonSerializer.Serialize(new
        {
            id = teKey,
            key = teKey,
            title = "Release token economy",
            state = TaskStates.Progress,
            order = 1,
            agent = "codex",
            kind = TaskKinds.Task,
            cliType = "codex",
            model = "gpt-5.6-codex",
            provenance = new
            {
                branch = "task/TE-41",
                @base = (string?)null,
                transitions = new[]
                {
                    new
                    {
                        lane = TaskStates.Progress,
                        atUtc = DateTime.UtcNow,
                        workBranchHead = baseSha,
                    },
                },
            },
        }));
        await File.WriteAllTextAsync(Path.Combine(progressFolder, "prompt.md"), "Release and verify.");
        await File.WriteAllTextAsync(Path.Combine(progressFolder, "status.md"), "Result: pending.");

        using var factory = BuildFactory(
            repositoryPath: repo,
            primaryProjectName: "Token Economy",
            primaryWatchPath: teWatchPath);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync("Token Economy", "service", CancellationToken.None);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(teKey, RunnerId, "Token Economy", "hetzner-test", 4242, "codex"),
            CancellationToken.None);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);

        var immutableRef = Contract.FencedGitRefs.ImmutableResult(
            lease.Lease!.AttemptId!,
            lease.Lease.FencingToken,
            resultSha);
        await GitAsync(repo, "push", "origin", $"{resultSha}:{immutableRef}");
        var inspectedRange = factory.Services.GetRequiredService<GitService>()
            .InspectRemoteDeliveryCommitRange(
                repo,
                immutableRef,
                resultSha,
                "refs/heads/main",
                baseSha);
        Assert.True(inspectedRange.Success, inspectedRange.Warning);
        Assert.Equal(resultSha, Assert.Single(inspectedRange.Commits).Sha);
        var usageFrame = JsonSerializer.Serialize(new
        {
            type = "turn.completed",
            usage = new
            {
                input_tokens = 1200,
                cached_input_tokens = 800,
                output_tokens = 300,
                reasoning_output_tokens = 100,
            },
        });
        await client.IngestLogsAsync(new RLogIngest(teKey,
        [
            new RCliLine(DateTime.UtcNow, "stdout", usageFrame),
            new RCliLine(DateTime.UtcNow, "stdout", "[[TASK_DONE]]"),
        ],
            RunnerId: lease.Lease.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "te-41-log"), CancellationToken.None);

        var postSteps = Path.Combine(progressFolder, "post-steps");
        Directory.CreateDirectory(postSteps);
        await File.WriteAllTextAsync(
            Path.Combine(postSteps, "build-test-gate-1.log"),
            "verdict=Ok exit=0 signal=n/a durationMs=1000\n"
            + "gateId=post-build-test-gate failureKind=None failureFingerprint=n/a\n"
            + "gateRunId=te-gate startedAtUtc=2026-08-11T14:30:00Z completedAtUtc=2026-08-11T14:31:00Z\n"
            + $"repository=token-economy expectedSha={resultSha} testedSha={resultSha}\n"
            + "reason=All selected commands passed.\n");

        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            teKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: "Token Economy",
            ExitCode: 0,
            ResultSha: resultSha,
            AttemptChainId: lease.Lease.LeaseId,
            Repository: origin,
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "te-41-completion",
            BaseSha: baseSha,
            ImmutableResultRef: immutableRef,
            ArtifactManifestDigest: new string('a', 64),
            IntegrationBranch: "refs/heads/main"), CancellationToken.None);

        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        var moved = progressFolder;
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var task = scanner.FindJob(teKey, teWatchPath);
        Assert.NotNull(task);
        Assert.Equal(resultSha, Assert.Single(task!.Commits).Sha);

        using var taskJson = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(moved, "task.json")));
        var tokenSummary = taskJson.RootElement.GetProperty("tokenSummary");
        Assert.Equal(1, tokenSummary.GetProperty("Calls").GetInt32());
        Assert.Equal(400, tokenSummary.GetProperty("InputTokens").GetInt64());
        Assert.Equal(300, tokenSummary.GetProperty("OutputTokens").GetInt64());
        Assert.Equal(800, tokenSummary.GetProperty("CacheReadTokens").GetInt64());
        // AGT-2986: the receipt row carries the executing runner and CLI, and
        // the workspace timeline aggregates it next to local usage.
        var receiptCall = Assert.Single(tokenSummary.GetProperty("Entries").EnumerateArray().ToList());
        Assert.Equal(RunnerId, receiptCall.GetProperty("Host").GetString());
        Assert.Equal("codex", receiptCall.GetProperty("CliType").GetString());
        // The window ends at the start of the current bucket, so evaluate it
        // one bucket later to include the usage frame ingested just now.
        var timeline = factory.Services.GetRequiredService<ITokenAggregator>()
            .WorkspaceTimeline(
                [("Token Economy", teWatchPath)],
                windowHours: 24,
                bucketMinutes: 60,
                nowUtc: receiptCall.GetProperty("Ts").GetDateTime().AddHours(1));
        var timelineProject = Assert.Single(timeline.Projects);
        Assert.Equal(1500, timelineProject.Total);
        Assert.Equal(400, timelineProject.Input);
        Assert.Equal(800, timelineProject.CacheRead);
        Assert.Equal(RunnerId, Assert.Single(timeline.Models).Host);

        var evidence = factory.Services
            .GetRequiredService<TestRunService>()
            .BuildLookup([task])[task.TaskKey];
        Assert.Equal("proven", evidence.EvidenceState);
        Assert.Equal("perfect", evidence.MatchQuality);
        Assert.Equal(resultSha, Assert.Single(evidence.Sources).Commit);

        // Reproduce the historical TE-41 card, then prove the bounded boot
        // sweep restores both receipts from its fenced review subject and log.
        var jsonPath = Path.Combine(moved, "task.json");
        var historical = JsonNode.Parse(await File.ReadAllTextAsync(jsonPath))!.AsObject();
        historical["commits"] = new JsonArray();
        historical["commit"] = null;
        historical["tokenSummary"] = null;
        await File.WriteAllTextAsync(jsonPath, historical.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
        }));
        var legacySubject = ReviewSubjectStore.Read(moved);
        Assert.NotNull(legacySubject);
        ReviewSubjectStore.Write(moved, legacySubject! with
        {
            Version = 2,
            BaseSha = null,
        });
        scanner.InvalidateCache();
        var historicalTask = scanner.FindJob(teKey, teWatchPath);
        Assert.Contains(baseSha, RemoteCompletionAttributionSweep.BaseCandidates(
            historicalTask!,
            ReviewSubjectStore.Read(moved)!));
        var sweep = new RemoteCompletionAttributionSweep(
            scanner,
            factory.Services.GetRequiredService<GitService>(),
            factory.Services.GetRequiredService<TaskMutationService>(),
            factory.Services.GetRequiredService<RemoteTokenReceiptService>(),
            Path.Combine(_workspace, "te-backfill-report.json"),
            DateTimeOffset.UtcNow,
            NullLogger<RemoteCompletionAttributionSweep>.Instance);

        var report = sweep.RunOnce();

        Assert.Equal(1, report.RepairedCommitTasks);
        Assert.Equal(1, report.RepairedTokenTasks);
        Assert.Equal(0, report.UnresolvedTasks);
        var repaired = scanner.FindJob(teKey, teWatchPath);
        Assert.Equal(resultSha, Assert.Single(repaired!.Commits).Sha);
        using var repairedJson = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath));
        Assert.Equal(1500, repairedJson.RootElement
            .GetProperty("tokenSummary")
            .GetProperty("TotalTokens")
            .GetInt64());
        var repairedEvidence = factory.Services
            .GetRequiredService<TestRunService>()
            .BuildLookup([repaired])[repaired.TaskKey];
        Assert.Equal("proven", repairedEvidence.EvidenceState);
    }

    [Fact]
    public async Task Remote_result_finalization_exhaustion_is_typed_degraded_before_scaffold_fallback()
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        SeedTask(TaskStates.Progress, TaskKey, "Remote summary gap", "Make a trivial change.");
        File.Delete(Path.Combine(_watchPath, TaskStates.Progress, TaskKey, "status.md"));

        var summaryOneShot = new StubSummaryOneShot(false);
        using var factory = BuildFactory(summaryOneShot: summaryOneShot);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);

        await client.IngestLogsAsync(new RLogIngest(TaskKey,
        [
            new RCliLine(DateTime.UtcNow, "stdout", "Implemented and verified."),
            new RCliLine(DateTime.UtcNow, "stdout", "[[TASK_DONE]]"),
        ],
            RunnerId: lease.Lease!.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-missing-summary-logs"), ct);
        var artifactUpload = await client.UploadArtifactsAsync(new RArtifactIngest(TaskKey,
        [
            new RArtifact(
                "proof.txt",
                Convert.ToBase64String(Encoding.UTF8.GetBytes("remote proof"))),
        ],
            RunnerId: lease.Lease.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-missing-summary-artifacts",
            FinalizeResult: true), ct);
        Assert.NotNull(artifactUpload);
        Assert.False(artifactUpload!.ResultDocumentGenerated);
        Assert.StartsWith("degraded:", artifactUpload.ResultDocumentStatus);
        Assert.Contains("summary fixture failed", artifactUpload.ResultDocumentStatus);
        Assert.Equal(3, summaryOneShot.Calls);
        var canonicalTaskKey = Assert.Single(factory.Services
            .GetRequiredService<ITaskScanner>()
            .ScanAllJobs(), item => item.Id == TaskKey).TaskKey;
        var summaryState = factory.Services
            .GetRequiredService<SummaryGenerationService>()
            .GetState(canonicalTaskKey);
        Assert.NotNull(summaryState);
        Assert.Equal(TaskSummaryStatus.Degraded, summaryState.Status);
        Assert.Equal(3, summaryState.Attempt);
        Assert.Equal(3, summaryState.MaxAttempts);
        var activeFolder = Assert.Single(Directory.GetDirectories(
            _watchPath, TaskKey, SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(activeFolder, "status.md")));

        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            ExitCode: 0,
            ResultSha: resultSha,
            AttemptChainId: lease.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-missing-summary-completion",
            BaseSha: "4136f00d4136f00d4136f00d4136f00d4136f00d",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                lease.Lease.AttemptId!,
                lease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            IntegrationBranch: "refs/heads/main"), ct);

        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        var moved = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        var status = File.ReadAllText(Path.Combine(moved, "status.md"));
        Assert.Contains(TaskTransitionService.ResultScaffoldMarker, status);
        Assert.Equal("remote proof", File.ReadAllText(Path.Combine(moved, "results", "proof.txt")));
        Assert.Equal(
            1,
            factory.Services.GetRequiredService<TaskTransitionService>().ResultScaffoldCreatedCount);
    }

    [Fact]
    public async Task Cancelled_remote_summary_still_acknowledges_the_result_and_a_later_retry_publishes_it()
    {
        // AGT-2850, observed 16.09.2026 (AGT-2847): the Haiku summary one-shot sat
        // in the host load throttle until the upload request was aborted, so a
        // finished run was acknowledged as lost and requeued. A cancelled
        // summary must cost nothing but the summary.
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        SeedTask(TaskStates.Progress, TaskKey, "Remote summary cancelled", "Make a trivial change.");
        File.Delete(Path.Combine(_watchPath, TaskStates.Progress, TaskKey, "status.md"));

        var summaryOneShot = new CancellingSummaryOneShot(cancelledCalls: 3);
        using var factory = BuildFactory(summaryOneShot: summaryOneShot);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "claude"), ct);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);

        await client.IngestLogsAsync(new RLogIngest(TaskKey,
        [
            new RCliLine(DateTime.UtcNow, "stdout", "Implemented and verified."),
            new RCliLine(DateTime.UtcNow, "stdout", "[[TASK_DONE]]"),
        ],
            RunnerId: lease.Lease!.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-cancelled-summary-logs"), ct);

        // 1. The delivered result is acknowledged even though every summary
        //    attempt died with the throttle's TaskCanceledException.
        var artifactUpload = await client.UploadArtifactsAsync(new RArtifactIngest(TaskKey,
        [
            new RArtifact(
                "proof.txt",
                Convert.ToBase64String(Encoding.UTF8.GetBytes("remote proof"))),
        ],
            RunnerId: lease.Lease.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-cancelled-summary-artifacts",
            FinalizeResult: true,
            ResultSha: resultSha), ct);
        Assert.NotNull(artifactUpload);
        Assert.Equal(1, artifactUpload!.Uploaded);
        Assert.Equal(["results/proof.txt"], artifactUpload.Files);
        Assert.False(artifactUpload.ResultDocumentGenerated);
        Assert.StartsWith("degraded:", artifactUpload.ResultDocumentStatus);
        Assert.Equal(3, summaryOneShot.SummaryCalls);

        var scanner = factory.Services.GetRequiredService<ITaskScanner>();
        var delivered = Assert.Single(scanner.ScanAllJobs(), item => item.Id == TaskKey);
        var timeline = factory.Services.GetRequiredService<TimelineLog>();
        Assert.StartsWith(
            "Summary pending (degraded:",
            Assert.Single(
                timeline.ReadAll(delivered.FolderPath),
                row => row.Kind == TimelineEventKinds.ResultSummaryPending).Summary);
        var finalization = factory.Services.GetRequiredService<RemoteResultFinalizationService>();
        Assert.Equal(delivered.TaskKey, Assert.Single(finalization.Pending).TaskKey);

        // 2. The acknowledged run completes normally and reaches Auto Review.
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            ExitCode: 0,
            ResultSha: resultSha,
            AttemptChainId: lease.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-cancelled-summary-completion",
            BaseSha: "4136f00d4136f00d4136f00d4136f00d4136f00d",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                lease.Lease.AttemptId!,
                lease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            IntegrationBranch: "refs/heads/main"), ct);
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        var reviewFolder = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        Assert.Equal("remote proof", File.ReadAllText(Path.Combine(reviewFolder, "results", "proof.txt")));
        Assert.Contains(
            TaskTransitionService.ResultScaffoldMarker,
            File.ReadAllText(Path.Combine(reviewFolder, "status.md")));

        // 3. The owed summary comes due once the host recovers and replaces the
        //    scaffold in the card's CURRENT lane folder.
        Assert.Equal(1, await finalization.RunDueRetriesAsync(DateTime.UtcNow.AddMinutes(10), ct));
        Assert.Empty(finalization.Pending);
        Assert.Equal(4, summaryOneShot.SummaryCalls);
        var published = File.ReadAllText(Path.Combine(reviewFolder, "status.md"));
        Assert.DoesNotContain(TaskTransitionService.ResultScaffoldMarker, published);
        Assert.Contains("Done and verified by the remote result fixture.", published);
        Assert.Equal(resultSha, SummaryAssessmentStore.ReadFor(reviewFolder, published)?.EvidenceVersion?.ResultSha);
    }

    [Fact]
    public async Task Coding_done_without_base_sha_requeues_with_the_salvage_fence_before_review_is_created()
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        const string fenceBranch = "agent-studio/salvage/runner-e2e/AGT-RUNNER-E2E/run-1/fence-1/589c462f";
        SeedTask(TaskStates.Progress, TaskKey, "Remote done without envelope", "Make a trivial change.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);

        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);

        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease!.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            ExitCode: 0,
            SalvageBranch: fenceBranch,
            SalvageCommitSha: resultSha,
            SalvageBranchUrl: "https://example.invalid/fence/run-1",
            ResultSha: resultSha,
            AttemptChainId: lease.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-done-without-base-sha",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                lease.Lease.AttemptId!,
                lease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"), ct);

        Assert.NotNull(completion);
        Assert.Equal("delivery-failed", completion!.Outcome);
        Assert.Equal(TaskStates.Ready, completion.TargetState);
        Assert.Contains("BaseSha", completion.Message, StringComparison.Ordinal);

        var projection = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{TaskKey}", ApiJson, ct);
        Assert.NotNull(projection);
        Assert.Equal(AttemptLifecycleState.Failed, projection.CurrentRunAttempt!.State);
        Assert.Equal("delivery-failed", projection.CurrentRunAttempt.TerminalOutcome);
        Assert.Contains("result envelope", projection.CurrentRunAttempt.TerminalReason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(resultSha, projection.CurrentRunAttempt.ResultSha);
        Assert.Null(projection.CurrentRunAttempt.ResultEnvelope);
        Assert.Null(projection.CurrentReviewSubject);
        Assert.Empty(projection.ReviewAttempts);

        var ready = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        Assert.True(Directory.Exists(ready));
        var status = File.ReadAllText(Path.Combine(ready, "status.md"));
        Assert.Contains("Delivery status: `delivery-failed`", status);
        Assert.Contains("Envelope attempt: 1/2", status);
        Assert.Contains(fenceBranch, status);
        Assert.Contains("automatically requeued to `2-ready`", status);
        Assert.DoesNotContain("cannot be materialized", status, StringComparison.OrdinalIgnoreCase);
        var retryPrompt = File.ReadAllText(Path.Combine(ready, "prompt.md"));
        Assert.Contains("Automatic remote delivery retry", retryPrompt);
        Assert.Contains(fenceBranch, retryPrompt);
        Assert.Contains("BaseSha", retryPrompt);
        using var taskJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(ready, "task.json")));
        var failureState = taskJson.RootElement.GetProperty("remoteDeliveryFailure");
        Assert.Equal("delivery-failed", failureState.GetProperty("status").GetString());
        Assert.Equal(1, failureState.GetProperty("consecutiveAttempts").GetInt32());
        Assert.Equal(fenceBranch, failureState.GetProperty("fenceBranch").GetString());
        var timeline = File.ReadAllText(Path.Combine(ready, "logs", "timeline.jsonl"));
        Assert.Contains("\"status\":\"delivery-failed\"", timeline);
        Assert.Contains("\"deliveryAction\":\"requeue\"", timeline);
        Assert.DoesNotContain("\"status\":\"done\"", timeline);
        Assert.Empty(factory.Services.GetRequiredService<AttemptAuthorityService>()
            .TerminalizeLegacyReviewSubjectsWithoutResultEnvelope());
    }

    [Fact]
    public async Task Second_consecutive_envelope_failure_escalates_as_unverified_delivery()
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        const string firstFence = "agent-studio/salvage/runner-e2e/AGT-RUNNER-E2E/run-1/fence-1/589c462f";
        const string secondFence = "agent-studio/salvage/runner-e2e/AGT-RUNNER-E2E/run-2/fence-2/589c462f";
        SeedTask(TaskStates.Progress, TaskKey, "Repeated envelope failure", "Make a trivial change.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync(ProjectName, "service", CancellationToken.None);

        var firstLease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"),
            CancellationToken.None);
        Assert.True(firstLease.Granted);
        var first = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            firstLease.Lease!.LeaseId,
            firstLease.Lease.FencingToken,
            RunnerId,
            "Blocked",
            Reason: "Stable still runs the pre-fix binary.",
            Source: ProjectName,
            SalvageBranch: firstFence,
            SalvageCommitSha: resultSha,
            ResultSha: resultSha,
            AttemptChainId: firstLease.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: firstLease.Lease.AttemptId,
            AuthorityEpoch: firstLease.Lease.AuthorityEpoch,
            IdempotencyKey: "first-envelope-failure",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                firstLease.Lease.AttemptId!,
                firstLease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
            CancellationToken.None);
        Assert.Equal(TaskStates.Ready, first!.TargetState);

        var release = await client.ReleaseLeaseAsync(new RRelease(
            TaskKey,
            firstLease.Lease.LeaseId,
            firstLease.Lease.FencingToken,
            RunnerId,
            firstLease.Lease.AttemptId,
            firstLease.Lease.AuthorityEpoch,
            "release-after-first-envelope-failure"), CancellationToken.None);
        Assert.Equal("Released", release.Outcome);

        var secondLease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"),
            CancellationToken.None);
        Assert.True(secondLease.Granted);
        var moved = await factory.Services.GetRequiredService<TaskTransitionService>().MoveAsync(
            TaskKey,
            TaskStates.Progress,
            _watchPath,
            CancellationToken.None,
            cause: "remote-runner:test-second-envelope-attempt",
            authorityWrite: new AttemptWriteReference(
                secondLease.Lease!.AttemptId!,
                secondLease.Lease.FencingToken,
                secondLease.Lease.AuthorityEpoch,
                "lane-claim:second-envelope-attempt"),
            suppressProductExecution: true);
        Assert.Equal(MoveJobStatus.Success, moved.Status);

        var second = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            secondLease.Lease.LeaseId,
            secondLease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            SalvageBranch: secondFence,
            SalvageCommitSha: resultSha,
            ResultSha: resultSha,
            AttemptChainId: secondLease.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: secondLease.Lease.AttemptId,
            AuthorityEpoch: secondLease.Lease.AuthorityEpoch,
            IdempotencyKey: "second-envelope-failure",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                secondLease.Lease.AttemptId!,
                secondLease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"),
            CancellationToken.None);

        Assert.NotNull(second);
        Assert.Equal("delivery-failed", second!.Outcome);
        Assert.Equal(TaskStates.Escalated, second.TargetState);
        var escalated = Path.Combine(_watchPath, TaskStates.Escalated, TaskKey);
        var status = File.ReadAllText(Path.Combine(escalated, "status.md"));
        Assert.Contains(firstFence, status);
        Assert.Contains(secondFence, status);
        Assert.Contains("Envelope attempt: 2/2", status);
        Assert.Contains("category `unverified-delivery`", status);
        using var taskJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(escalated, "task.json")));
        Assert.Equal(
            2,
            taskJson.RootElement
                .GetProperty("remoteDeliveryFailure")
                .GetProperty("consecutiveAttempts")
                .GetInt32());
        var decision = Assert.Single(ReviewDecisionLog.ReadAll(_workspace, ProjectName));
        Assert.Equal(ReviewDecisionKind.Escalate, decision.Kind);
        Assert.Contains("[unverified-delivery]", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Remote_blocked_without_reason_goes_to_escalated_with_a_stated_diagnostic()
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        const string baseSha = "4136f00d4136f00d4136f00d4136f00d4136f00d";
        SeedTask(TaskStates.Progress, TaskKey, "Remote blocked", "Try the requested operation.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync(ProjectName, "service", CancellationToken.None);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"),
            CancellationToken.None);
        Assert.True(lease.Granted);

        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease!.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Blocked",
            Reason: null,
            Source: ProjectName,
            ResultSha: resultSha,
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "blocked-without-reason",
            BaseSha: baseSha,
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                lease.Lease.AttemptId!,
                lease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"), CancellationToken.None);

        Assert.NotNull(completion);
        Assert.Equal(TaskStates.Escalated, completion!.TargetState);
        Assert.Contains("reported that it could not continue", completion.Message, StringComparison.OrdinalIgnoreCase);
        var folder = Path.Combine(_watchPath, TaskStates.Escalated, TaskKey);
        Assert.True(Directory.Exists(folder));
        var status = File.ReadAllText(Path.Combine(folder, "status.md"));
        Assert.Contains("agent-blocked", status);
        Assert.Contains("reported that it could not continue", status, StringComparison.OrdinalIgnoreCase);
        var decision = Assert.Single(ReviewDecisionLog.ReadAll(_workspace, ProjectName));
        Assert.Equal(ReviewDecisionKind.Escalate, decision.Kind);
        Assert.Contains("[agent-blocked]", decision.Reason);
    }

    [Fact]
    public async Task Remote_claim_environment_failure_retries_twice_then_escalates_with_last_reason()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Clone failure budget", "Implement the task.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/website.git");

        for (var attempt = 1; attempt <= RemoteClaimFailureBudget.MaxAttempts; attempt++)
        {
            var request = new RClaim(
                RunnerId,
                ProjectName,
                "hetzner-test",
                4242,
                "remote-runner",
                IdempotencyKey: $"environment-claim-{attempt}");
            var claim = attempt == 1
                ? await ClaimWithSuccessfulPreflightAsync(client, request)
                : await client.ClaimAsync(request, CancellationToken.None);
            Assert.Equal(RClaimStatus.Claimed, claim.Status);

            var completion = await client.CompleteRunAsync(new RRemoteComplete(
                claim.TaskKey!,
                claim.Lease!.LeaseId,
                claim.Lease.FencingToken,
                RunnerId,
                "EnvironmentFailure",
                Reason: "clone failed: 403 agent-orc/website",
                Source: ProjectName,
                AttemptId: claim.Lease.AttemptId,
                AuthorityEpoch: claim.Lease.AuthorityEpoch,
                IdempotencyKey: $"environment-completion-{attempt}"), CancellationToken.None);
            await client.ReleaseLeaseAsync(new RRelease(
                claim.TaskKey!,
                claim.Lease.LeaseId,
                claim.Lease.FencingToken,
                RunnerId,
                claim.Lease.AttemptId,
                claim.Lease.AuthorityEpoch,
                $"environment-release-{attempt}"), CancellationToken.None);

            var expectedState = attempt < RemoteClaimFailureBudget.MaxAttempts
                ? TaskStates.Ready
                : TaskStates.Escalated;
            Assert.Equal(expectedState, completion!.TargetState);
            Assert.True(Directory.Exists(Path.Combine(_watchPath, expectedState, TaskKey)));
        }

        var escalated = Path.Combine(_watchPath, TaskStates.Escalated, TaskKey);
        var status = File.ReadAllText(Path.Combine(escalated, "status.md"));
        Assert.Contains("runner-environment-broken", status);
        Assert.Contains("3/3", status);
        Assert.Contains("clone failed: 403 agent-orc/website", status);

        var noFourthClaim = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner"),
            CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, noFourthClaim.Status);
    }

    [Fact]
    public async Task Infrastructure_release_retries_immediately_then_escalates_without_grace()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Broken worktree", "Prompt.");
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var claim = attempt == 1
                ? await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
                    RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []))
                : await client.ClaimAsync(new RClaim(
                    RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []), CancellationToken.None);
            Assert.Equal(RClaimStatus.Claimed, claim.Status);
            await client.ReleaseLeaseAsync(new RRelease(
                claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId,
                claim.Lease.AttemptId, claim.Lease.AuthorityEpoch,
                $"release:broken-worktree:{attempt}",
                Outcome: "runner-environment-preparation-failed",
                Detail: "fatal: not a git repository"), CancellationToken.None);
            var lane = attempt == 3 ? TaskStates.Escalated : TaskStates.Ready;
            Assert.True(Directory.Exists(Path.Combine(_watchPath, lane, TaskKey)));
        }

        var status = File.ReadAllText(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey, "status.md"));
        Assert.Contains("runner-environment-broken", status);
        Assert.Contains("fingerprint=", status);
        using var management = factory.CreateClient();
        management.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var visible = await management.GetFromJsonAsync<Contract.RunnerInfrastructureFailureDto[]>(
            "/api/v1/management/runner-infrastructure-failures", ApiJson);
        var failure = Assert.Single(visible!);
        Assert.Equal(3, failure.Attempts);
        Assert.Equal("host", failure.Host);
        Assert.Equal(16, failure.Fingerprint.Length);
        var next = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, next.Status);
    }

    /// <summary>
    /// AGT-4822: an invalid definition on the card's own branch is a delivery
    /// defect of the card. The first release parks it with its own cause and a
    /// continue-round recovery, and the host's environment budget stays empty.
    /// </summary>
    [Fact]
    public async Task Card_definition_invalid_release_escalates_once_as_a_card_fault_not_a_runner_environment()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Invalid definition", "Prompt.");
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []));
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        const string detail = "Card branch at 495a07522f: Repository execution definition is invalid "
            + "(.agent-studio/project.yml): stages[4] (line 254) [stage-invalid] Each stage must bind a distinct command "
            + "from its declared command list. The integration target refs/heads/develop at abc123 is invalid too.";
        await client.ReleaseLeaseAsync(new RRelease(
            claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId,
            claim.Lease.AttemptId, claim.Lease.AuthorityEpoch,
            "release:card-definition-invalid:1",
            Outcome: Contract.ProjectDefinitionIssueText.CardDefinitionInvalid,
            Detail: detail), CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));
        var status = File.ReadAllText(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey, "status.md"));
        Assert.Contains("card-definition-invalid", status);
        Assert.Contains("[stage-invalid]", status);
        Assert.Contains("send a continue round", status);
        Assert.DoesNotContain("runner-environment-broken", status);
        Assert.DoesNotContain("repair the runner environment", status);
        using var management = factory.CreateClient();
        management.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var visible = await management.GetFromJsonAsync<Contract.RunnerInfrastructureFailureDto[]>(
            "/api/v1/management/runner-infrastructure-failures", ApiJson);
        Assert.Empty(visible!);
    }

    /// <summary>
    /// AGT-2932 review finding: Execution Hosts lists a card escalated under a
    /// configured failure budget below the default of three.
    /// </summary>
    [Fact]
    public async Task Configured_budget_below_three_escalates_and_stays_visible_on_execution_hosts()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Broken worktree", "Prompt.");
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900, remoteClaimFailureBudget: 1);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []));
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        await client.ReleaseLeaseAsync(new RRelease(
            claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId,
            claim.Lease.AttemptId, claim.Lease.AuthorityEpoch,
            "release:broken-worktree:1",
            Outcome: "runner-environment-preparation-failed",
            Detail: "fatal: not a git repository"), CancellationToken.None);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));

        using var management = factory.CreateClient();
        management.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var visible = await management.GetFromJsonAsync<Contract.RunnerInfrastructureFailureDto[]>(
            "/api/v1/management/runner-infrastructure-failures", ApiJson);
        var failure = Assert.Single(visible!);
        Assert.Equal(1, failure.Attempts);
    }

    [Fact]
    public async Task Escalated_infrastructure_failure_remains_visible_after_budget_increases()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Broken worktree", "Prompt.");
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900, remoteClaimFailureBudget: 2);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var claimRequest = new RClaim(
                RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []);
            var claim = attempt == 1
                ? await ClaimWithSuccessfulPreflightAsync(client, claimRequest)
                : await client.ClaimAsync(claimRequest, CancellationToken.None);
            Assert.Equal(RClaimStatus.Claimed, claim.Status);
            await client.ReleaseLeaseAsync(new RRelease(
                claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId,
                claim.Lease.AttemptId, claim.Lease.AuthorityEpoch,
                $"release:broken-worktree:{attempt}",
                Outcome: "runner-environment-preparation-failed",
                Detail: "fatal: not a git repository"), CancellationToken.None);
        }

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));
        factory.Services.GetRequiredService<IConfiguration>()["Runner:RemoteClaimFailureBudget"] = "3";

        using var management = factory.CreateClient();
        management.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var visible = await management.GetFromJsonAsync<Contract.RunnerInfrastructureFailureDto[]>(
            "/api/v1/management/runner-infrastructure-failures", ApiJson);
        var failure = Assert.Single(visible!);
        Assert.Equal(2, failure.Attempts);
        Assert.Equal("host", failure.Host);
    }

    /// <summary>
    /// AGT-2932 review finding: a typed prelaunch release must not enter the
    /// AGT-2870 lost-worker continuation even when it names a salvage ref (the
    /// runner lists the salvage it found in a failed salvage). The lost-worker
    /// release with the same salvage is the control proving the probe can see a
    /// continuation.
    /// </summary>
    [Theory]
    [InlineData("runner-salvage-failed", false)]
    [InlineData("worker-lost", true)]
    public async Task Typed_prelaunch_release_bypasses_the_lost_worker_continuation(
        string outcome, bool expectContinuation)
    {
        SeedTask(TaskStates.Ready, TaskKey, "Salvage failed before launch", "Prompt.");
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []));
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        await client.ReleaseLeaseAsync(new RRelease(
            claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId,
            claim.Lease.AttemptId, claim.Lease.AuthorityEpoch,
            $"release:{outcome}",
            Outcome: outcome,
            SalvageBranch: $"agent-studio/salvage/{RunnerId}/{TaskKey}/fence-1",
            SalvageCommitSha: "5a1a5a1a5a1a5a1a5a1a5a1a5a1a5a1a5a1a5a1a",
            Detail: "fatal: not a git repository"), CancellationToken.None);

        var ready = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        Assert.True(Directory.Exists(ready));
        var traces = string.Join('\n', Directory
            .EnumerateFiles(ready, "*", SearchOption.AllDirectories)
            .Select(File.ReadAllText));
        Assert.Equal(expectContinuation, traces.Contains(AgentStudio.Runner.LostWorkerContinuationPolicy.ContinuationReason));
        var budget = AgentStudio.Runner.RemoteClaimFailureBudget.Read(ready);
        if (expectContinuation)
            Assert.Null(budget);
        else
        {
            Assert.Equal(1, budget!.Attempts);
            Assert.Equal("runner-salvage-failed", budget.Cause);
        }
    }

    /// <summary>
    /// AGT-2932 review round 10: a lost worker had started an agent process, so
    /// its release keeps the AGT-2870 continuation and ends the chain of
    /// consecutive prelaunch failures on this plane, as it does on the Task
    /// Server. The next prelaunch failure starts again at attempt one.
    /// </summary>
    [Fact]
    public async Task Lost_worker_release_keeps_its_continuation_and_resets_the_prelaunch_failure_chain()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Lost after two broken worktrees", "Prompt.");
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");
        var claimRequest = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []);
        var ready = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);

        async Task ReleaseAsync(int attempt, string outcome, bool salvage)
        {
            var claim = attempt == 1
                ? await ClaimWithSuccessfulPreflightAsync(client, claimRequest)
                : await client.ClaimAsync(claimRequest, CancellationToken.None);
            Assert.Equal(RClaimStatus.Claimed, claim.Status);
            await client.ReleaseLeaseAsync(new RRelease(
                claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId,
                claim.Lease.AttemptId, claim.Lease.AuthorityEpoch,
                $"release:{outcome}:{attempt}",
                Outcome: outcome,
                SalvageBranch: salvage ? $"agent-studio/salvage/{RunnerId}/{TaskKey}/fence-{attempt}" : null,
                SalvageCommitSha: salvage ? "5a1a5a1a5a1a5a1a5a1a5a1a5a1a5a1a5a1a5a1a" : null,
                Detail: "fatal: not a git repository"), CancellationToken.None);
            Assert.True(Directory.Exists(ready));
        }

        await ReleaseAsync(1, "runner-environment-preparation-failed", salvage: false);
        await ReleaseAsync(2, "runner-environment-preparation-failed", salvage: false);
        Assert.Equal(2, AgentStudio.Runner.RemoteClaimFailureBudget.Read(ready)!.Attempts);

        await ReleaseAsync(3, "worker-lost", salvage: true);
        var traces = string.Join('\n', Directory
            .EnumerateFiles(ready, "*", SearchOption.AllDirectories)
            .Select(File.ReadAllText));
        Assert.Contains(AgentStudio.Runner.LostWorkerContinuationPolicy.ContinuationReason, traces);
        Assert.Null(AgentStudio.Runner.RemoteClaimFailureBudget.Read(ready));

        await ReleaseAsync(4, "runner-environment-preparation-failed", salvage: false);
        Assert.Equal(1, AgentStudio.Runner.RemoteClaimFailureBudget.Read(ready)!.Attempts);
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));
    }

    /// <summary>
    /// AGT-2932 review finding: a delayed release from an older attempt is
    /// rejected by the fence, and must leave the stop request recorded for the
    /// newer attempt of the same card deliverable on that attempt's heartbeat.
    /// </summary>
    [Fact]
    public async Task Stale_lease_release_keeps_the_stop_request_of_the_newer_attempt()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Stop survives a stale release", "Prompt.");
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var first = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []));
        Assert.Equal(RClaimStatus.Claimed, first.Status);
        var firstRelease = new RRelease(
            first.TaskKey!, first.Lease!.LeaseId, first.Lease.FencingToken, RunnerId,
            first.Lease.AttemptId, first.Lease.AuthorityEpoch,
            "release:first",
            Outcome: "runner-environment-preparation-failed",
            Detail: "fatal: not a git repository");
        Assert.Equal("Released", (await client.ReleaseLeaseAsync(firstRelease, CancellationToken.None)).Outcome);

        var second = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []), CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, second.Status);
        Assert.NotEqual(first.Lease.AttemptId, second.Lease!.AttemptId);
        var taskKey = second.TaskKey!;
        var stops = factory.Services.GetRequiredService<AgentStudio.Runner.RemoteRunStopRequestStore>();
        var stop = stops.Record(
            taskKey, AgentStudio.Runner.RemoteRunStopReasons.User, second.Lease.AttemptId,
            "operator", second.Lease.FencingToken);

        // Posted directly: the runner client forgets a released lease locally,
        // so only a delayed or replayed request reaches the endpoint this way.
        using var staleResponse = await http.PostAsJsonAsync(
            "/api/runner/lease/release",
            firstRelease with { IdempotencyKey = "release:first-delayed" });
        Assert.Equal(HttpStatusCode.OK, staleResponse.StatusCode);
        var stale = await staleResponse.Content.ReadFromJsonAsync<RunLeaseResponse>();

        Assert.NotEqual("Released", stale!.Outcome);
        Assert.Equal(stop.CommandId, stops.Peek(taskKey)?.CommandId);
        var renew = await client.RenewLeaseAsync(new RHeartbeat(
            taskKey,
            second.Lease.LeaseId,
            second.Lease.FencingToken,
            RunnerId,
            AttemptId: second.Lease.AttemptId,
            AuthorityEpoch: second.Lease.AuthorityEpoch,
            IdempotencyKey: $"renew:{second.Lease.AttemptId}"), CancellationToken.None);
        Assert.True(renew.Granted, renew.Message);
        Assert.Equal(stop.CommandId, renew.StopRequest?.CommandId);
    }

    [Fact]
    public async Task Remote_runner_reports_clone_failure_instead_of_releasing_an_unexplained_claim()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Clone failure handoff", "Implement the task.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/website.git");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner"));

        var options = RunnerOptions("unused-after-clone-failure");
        var logs = new List<string>();
        var runner = new RTaskRunner(options, client, logs.Add);
        var missingOrigin = Path.Combine(_workspace, "missing-origin.git");

        var exit = await runner.RunClaimedAsync(
            claim.TaskKey!,
            claim.Lease!,
            CancellationToken.None,
            claim.ProjectId,
            missingOrigin,
            "main",
            claim.TaskKind);

        Assert.Equal(1, exit);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));
        Assert.Contains(logs, line =>
            line.Contains("EnvironmentFailure", StringComparison.OrdinalIgnoreCase)
            || line.Contains("clone failed", StringComparison.OrdinalIgnoreCase));
        var taskJson = File.ReadAllText(Path.Combine(_watchPath, TaskStates.Ready, TaskKey, "task.json"));
        Assert.Contains("\"attempts\": 1", taskJson, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("continuation-base-missing", "refs/heads/retired")]
    [InlineData("continuation-base-moved", "refs/heads/main")]
    public async Task Remote_runner_releases_an_unavailable_review_base_with_its_typed_reason(string reason, string reference)
    {
        SeedTask(TaskStates.Ready, TaskKey, "Unavailable review base", "Prompt.");
        var origin = await SeedOriginAsync();
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/fix-round.git");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));
        var logs = new List<string>();
        var runner = new RTaskRunner(RunnerOptions("must-not-start"), client, logs.Add);
        var exit = await runner.RunClaimedAsync(
            claim.TaskKey!, claim.Lease!, CancellationToken.None,
            claim.ProjectId, origin, "main", claim.TaskKind,
            continuationBaseRef: reference, continuationBaseSha: new string('a', 40),
            continuationBaseReason: Contract.ContinuationBaseReasons.ReviewFixRound);
        Assert.Equal(1, exit);
        Assert.DoesNotContain(logs, line => line.Contains("remote-environment-preparation-failed", StringComparison.Ordinal));
        Assert.Contains(reason, File.ReadAllText(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey, "status.md")));
    }

    [Fact]
    public async Task Remote_runner_counts_unstartable_cli_as_pre_agent_environment_failure()
    {
        SeedTask(TaskStates.Ready, TaskKey, "CLI environment failure", "Implement the task.");
        var origin = await SeedOriginAsync();

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/cli-environment.git");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner"));

        var logs = new List<string>();
        var runner = new RTaskRunner(
            RunnerOptions(Path.Combine(_workspace, "missing-cli")),
            client,
            logs.Add);

        var exit = await runner.RunClaimedAsync(
            claim.TaskKey!,
            claim.Lease!,
            CancellationToken.None,
            claim.ProjectId,
            origin,
            "main",
            claim.TaskKind);

        Assert.Equal(1, exit);
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        Assert.True(
            Directory.Exists(readyFolder),
            $"Expected Ready after CLI launch failure. Existing lanes: " +
            $"{string.Join(", ", Directory.EnumerateDirectories(_watchPath).Select(Path.GetFileName))}. " +
            $"Runner log: {string.Join(" | ", logs)}");
        var taskJson = File.ReadAllText(Path.Combine(readyFolder, "task.json"));
        Assert.Contains("\"attempts\": 1", taskJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("environment preparation failed", taskJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(logs, line =>
            line.Contains("EnvironmentFailure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Remote_done_without_fenced_result_sha_fails_closed_before_review()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote done", "Make a trivial change.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);

        var error = await Assert.ThrowsAsync<Runner::AgentRunner.TaskServerException>(() =>
            client.CompleteRunAsync(new RRemoteComplete(
                TaskKey,
                lease.Lease!.LeaseId,
                lease.Lease.FencingToken,
                RunnerId,
                "Done",
                Source: ProjectName,
                ExitCode: 0,
                AttemptId: lease.Lease!.AttemptId,
                AuthorityEpoch: lease.Lease.AuthorityEpoch,
                IdempotencyKey: "missing-result"), ct));

        Assert.Equal(400, error.StatusCode);
        var retainedTask = Assert.Single(Directory.GetDirectories(
            _watchPath, TaskKey, SearchOption.AllDirectories));
        Assert.NotEqual(TaskStates.AutoReview, Directory.GetParent(retainedTask)!.Name);
        Assert.False(File.Exists(ReviewSubjectStore.PathFor(retainedTask)));
    }

    [Fact]
    public async Task Failed_artifact_write_can_retry_the_same_idempotency_key()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote artifact retry", "Prompt.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);

        var invalid = new RArtifactIngest(TaskKey,
        [
            new RArtifact("retry.txt", "not-base64"),
        ],
            RunnerId: lease.Lease!.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "artifact-retry-1");
        var invalidResponse = await http.PostAsJsonAsync("/api/runner/artifacts", invalid, ct);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, invalidResponse.StatusCode);

        var corrected = invalid with
        {
            Artifacts = [new RArtifact(
                "retry.txt", Convert.ToBase64String(Encoding.UTF8.GetBytes("durable evidence")))],
        };
        var retryResponse = await http.PostAsJsonAsync("/api/runner/artifacts", corrected, ct);
        retryResponse.EnsureSuccessStatusCode();
        var retry = await retryResponse.Content.ReadFromJsonAsync<ArtifactIngestResponse>(ApiJson, ct);

        Assert.Equal(1, retry!.Uploaded);
        var artifactPath = Assert.Single(Directory.GetFiles(
            _watchPath, "retry.txt", SearchOption.AllDirectories));
        Assert.Equal("durable evidence", File.ReadAllText(artifactPath));
    }

    [Fact]
    public async Task Log_delivery_retry_after_authority_persist_failure_does_not_append_twice()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote log crash window", "Prompt.");
        var writer = new ControllableAtomicJsonFileWriter();

        using var factory = BuildFactory(writer);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);

        var failNextAuthorityPersist = true;
        writer.ShouldFail = (path, _) =>
        {
            if (!path.EndsWith(AttemptAuthorityService.RelativePath, StringComparison.Ordinal)
                || !failNextAuthorityPersist)
            {
                return false;
            }
            failNextAuthorityPersist = false;
            return true;
        };
        var delivery = new RLogIngest(TaskKey,
        [
            new RCliLine(DateTime.UtcNow, "stdout", "crash-window-line"),
        ],
            RunnerId: lease.Lease!.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "log-crash-window-1");

        var failed = await http.PostAsJsonAsync("/api/runner/logs", delivery, ct);
        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, failed.StatusCode);

        var retry = await http.PostAsJsonAsync("/api/runner/logs", delivery, ct);
        retry.EnsureSuccessStatusCode();

        var logPath = Assert.Single(Directory.GetFiles(
            _watchPath, "cli-output.log", SearchOption.AllDirectories));
        var occurrences = File.ReadLines(logPath).Count(line => line.Contains("crash-window-line", StringComparison.Ordinal));
        Assert.Equal(1, occurrences);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Result_push_receipt_replays_after_blocked_settlement_and_lost_acknowledgement(
        bool primaryOutboxUnavailable)
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote result push rejected", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateDefaultClient(new DropResultPushAcknowledgement());
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        var acquired = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        var lease = Assert.IsType<Runner::AgentRunner.RunLeaseInfoDto>(acquired.Lease);
        var receipt = new Contract.ResultPushReceipt(lease.AttemptId!, "git.test/org/repo", "git.test/org/repo",
            "refs/heads/runner/test/card", new string('a', 40), lease.AcquiredAt,
            Contract.ResultPushCustody.LocalWorktreeRetained, Contract.ResultPushRefusal.RemoteRejected, 1);

        var options = RunnerOptions("test");
        var directory = Path.Combine(options.StateDir, "result-push-outbox");
        if (primaryOutboxUnavailable)
        {
            Directory.CreateDirectory(options.StateDir);
            await File.WriteAllTextAsync(directory, "Blocks outbox directory creation.", ct);
            directory = Path.Combine(options.WorkDir, "result-push-outbox");
        }
        var outbox = new RResultPushOutbox(options, client, _ => { });
        await Assert.ThrowsAsync<Runner::AgentRunner.TaskServerException>(() => outbox.RecordAsync(lease, receipt));
        var journal = factory.Services.GetRequiredService<ResultPushJournal>();
        Assert.Empty(journal.Project(_watchPath).Deliveries);
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey, lease.LeaseId, lease.FencingToken, RunnerId, "Blocked", Reason: "salvage push failed",
            AttemptId: lease.AttemptId, AuthorityEpoch: lease.AuthorityEpoch, IdempotencyKey: "push-blocked",
            GateItems: ["worktree-blocked: retained after terminal refusal"]), ct);
        Assert.Equal(TaskStates.Escalated, completion!.TargetState);

        var path = Assert.Single(Directory.GetFiles(directory, "*.json"));
        using var freshHttp = factory.CreateClient();
        using var freshClient = new RClient(freshHttp, RunnerId);
        await freshClient.RegisterAsync(ProjectName, "service", ct);
        var request = JsonSerializer.Deserialize<RLogIngest>(
            await File.ReadAllTextAsync(path, ct), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        using var mismatchedFence = await freshHttp.PostAsJsonAsync("/api/runner/logs",
            request with { Fence = lease.FencingToken + 1, FencingToken = lease.FencingToken + 1 }, ct);
        Assert.Equal(HttpStatusCode.Conflict, mismatchedFence.StatusCode);
        Assert.Empty(journal.Project(_watchPath).Deliveries);

        await new RResultPushOutbox(options, client, _ => { }).ReplayAsync(ct);
        Assert.True(File.Exists(path));
        Assert.Equal(receipt, Assert.Single(journal.Project(_watchPath).Deliveries).Receipt);

        await new RResultPushOutbox(options, freshClient, _ => { }).ReplayAsync(ct);
        Assert.False(File.Exists(path));
        Assert.Equal(receipt, Assert.Single(journal.Project(_watchPath).Deliveries).Receipt);
    }

    private sealed class DropResultPushAcknowledgement : DelegatingHandler
    {
        private int _receiptPosts;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsolutePath != "/api/runner/logs")
                return await base.SendAsync(request, ct);

            if (++_receiptPosts == 2)
            {
                using var persisted = await base.SendAsync(request, ct);
                persisted.EnsureSuccessStatusCode();
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }
    }

    [Fact]
    public async Task Fenced_worktree_delivery_failure_routes_to_escalated_error_with_recovery_coordinates()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote cleanup failure", "Prompt.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);

        const string gate =
            "worktree-blocked: host=runner-host; worktree=/runner/worktrees/AGT-100; " +
            "branch=runner/runner-host/AGT-100; failure=registered repository ref missing. " +
            "Recovery recipe: publish the retained HEAD to the registered repository, then requeue.";
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease!.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Blocked",
            Reason: "salvage push failed",
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "cleanup-blocked-1",
            GateItems: [gate]), ct);

        Assert.Equal(TaskStates.Escalated, completion!.TargetState);
        var moved = Path.Combine(_watchPath, TaskStates.Escalated, TaskKey);
        var followUp = File.ReadAllText(Path.Combine(moved, "orchestrator-follow-up.md"));
        Assert.Contains(gate, followUp);
        Assert.Contains("host=runner-host", followUp);
        Assert.Contains("worktree=/runner/worktrees/AGT-100", followUp);
        Assert.Contains("branch=runner/runner-host/AGT-100", followUp);
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, TaskKey)));
        var projection = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{TaskKey}", ApiJson, ct);
        Assert.Equal(AttemptLifecycleState.Failed, projection!.CurrentRunAttempt!.State);
        Assert.Null(projection.CurrentReviewAttempt);
    }

    [Fact]
    public async Task Runner_completion_records_divergent_salvage_refs_and_shas_as_operator_evidence()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote salvage collision", "Continue safely.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);

        const string canonical = "runner/agent-runner-e2e/AGT-RUNNER-E2E";
        const string canonicalSha = "09faf1b709faf1b709faf1b709faf1b709faf1b7";
        const string localSha = "b6f23a3fb6f23a3fb6f23a3fb6f23a3fb6f23a3f";
        const string recovery = canonical + "-collision-" + localSha + "-" + canonicalSha;
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            SalvageBranch: canonical,
            SalvageCommitSha: canonicalSha,
            ResultSha: localSha,
            AttemptChainId: lease.Lease.LeaseId,
            SalvageResolution: "divergent",
            SalvageLocalCommitSha: localSha,
            SalvageRecoveryBranch: recovery,
            SalvageRecoveryCommitSha: localSha,
            SalvageAuthoritativeBaseBranch: canonical,
            SalvageAuthoritativeBaseSha: canonicalSha,
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "salvage-collision-completion",
            BaseSha: "4136f00d4136f00d4136f00d4136f00d4136f00d",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                lease.Lease.AttemptId!,
                lease.Lease.FencingToken,
                localSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"), ct);

        Assert.NotNull(completion);
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        var moved = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        var timeline = File.ReadAllText(Path.Combine(moved, "logs", "timeline.jsonl"));
        Assert.Contains($"\"salvageBranch\":\"{canonical}\"", timeline);
        Assert.Contains($"\"salvageCommitSha\":\"{canonicalSha}\"", timeline);
        Assert.Contains("\"salvageResolution\":\"divergent\"", timeline);
        Assert.Contains($"\"salvageLocalCommitSha\":\"{localSha}\"", timeline);
        Assert.Contains($"\"salvageRecoveryBranch\":\"{recovery}\"", timeline);
        Assert.Contains($"\"salvageAuthoritativeBaseBranch\":\"{canonical}\"", timeline);
        Assert.Contains($"\"salvageAuthoritativeBaseSha\":\"{canonicalSha}\"", timeline);
        var deliverables = File.ReadAllText(Path.Combine(moved, "results", "deliverables.md"));
        Assert.Contains($"`{canonical}` at `{canonicalSha}`", deliverables);
        Assert.Contains($"`{recovery}` at `{localSha}`", deliverables);
        Assert.Contains($"`{canonical}` at `{canonicalSha}` was the authoritative pickup base", deliverables);
    }

    /// <summary>
    /// AGT-2494 - the canonical branch of a divergent salvage keeps the remote
    /// tip it collided with, so naming it as the review ref pins the subject to
    /// a SHA that ref never held. That is what happened to AGT-2220 on 28.07.
    /// (<c>resultSha=f538f896</c> on a ref holding <c>744deb89</c>) and it ended
    /// as <c>immutable-result-mismatch</c> with an empty <c>commits[]</c>. The
    /// review subject must name a ref that carries the fenced result.
    /// </summary>
    [Fact]
    public async Task Divergent_completion_reviews_a_ref_that_carries_the_result_sha()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote salvage collision", "Continue safely.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);

        const string canonical = "runner/agent-runner-e2e/AGT-RUNNER-E2E";
        const string canonicalSha = "09faf1b709faf1b709faf1b709faf1b709faf1b7";
        const string localSha = "b6f23a3fb6f23a3fb6f23a3fb6f23a3fb6f23a3f";
        const string recovery = canonical + "-collision-" + localSha + "-" + canonicalSha;
        var immutableRef = Contract.FencedGitRefs.ImmutableResult(
            lease.Lease.AttemptId!, lease.Lease.FencingToken, localSha);
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            SalvageBranch: canonical,
            SalvageCommitSha: canonicalSha,
            ResultSha: localSha,
            AttemptChainId: lease.Lease.LeaseId,
            SalvageResolution: "divergent",
            SalvageLocalCommitSha: localSha,
            SalvageRecoveryBranch: recovery,
            SalvageRecoveryCommitSha: localSha,
            SalvageAuthoritativeBaseBranch: canonical,
            SalvageAuthoritativeBaseSha: canonicalSha,
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "salvage-collision-review-ref",
            BaseSha: "4136f00d4136f00d4136f00d4136f00d4136f00d",
            ImmutableResultRef: immutableRef,
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"), ct);

        Assert.NotNull(completion);
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        var moved = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        var subject = ReviewSubjectStore.Read(moved);
        Assert.NotNull(subject);
        Assert.Equal(localSha, subject!.ResultSha);
        // The reviewed ref carries the result: the fenced immutable ref is named
        // for this exact SHA. The canonical branch, which holds canonicalSha, is
        // never claimed as the subject.
        Assert.Equal(immutableRef, subject.ResultRef);
        Assert.Contains(localSha, subject.ResultRef!, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(canonical, subject.ResultRef);
    }

    /// <summary>
    /// AGT-2494, against a real origin - the completion still reports its
    /// immutable result ref, but that ref is gone from the repository (retention
    /// GC), and the canonical branch holds the foreign tip the salvage collided
    /// with. The collision branch is the only ref that carries the fenced result,
    /// so the completion must review it there: no ShaMismatch, an attributed
    /// <c>commits[]</c>, and no escalation of a delivery that demonstrably exists.
    /// </summary>
    [Fact]
    public async Task Divergent_completion_reviews_the_collision_branch_when_the_immutable_ref_is_gone()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote salvage collision", "Continue safely.");

        const string canonical = "runner/agent-runner-e2e/AGT-RUNNER-E2E";
        var origin = Path.Combine(_workspace, "collision-origin.git");
        var seed = Path.Combine(_workspace, "collision-seed");
        await GitAsync(_workspace, "init", "--bare", "--initial-branch=main", origin);
        await GitAsync(_workspace, "init", seed);
        await GitAsync(seed, "config", "user.name", "Test");
        await GitAsync(seed, "config", "user.email", "test@example.invalid");
        await File.WriteAllTextAsync(Path.Combine(seed, "base.txt"), "base");
        await GitAsync(seed, "add", "--all");
        await GitAsync(seed, "commit", "-m", "chore: base");
        await GitAsync(seed, "branch", "-M", "main");
        await GitAsync(seed, "remote", "add", "origin", origin);
        await GitAsync(seed, "push", "-u", "origin", "main");
        var baseSha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();

        // The canonical branch as origin holds it: a foreign tip the salvage
        // refused to overwrite.
        await GitAsync(seed, "checkout", "-b", canonical, baseSha);
        await File.WriteAllTextAsync(Path.Combine(seed, "foreign.txt"), "foreign");
        await GitAsync(seed, "add", "--all");
        await GitAsync(seed, "commit", "-m", "feat: foreign tip that won the canonical ref");
        var canonicalSha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        await GitAsync(seed, "push", "origin", canonical);

        // This run's own result, parked on the collision branch.
        await GitAsync(seed, "checkout", "-b", "salvage-work", baseSha);
        await File.WriteAllTextAsync(Path.Combine(seed, "result.txt"), "result");
        await GitAsync(seed, "add", "--all");
        await GitAsync(seed, "commit", "-m", "feat: the delivered result");
        var localSha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        var recovery = $"{canonical}-collision-{localSha}-{canonicalSha}";
        await GitAsync(seed, "push", "origin", $"HEAD:refs/heads/{recovery}");

        // The project checkout the server inspects the delivery from.
        await GitAsync(_watchPath, "init");
        await GitAsync(_watchPath, "remote", "add", "origin", origin);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);

        // Reported, but no longer on origin - exactly what retention GC leaves
        // behind, and what made the canonical branch the only remaining claim.
        var goneImmutableRef = Contract.FencedGitRefs.ImmutableResult(
            lease.Lease.AttemptId!, lease.Lease.FencingToken, localSha);
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            SalvageBranch: canonical,
            SalvageCommitSha: canonicalSha,
            ResultSha: localSha,
            AttemptChainId: lease.Lease.LeaseId,
            SalvageResolution: "divergent",
            SalvageLocalCommitSha: localSha,
            SalvageRecoveryBranch: recovery,
            SalvageRecoveryCommitSha: localSha,
            SalvageAuthoritativeBaseBranch: canonical,
            SalvageAuthoritativeBaseSha: canonicalSha,
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "salvage-collision-gc-completion",
            BaseSha: baseSha,
            ImmutableResultRef: goneImmutableRef,
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            IntegrationBranch: "refs/heads/main"), ct);

        Assert.NotNull(completion);
        // Not escalated: the delivery exists, it just lives on the collision branch.
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);

        var moved = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        var subject = ReviewSubjectStore.Read(moved);
        Assert.NotNull(subject);
        Assert.Equal(localSha, subject!.ResultSha);
        Assert.Equal(recovery, subject.ResultRef);
        Assert.NotEqual(canonical, subject.ResultRef);

        // The reviewed ref really carries the result, and the range is attributed
        // instead of leaving commits[] empty as it did for AGT-2220.
        var cardJson = File.ReadAllText(Path.Combine(moved, "task.json"));
        var card = JsonDocument.Parse(cardJson);
        Assert.True(card.RootElement.TryGetProperty("commits", out var commitsElement), cardJson);
        var commits = commitsElement.EnumerateArray().ToArray();
        Assert.NotEmpty(commits);
        Assert.Equal(localSha, CommitField(commits[^1], "sha", cardJson));
        Assert.Equal(recovery, CommitField(commits[^1], "branch", cardJson));
    }

    [Fact]
    public async Task AGT_3245_fenced_base_refusal_requeues_with_both_commits_and_a_result_checkout_base()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Fenced salvage continuation", "Finish the earlier work.");
        var origin = await SeedOriginAsync();
        var publisher = Path.Combine(_workspace, "fence-publisher");
        await GitAsync(_workspace, "clone", origin, publisher);
        await GitAsync(publisher, "config", "user.name", "Test");
        await GitAsync(publisher, "config", "user.email", "test@example.invalid");
        await GitAsync(publisher, "checkout", "-b", "previous-salvage", "origin/main");
        await File.WriteAllTextAsync(Path.Combine(publisher, "earlier.txt"), "earlier work");
        await GitAsync(publisher, "add", "earlier.txt");
        await GitAsync(publisher, "commit", "-m", "wip(runner): salvage before teardown - outcome Unknown");
        var previousSalvageSha = (await GitAsync(publisher, "rev-parse", "HEAD")).StdOut.Trim();
        await GitAsync(publisher, "push", "origin", "HEAD:refs/heads/previous-salvage");
        await GitAsync(publisher, "checkout", "-b", "new-attempt", "origin/main");
        await File.WriteAllTextAsync(Path.Combine(publisher, "current.txt"), "current attempt");
        await GitAsync(publisher, "add", "current.txt");
        await GitAsync(publisher, "commit", "-m", "feat: current attempt without salvage");
        var refusedResultSha = (await GitAsync(publisher, "rev-parse", "HEAD")).StdOut.Trim();
        await GitAsync(_watchPath, "init");
        await GitAsync(_watchPath, "remote", "add", "origin", origin);
        await GitAsync(_watchPath, "fetch", "origin");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync(ProjectName, "service", CancellationToken.None);
        var acquired = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "host", 4242, "codex"), CancellationToken.None);
        Assert.True(acquired.Granted);
        var lease = acquired.Lease!;
        var immutableRef = Contract.FencedGitRefs.ImmutableResult(
            lease.AttemptId!, lease.FencingToken, refusedResultSha);
        await GitAsync(publisher, "push", "origin", $"{refusedResultSha}:{immutableRef}");

        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey, lease.LeaseId, lease.FencingToken, RunnerId, "Done",
            Source: ProjectName,
            ResultSha: refusedResultSha,
            AttemptChainId: lease.LeaseId,
            AttemptId: lease.AttemptId,
            AuthorityEpoch: lease.AuthorityEpoch,
            IdempotencyKey: "agt-3245-fence-refusal",
            BaseSha: previousSalvageSha,
            ImmutableResultRef: immutableRef,
            ArtifactManifestDigest: new string('a', 64),
            IntegrationBranch: "refs/heads/main"), CancellationToken.None);

        Assert.Equal(TaskStates.Ready, completion?.TargetState);
        Assert.Contains(previousSalvageSha, completion!.Message);
        Assert.Contains(refusedResultSha, completion.Message);
        var ready = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        var prompt = File.ReadAllText(Path.Combine(ready, "prompt.md"));
        Assert.Contains(previousSalvageSha, prompt);
        Assert.Contains(refusedResultSha, prompt);
        Assert.Contains("Merge the previous salvage base commit into this result", prompt);
        var baseRecord = ContinuationBaseStore.Read(ready);
        Assert.Equal(immutableRef, baseRecord?.Ref);
        Assert.Equal(refusedResultSha, baseRecord?.CommitSha);
        Assert.Null(ReviewSubjectStore.Read(ready));
    }

    [Fact]
    public async Task Second_runner_is_refused_while_the_lease_is_held()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Contended", "Prompt.");

        using var factory = BuildFactory();
        using var httpA = factory.CreateClient();
        using var httpB = factory.CreateClient();
        using var runnerA = new RClient(httpA, "runner-a");
        using var runnerB = new RClient(httpB, "runner-b");
        var ct = CancellationToken.None;

        await runnerA.RegisterAsync("runner-a remote", "service", ct);
        await runnerB.RegisterAsync("runner-b remote", "service", ct);

        var a = await runnerA.AcquireLeaseAsync(
            new RAcquire(TaskKey, "runner-a", ProjectName, "host-a", 1, "claude"), ct);
        Assert.True(a.Granted);

        // §8.2C: the contender that loses the race is told the task is Held and
        // does not proceed — the split-brain guard the runner branches on.
        var b = await runnerB.AcquireLeaseAsync(
            new RAcquire(TaskKey, "runner-b", ProjectName, "host-b", 2, "claude"), ct);
        Assert.False(b.Granted);
        Assert.Equal("Held", b.Outcome);
    }

    [Theory]
    [InlineData("provider-crash", RunTriggers.RecoveryAfterCrash)]
    [InlineData("gate-failure", RunTriggers.GateFailure)]
    public async Task Daemon_claim_records_queued_recovery_trigger_without_a_cli_session(
        string savedReason, string expectedTrigger)
    {
        SeedTask(TaskStates.Ready, TaskKey, "Queued recovery", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        Assert.NotNull(mutations.SavePendingIntent(
            TaskKey, ContinueModes.Continue, "Resume the saved work.", savedReason,
            activeJobId: null, watchPath: _watchPath));

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "coding-host", 4242, "codex",
            IdempotencyKey: "queued-recovery-claim"));

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        var session = Assert.Single(File.ReadLines(Path.Combine(
                _watchPath, TaskStates.Progress, TaskKey, "logs", "session-events.jsonl"))
            .Select(line => JsonSerializer.Deserialize<SessionEvent>(line, ApiJson))
            .OfType<SessionEvent>());
        Assert.Equal("start", session.Kind);
        Assert.Equal(expectedTrigger, session.Trigger);
        Assert.Equal("pipeline", session.TriggeredBy);
        Assert.Contains(savedReason, session.TriggerReason, StringComparison.Ordinal);
        Assert.Contains($"reason={savedReason}", session.TriggerSource, StringComparison.Ordinal);
        Assert.Contains("Resume the saved work.", session.TriggerSource, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Daemon_claim_only_returns_server_assigned_remote_capable_project()
    {
        SeedTask(
            TaskStates.Ready,
            TaskKey,
            "Daemon pickup",
            "Prompt.",
            cliType: "codex",
            model: "gpt-5.6-sol",
            thinkingLevel: "xhigh");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(
            http,
            RunnerId,
            options: RunnerOptions("claude", hostMaxParallelism: 20));
        await RegisterCodingRunnerAsync(client, http);

        var assignment = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = true });
        assignment.EnsureSuccessStatusCode();
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");
        // Since the blank-integration-branch semantics changed to "derive from
        // the checkout's origin/HEAD" (there is no checkout here), the claim
        // only carries a deterministic branch when the project declares one.
        (await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/integration-branch",
            new { branch = "develop" })).EnsureSuccessStatusCode();

        var wrongRunner = await client.ClaimAsync(new RClaim(
            "runner-other", "runner-other", "other-host", 1, "remote-runner"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, wrongRunner.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));

        var request = new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner", Telemetry: new RTelemetry(
                DateTime.UtcNow, 54, 6.4, 6, 5, 34_000_000_000, 64_000_000_000,
                0, 0, 6.2, 2.1, 12, 6),
            AvailableSlots: 20,
            ActiveSlots: 0,
            IdempotencyKey: "daemon-claim-1");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, request);

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.False(string.IsNullOrWhiteSpace(claim.TaskKey));
        Assert.Equal("Daemon pickup", claim.RunSpec?.TaskTitle);
        Assert.Equal(TaskKey, claim.JobId);
        Assert.Equal(ProjectName, claim.ProjectName);
        Assert.NotNull(claim.Lease);
        Assert.Equal("PROJ-001", claim.ProjectId);
        Assert.Equal("https://github.com/agent-orc/agent-studio.git", claim.RepositoryUrl);
        Assert.Equal("develop", claim.DefaultBranch);
        Assert.Equal(TaskKinds.Task, claim.TaskKind);
        var attemptProjection = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{claim.TaskKey}", ApiJson, CancellationToken.None);
        Assert.Equal(
            Contract.RepositoryIdentityContract.FromUrl(claim.RepositoryUrl),
            attemptProjection!.CurrentRunAttempt!.RepositoryId);
        Assert.Equal("Prompt.", await client.ReadTaskFileAsync(claim.TaskKey!, "prompt.md", CancellationToken.None));
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));
        var laneTimeline = File.ReadAllText(Path.Combine(
            _watchPath, TaskStates.Progress, TaskKey, "logs", "timeline.jsonl"));
        Assert.Contains($"\"runId\":\"{claim.Lease.AttemptId}\"", laneTimeline, StringComparison.Ordinal);
        Assert.Contains($"\"attemptId\":\"{claim.Lease.AttemptId}\"", laneTimeline, StringComparison.Ordinal);
        Assert.Contains($"\"fence\":\"{claim.Lease.FencingToken}\"", laneTimeline, StringComparison.Ordinal);
        Assert.Contains($"\"authorityEpoch\":\"{claim.Lease.AuthorityEpoch}\"", laneTimeline, StringComparison.Ordinal);
        Assert.Contains("\"idempotencyKey\":\"lane-claim:daemon-claim-1\"", laneTimeline, StringComparison.Ordinal);
        var sessionEvent = Assert.Single(
            File.ReadLines(Path.Combine(
                    _watchPath,
                    TaskStates.Progress,
                    TaskKey,
                    "logs",
                    "session-events.jsonl"))
                .Select(line => JsonSerializer.Deserialize<SessionEvent>(line, ApiJson))
                .OfType<SessionEvent>());
        Assert.Equal("gpt-5.6-sol", sessionEvent.Model);
        Assert.Equal("xhigh", sessionEvent.ThinkingLevel);
        Assert.Equal(RunTriggers.Initial, sessionEvent.Trigger);
        Assert.Equal($"runner {RunnerId}", sessionEvent.TriggeredBy);
        Assert.Equal("Remote runner claimed the initial task run.", sessionEvent.TriggerReason);
        Assert.Contains(claim.Lease.AttemptId, sessionEvent.TriggerSource, StringComparison.Ordinal);

        await AdvertiseCodingCapabilitiesAsync(
            http,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["claude"] = "unavailable",
            });
        var replay = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, replay.Status);
        Assert.Equal(claim.TaskKey, replay.TaskKey);
        Assert.Equal(claim.Lease.LeaseId, replay.Lease!.LeaseId);
        Assert.Equal(claim.Lease.AttemptId, replay.Lease.AttemptId);
        Assert.Equal(claim.Lease.FencingToken, replay.Lease.FencingToken);
        Assert.Equal("Daemon pickup", replay.RunSpec?.TaskTitle);

        var telemetry = await http.GetFromJsonAsync<HostTelemetryResponse>(
            $"/api/clients/{Uri.EscapeDataString(client.ClientId)}/telemetry?window=1h");
        Assert.NotNull(telemetry);
        Assert.Single(telemetry!.Points);
        Assert.Equal(6.4, telemetry.Points[0].Load1);
        Assert.Equal(6, telemetry.Points[0].ActiveSlots);
        var clients = await http.GetFromJsonAsync<List<ClientSummary>>("/api/clients");
        var runner = Assert.Single(clients!, item => item.Id == client.ClientId);
        Assert.Equal(1, runner.RunnerActiveSlots);
        Assert.Equal(19, runner.RunnerAvailableSlots);

        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            claim.TaskKey!,
            claim.Lease.LeaseId,
            claim.Lease.FencingToken,
            RunnerId,
            "Done",
            ResultSha: resultSha,
            AttemptChainId: claim.Lease.LeaseId,
            Repository: claim.RepositoryUrl,
            AttemptId: claim.Lease.AttemptId,
            AuthorityEpoch: claim.Lease.AuthorityEpoch,
            IdempotencyKey: "daemon-claim-completion",
            BaseSha: "4136f00d4136f00d4136f00d4136f00d4136f00d",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                claim.Lease.AttemptId!,
                claim.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"), CancellationToken.None);
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        var completedProjection = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{claim.TaskKey}", ApiJson, CancellationToken.None);
        Assert.Equal(
            attemptProjection.CurrentRunAttempt.RepositoryId,
            completedProjection!.CurrentReviewSubject!.RepositoryId);
    }

    [Fact]
    public async Task Daemon_claim_replay_repairs_ready_task_to_progress_before_returning_claimed()
    {
        const string claimKey = "daemon-claim-ready-replay";
        const string repositoryUrl = "https://github.com/agent-orc/agent-studio.git";
        SeedTask(TaskStates.Ready, TaskKey, "Interrupted claim", "Prompt.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(
            http,
            RunnerId,
            options: RunnerOptions("claude", hostMaxParallelism: 20));
        await RegisterCodingRunnerAsync(client, http);

        var assignment = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = true });
        assignment.EnsureSuccessStatusCode();
        await AddRepositoryUrlAsync(http, repositoryUrl);

        // Reproduce the crash boundary: acquire authority is durable, but the
        // endpoint has not yet moved the card out of Ready or returned a body.
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var acquired = authority.AcquireRun(
            TaskKey,
            Contract.RepositoryIdentityContract.FromUrl(repositoryUrl)!,
            null,
            RunnerId,
            "hetzner-test",
            120,
            claimKey,
            ProjectName,
            "remote-runner",
            4242,
            client.ClientId);
        Assert.Equal(AttemptWriteStatus.Accepted, acquired.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));

        var request = new RClaim(
            RunnerId,
            ProjectName,
            "hetzner-test",
            4242,
            "remote-runner",
            AvailableSlots: 20,
            ActiveSlots: 0,
            IdempotencyKey: claimKey);
        var replay = await client.ClaimAsync(request, CancellationToken.None);

        Assert.Equal(RClaimStatus.Claimed, replay.Status);
        Assert.Equal(acquired.RunAttempt!.AttemptId, replay.Lease!.AttemptId);
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));
        var progressFolder = Path.Combine(_watchPath, TaskStates.Progress, TaskKey);
        Assert.True(Directory.Exists(progressFolder));
        using (var taskJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(progressFolder, "task.json"))))
            Assert.Equal(TaskStates.Progress, taskJson.RootElement.GetProperty("state").GetString());
        var laneTimeline = File.ReadAllText(Path.Combine(progressFolder, "logs", "timeline.jsonl"));
        Assert.Contains($"\"attemptId\":\"{acquired.RunAttempt.AttemptId}\"", laneTimeline, StringComparison.Ordinal);
        Assert.Contains($"\"idempotencyKey\":\"lane-claim:{claimKey}\"", laneTimeline, StringComparison.Ordinal);

        var contender = await client.ClaimAsync(
            request with { IdempotencyKey = "daemon-claim-ready-contender" },
            CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, contender.Status);
        var projection = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{TaskKey}", ApiJson, CancellationToken.None);
        Assert.Single(projection!.RunAttempts);
    }

    [Fact]
    public async Task Codex_only_runner_leaves_claude_card_ready_until_claude_is_advertised()
    {
        SeedTask(
            TaskStates.Ready,
            "AGT-CLI-CLAUDE",
            "Claude-only card",
            "Prompt.",
            cliType: "claude");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(
            client,
            http,
            cliStatuses: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["codex"] = "ready",
            });
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var request = new RClaim(
            RunnerId,
            ProjectName,
            "hetzner-test",
            4242,
            "remote-runner",
            IdempotencyKey: "cli-capability-claude");
        var incompatible = await client.ClaimAsync(request, CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, incompatible.Status);
        Assert.Contains("cli-execution:claude", incompatible.Message);
        Assert.True(Directory.Exists(Path.Combine(
            _watchPath,
            TaskStates.Ready,
            "AGT-CLI-CLAUDE")));
        Assert.Null(factory.Services.GetRequiredService<RunLeaseService>().Peek("AGT-CLI-CLAUDE").Lease);

        await AdvertiseCodingCapabilitiesAsync(
            http,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["claude"] = "ready",
            });
        var claimed = await ClaimWithSuccessfulPreflightAsync(client, request);

        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Equal("AGT-CLI-CLAUDE", claimed.JobId);
    }

    [Fact]
    public async Task Mixed_runner_claims_cards_for_each_advertised_cli()
    {
        SeedTask(
            TaskStates.Ready,
            "AGT-CLI-MIXED-CLAUDE",
            "Claude card",
            "Prompt.",
            cliType: "claude",
            order: 1);
        SeedTask(
            TaskStates.Ready,
            "AGT-CLI-MIXED-CODEX",
            "Codex card",
            "Prompt.",
            cliType: "codex",
            order: 2);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var claudeBinary = await StubCli.WriteAsync(
            _workspace,
            "claude",
            "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"5b1c9f70-2f4a-4c31-9f0e-2f0c9c4a1e77\"}",
            "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"Claude fixture completed.\"}]}}",
            "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"[[TASK_DONE]]\",\"session_id\":\"5b1c9f70-2f4a-4c31-9f0e-2f0c9c4a1e77\"}");
        var runnerOptions = RunnerOptions(
            "codex",
            hostMaxParallelism: 2,
            claudeCliBin: claudeBinary);
        using var client = new RClient(
            http,
            RunnerId,
            options: runnerOptions);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var claude = await ClaimWithSuccessfulPreflightAsync(
            client,
            new RClaim(
                RunnerId,
                ProjectName,
                "hetzner-test",
                4242,
                "remote-runner",
                IdempotencyKey: "cli-mixed-claude"));
        var codex = await client.ClaimAsync(
            new RClaim(
                RunnerId,
                ProjectName,
                "hetzner-test",
                4242,
                "remote-runner",
                IdempotencyKey: "cli-mixed-codex"),
            CancellationToken.None);

        Assert.Equal("claude", claude.RunSpec!.CliType);
        Assert.Equal("codex", codex.RunSpec!.CliType);
        var claimedClaudeSpec = claude.RunSpec with { ContextMode = "shared" };

        var invocation = Runner::AgentRunner.CliSelection.Resolve(
            runnerOptions,
            claimedClaudeSpec);
        Assert.Equal(claudeBinary, invocation.FileName);
        Assert.Equal("claude", invocation.CliType);

        var workerDirectory = Path.Combine(_workspace, "mixed-cli-claude-worker");
        var worktree = Path.Combine(_workspace, "mixed-cli-claude-worktree");
        var results = Path.Combine(_workspace, "mixed-cli-claude-results");
        Directory.CreateDirectory(workerDirectory);
        Directory.CreateDirectory(worktree);
        Directory.CreateDirectory(results);
        var persistedSpec = RDurableAgentProcess.BuildSpec(
            runnerOptions,
            worktree,
            "Run the claimed Claude fixture.",
            results,
            runSpec: claimedClaudeSpec,
            runId: claude.RunId);
        Assert.Equal("claude", persistedSpec.CliType);
        Assert.Equal(claudeBinary, persistedSpec.FileName);

        var carRun = await Runner::AgentRunner.CarWorkerExecution.RunAsync(
            persistedSpec,
            workerDirectory,
            (_, _) => { });
        Assert.True(
            carRun.Result.ExitCode == 0,
            $"CAR Claude fixture failed with exit {carRun.Result.ExitCode}: " +
            $"stdout={carRun.Result.StdOut}; stderr={carRun.Result.StdErr}");
        Assert.False(carRun.TimedOut);
        Assert.False(carRun.LaunchFailed);
        Assert.Contains("[[TASK_DONE]]", carRun.Result.StdOut, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unavailable_or_stale_cli_capability_leaves_card_unclaimed(bool stale)
    {
        SeedTask(
            TaskStates.Ready,
            "AGT-CLI-BLOCKED",
            "Capability-blocked card",
            "Prompt.",
            cliType: "claude");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(
            client,
            http,
            cliStatuses: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["claude"] = stale ? "ready" : "unavailable",
            },
            advertisedAt: stale ? DateTime.UtcNow.AddMinutes(-10) : null);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var claim = await client.ClaimAsync(
            new RClaim(
                RunnerId,
                ProjectName,
                "hetzner-test",
                4242,
                "remote-runner",
                IdempotencyKey: $"cli-blocked-{stale}"),
            CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.Contains(stale ? "stale" : "unavailable", claim.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(Path.Combine(
            _watchPath,
            TaskStates.Ready,
            "AGT-CLI-BLOCKED")));
        Assert.Null(factory.Services.GetRequiredService<RunLeaseService>().Peek("AGT-CLI-BLOCKED").Lease);
    }

    [Fact]
    public async Task Unsupported_pinned_Claude_model_leaves_card_ready_with_visible_rejection()
    {
        const string taskKey = "AGT-MODEL-UNSUPPORTED";
        SeedTask(
            TaskStates.Ready,
            taskKey,
            "Unsupported pinned model",
            "Prompt.",
            cliType: CliTypes.Claude,
            model: "claude-opus-5-5");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(
            client,
            http,
            cliVersions: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [CliTypes.Claude] = "2.1.270",
            });
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var claim = await client.ClaimAsync(
            new RClaim(
                RunnerId,
                ProjectName,
                "hetzner-test",
                4242,
                "remote-runner",
                IdempotencyKey: "unsupported-claude-pin"),
            CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, taskKey)));
        Assert.Null(factory.Services.GetRequiredService<RunLeaseService>().Peek(taskKey).Lease);

        using var rejectionPublication = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await factory.Services.GetRequiredService<TaskIndexCache>()
            .WaitForCurrentMutationPublicationAsync(rejectionPublication.Token);
        using var grouped = await http.GetAsync("/api/tasks/grouped");
        grouped.EnsureSuccessStatusCode();
        using var groupedJson = JsonDocument.Parse(await grouped.Content.ReadAsStringAsync());
        var card = Assert.Single(
            groupedJson.RootElement.GetProperty("ready").EnumerateArray(),
            item => item.GetProperty("id").GetString() == taskKey);
        var rejection = card.GetProperty("executionLocation").GetProperty("lastRejection");
        Assert.Equal(ModelPinAdmissionPolicy.RejectionCode, rejection.GetProperty("code").GetString());
        Assert.Equal(
            "model unsupported by installed CLI 2.1.270 (minimum 2.1.281)",
            rejection.GetProperty("reason").GetString());
    }

    /// <summary>
    /// T0b (CAR migration plan §3 T0b / §7 AP3): the claim carries the card's
    /// execution specification, and the runner turns it into the CLI invocation.
    /// Before this, a remote run took its CLI, model and reasoning level from the
    /// host's <c>RUNNER_CLI_*</c> environment — the card's choice was honoured
    /// locally and silently dropped remotely.
    ///
    /// <para>
    /// Two cards in one claim sequence prove both halves: a claude card whose
    /// pinned rung is supported travels through verbatim, and a codex card whose
    /// rung the model does not offer is resolved server-side to a supported one
    /// instead of reaching the CLI as an invalid flag value.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Daemon_claim_carries_the_cards_execution_spec_and_the_runner_builds_its_cli_args()
    {
        SeedTask(TaskStates.Ready, "AGT-SPEC-CLAUDE", "Spec on the wire", "Prompt.",
            cliType: "claude", model: "claude-opus-4-8", thinkingLevel: "max", order: 1);
        SeedTask(TaskStates.Ready, "AGT-SPEC-CODEX", "Spec on the wire, other CLI", "Prompt.",
            cliType: "codex", model: "gpt-5.6-codex", thinkingLevel: "max", order: 2);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(
            http,
            RunnerId,
            options: RunnerOptions("claude", hostMaxParallelism: 2));
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner",
            IdempotencyKey: "spec-claim-claude"));

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal("AGT-SPEC-CLAUDE", claim.JobId);
        Assert.NotNull(claim.RunSpec);
        Assert.Equal("claude", claim.RunSpec!.CliType);
        Assert.Equal("claude-opus-4-8", claim.RunSpec.Model);
        Assert.Equal("max", claim.RunSpec.ThinkingLevel);
        Assert.Contains("### Waiting for builds and tests", claim.RunSpec.ModeFraming);
        Assert.Contains("### Check your own diff before you deliver", claim.RunSpec.ModeFraming);
        Assert.DoesNotContain("### Waiting inside the tool script", claim.RunSpec.ModeFraming);
        Assert.DoesNotContain("repo-instructions-source", claim.RunSpec.ModeFraming);
        // Both modes resolve from live project settings, so they are always
        // stated; the runner transports them but does not yet build flags.
        Assert.False(string.IsNullOrWhiteSpace(claim.RunSpec.PermissionMode));
        Assert.False(string.IsNullOrWhiteSpace(claim.RunSpec.ContextMode));

        var claudeInvocation = Runner::AgentRunner.CliSelection.Resolve(
            RunnerOptions("claude"), claim.RunSpec);
        Assert.Equal("claude", claudeInvocation.FileName);
        Assert.Equal("claude-opus-4-8", claudeInvocation.Model);
        Assert.Equal("max", claudeInvocation.ThinkingLevel);

        // The host-capacity contract admits one slot for this fixture. Release
        // the first lease before probing the second card's independent RunSpec.
        await client.ReleaseLeaseAsync(new RRelease(
            claim.TaskKey!,
            claim.Lease!.LeaseId,
            claim.Lease.FencingToken,
            RunnerId,
            claim.Lease.AttemptId,
            claim.Lease.AuthorityEpoch,
            $"release:{claim.Lease.AttemptId}"), CancellationToken.None);

        var codexClaim = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner",
            IdempotencyKey: "spec-claim-codex"), CancellationToken.None);

        Assert.True(
            codexClaim.Status == RClaimStatus.Claimed,
            $"Expected the second card to be claimed, got {codexClaim.Status}: {codexClaim.Message}; admission={codexClaim.AdmissionReason}");
        Assert.Equal("AGT-SPEC-CODEX", codexClaim.JobId);
        Assert.Equal("codex", codexClaim.RunSpec!.CliType);
        Assert.Equal("gpt-5.6-codex", codexClaim.RunSpec.Model);
        Assert.Contains("### Waiting for builds and tests", codexClaim.RunSpec.ModeFraming);
        Assert.Contains("### Check your own diff before you deliver", codexClaim.RunSpec.ModeFraming);
        Assert.Contains("### Waiting inside the tool script", codexClaim.RunSpec.ModeFraming);
        // This model's ladder tops out at xhigh, so the max pin resolves down.
        Assert.Equal("xhigh", codexClaim.RunSpec.ThinkingLevel);

        // The card routes to the other provider-specific binary. CAR owns argv.
        var codexInvocation = Runner::AgentRunner.CliSelection.Resolve(
            RunnerOptions("claude"), codexClaim.RunSpec);
        Assert.Equal("codex", codexInvocation.FileName);
        Assert.Equal("gpt-5.6-codex", codexInvocation.Model);
        Assert.Equal("xhigh", codexInvocation.ThinkingLevel);
    }

    [Fact]
    // This exercises the production endpoint against persisted lease timestamps
    // and real host time. The class-level MachineBound trait keeps this test
    // out of the card gate; the pure boundary decisions remain covered by
    // RemoteRunRequeuePolicyTests in the deterministic gate suite.
    public async Task Remote_claim_requeues_only_after_grace_and_runner_confirms_inactive()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Restart recovery", "Prompt.");
        // Start with a grace so wide that no host can walk out of it. The endpoint
        // re-reads the value from IConfiguration on every claim, so the test can
        // narrow it later instead of racing the wall clock: with a 1s grace the
        // "inside grace" assertions below simply lost on a slow-spawn host, which
        // is what made both theory cases permanently red on Windows.
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");
        var first = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner",
            ActiveTaskKeys: []));
        await client.ReleaseLeaseAsync(new RRelease(
            first.TaskKey!, first.Lease!.LeaseId, first.Lease.FencingToken, RunnerId,
            first.Lease.AttemptId, first.Lease.AuthorityEpoch,
            $"release:{first.Lease.AttemptId}"), CancellationToken.None);

        var insideGrace = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 2, "remote-runner",
            ActiveTaskKeys: []), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, insideGrace.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));

        // Narrow the grace to its minimum (the endpoint clamps to 1..900) and let
        // it elapse. From here the remaining claims turn on the runner's own
        // active-key report, not on timing.
        factory.Services.GetRequiredService<IConfiguration>()["Runner:RemoteRequeue:GraceSeconds"] = "1";
        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        var runnerStillActive = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 2, "remote-runner",
            ActiveTaskKeys: [first.TaskKey!]), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, runnerStillActive.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));

        var recovered = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 2, "remote-runner",
            ActiveTaskKeys: []), CancellationToken.None);

        Assert.Equal(RClaimStatus.Claimed, recovered.Status);
        Assert.Equal(TaskKey, recovered.JobId);
        Assert.Equal(TaskKinds.Task, recovered.TaskKind);
        Assert.True(recovered.Lease!.FencingToken > first.Lease.FencingToken);
        var projection = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{first.TaskKey}", ApiJson, CancellationToken.None);
        Assert.Equal(first.Lease.AttemptId, projection!.CurrentRunAttempt!.SourceAttemptId);
    }

    [Fact]
    public async Task Fallback_remote_failure_does_not_override_a_successful_project_preflight()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Push-gated pickup", "Prompt.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var clientId = await RegisterCodingRunnerAsync(client, http);

        var assignment = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = true });
        assignment.EnsureSuccessStatusCode();
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        await client.ReportGitCapabilityAsync(clientId, new RGitCapability(
            "read-only", "push-dry-run failed (128): permission denied", DateTime.UtcNow), CancellationToken.None);

        var admitted = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner"));

        Assert.True(
            admitted.Status == RClaimStatus.Claimed,
            $"Expected project-scoped admission, got {admitted.Status}: {admitted.Message}");
        Assert.Equal(TaskKey, admitted.JobId);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));
    }

    [Fact]
    public async Task Project_without_write_permission_is_refused_and_card_stays_ready()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Project delivery denied", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/read-only-project.git");

        var request = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner");
        var offered = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, offered.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));

        var refused = await client.ClaimAsync(request with
        {
            ProjectPreflight = new Runner::AgentRunner.RunnerProjectPreflightReport(
                offered.ProjectId!, offered.RegistrationFingerprint!, false,
                "write probe failed (128): permission denied",
                DateTime.UtcNow, offered.RepositoryUrl!, offered.RepositoryUrl!),
        }, CancellationToken.None);

        Assert.Equal(RClaimStatus.PreflightFailed, refused.Status);
        Assert.Contains("permission denied", refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));
        using (var taskJson = JsonDocument.Parse(File.ReadAllText(
                   Path.Combine(_watchPath, TaskStates.Ready, TaskKey, "task.json"))))
        {
            Assert.False(taskJson.RootElement.TryGetProperty("remoteClaimFailure", out _));
        }

        var identities = await http.GetFromJsonAsync<List<ClientSummary>>("/api/clients");
        var host = Assert.Single(identities!, identity => identity.Id == client.ClientId);
        var failure = Assert.Single(host.RunnerProjectPreflights);
        Assert.Equal("failed", failure.Status);
        Assert.Contains("permission denied", failure.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_failed_preflight_is_probed_again_at_once_after_the_hosts_credentials_change()
    {
        // 1 November 2026: a cached write-probe failure kept refusing claims after
        // the host's credentials had been repaired.
        SeedTask(TaskStates.Ready, TaskKey, "Credential repaired", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/repaired-project.git");
        // The server stamps its own receipt time; the host's report time is not read.
        var reportedAt = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var request = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner",
            RepositoryCredentialGeneration: "generation-read");

        var offered = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, offered.Status);
        var refused = await client.ClaimAsync(request with
        {
            ProjectPreflight = new Runner::AgentRunner.RunnerProjectPreflightReport(
                offered.ProjectId!, offered.RegistrationFingerprint!, false,
                "write probe failed (128): The requested URL returned error: 403",
                reportedAt, offered.RepositoryUrl!, offered.RepositoryUrl!),
        }, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightFailed, refused.Status);

        var unchanged = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightFailed, unchanged.Status);

        var repaired = request with { RepositoryCredentialGeneration = "generation-write" };
        var reprobe = await client.ClaimAsync(repaired, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, reprobe.Status);
        var admitted = await client.ClaimAsync(repaired with
        {
            ProjectPreflight = new Runner::AgentRunner.RunnerProjectPreflightReport(
                reprobe.ProjectId!, reprobe.RegistrationFingerprint!, true,
                "clone/fetch URLs match registration; target branch exists; write probe succeeded",
                reportedAt, reprobe.RepositoryUrl!, reprobe.RepositoryUrl!),
        }, CancellationToken.None);

        Assert.True(
            admitted.Status == RClaimStatus.Claimed,
            $"Expected the claim after a fresh preflight, got {admitted.Status}: {admitted.Message}");
        Assert.Equal(TaskKey, admitted.JobId);
    }

    [Fact]
    public async Task Failed_project_preflight_does_not_block_another_assigned_project()
    {
        const string deliverableProjectName = "deliverable-project";
        var deliverableWatchPath = Path.Combine(_workspace, "projects", deliverableProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(deliverableWatchPath, state));
        SeedTask(TaskStates.Ready, "AGT-BLOCKED-REPO", "Blocked repository", "Prompt.");
        SeedTask(
            TaskStates.Ready,
            "DVP-001",
            "Deliverable repository",
            "Prompt.",
            watchPath: deliverableWatchPath,
            order: 2);
        using var factory = BuildFactory(
            additionalProjectName: deliverableProjectName,
            additionalWatchPath: deliverableWatchPath);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/blocked-project.git");
        await AssignRemoteAsync(http, deliverableProjectName);
        var projects = await http.GetFromJsonAsync<List<ProjectSummary>>("/api/projects");
        var deliverableProject = Assert.Single(
            projects!,
            project => string.Equals(project.DisplayName, deliverableProjectName, StringComparison.Ordinal));
        await AddRepositoryUrlAsync(
            http,
            "https://github.com/example/deliverable-project.git",
            deliverableProject.Id);

        var request = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner");
        var blockedOffer = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, blockedOffer.Status);
        var blocked = await client.ClaimAsync(request with
        {
            ProjectPreflight = new Runner::AgentRunner.RunnerProjectPreflightReport(
                blockedOffer.ProjectId!, blockedOffer.RegistrationFingerprint!, false,
                "write probe failed (128): repository-specific permission denied",
                DateTime.UtcNow, blockedOffer.RepositoryUrl!, blockedOffer.RepositoryUrl!),
        }, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightFailed, blocked.Status);

        var deliverableOffer = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, deliverableOffer.Status);
        Assert.Equal(deliverableProject.Id, deliverableOffer.ProjectId);

        var admitted = await client.ClaimAsync(request with
        {
            ProjectPreflight = new Runner::AgentRunner.RunnerProjectPreflightReport(
                deliverableOffer.ProjectId!, deliverableOffer.RegistrationFingerprint!, true,
                "clone/fetch URLs match registration; target branch exists; write probe succeeded",
                DateTime.UtcNow, deliverableOffer.RepositoryUrl!, deliverableOffer.RepositoryUrl!),
        }, CancellationToken.None);

        Assert.True(
            admitted.Status == RClaimStatus.Claimed,
            $"Expected second project claim, got {admitted.Status}: {admitted.Message}");
        Assert.Equal(deliverableProject.Id, admitted.ProjectId);
        Assert.True(Directory.Exists(Path.Combine(
            _watchPath, TaskStates.Ready, "AGT-BLOCKED-REPO")));
    }

    /// <summary>
    /// AGT-2302 / AGT-2376: capacity is a host fact. The daemon's bootstrap
    /// value seeds the central ceiling on first contact, the ceiling then holds
    /// further claims, the slot ledger is derived from it (never "active + 1"),
    /// and an operator raise takes effect on the next poll.
    /// </summary>
    [Fact]
    public async Task Host_ceiling_admits_up_to_its_capacity_and_holds_further_claims()
    {
        SeedTask(TaskStates.Ready, "AGT-CAP-A", "First", "Prompt.");
        SeedTask(TaskStates.Ready, "AGT-CAP-B", "Second", "Prompt.");
        SeedTask(TaskStates.Ready, "AGT-CAP-C", "Third", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/writable-project.git");

        // The daemon reports RUNNER_MAX_PARALLELISM=2; the server adopts it as
        // the host's central ceiling and echoes the policy back on every poll.
        var request = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner")
        {
            BootstrapMaxParallelism = 2,
        };
        var first = await ClaimWithSuccessfulPreflightAsync(client, request);
        Assert.Equal(RClaimStatus.Claimed, first.Status);
        Assert.Equal(2, first.DesiredMaxParallelism);
        Assert.Equal(RunnerRampStrategies.Balanced, first.RampStrategy);

        var second = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, second.Status);
        Assert.NotEqual(first.TaskKey, second.TaskKey);

        // Ceiling reached: the third poll is held, and says why.
        var held = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, held.Status);
        Assert.Equal(HostAdmissionReasons.CeilingReached, held.AdmissionReason);
        Assert.Contains("2/2", held.Message);

        // The ledger describes a capacity, not the daemon's breathing headroom.
        var clients = await http.GetFromJsonAsync<List<ClientSummary>>("/api/clients");
        var host = Assert.Single(clients!, item => item.Id == client.ClientId);
        Assert.Equal(2, host.RunnerDesiredMaxParallelism);
        Assert.Equal(2, host.RunnerActiveSlots);
        Assert.Equal(0, host.RunnerAvailableSlots);

        // Raising the central ceiling frees a slot on the very next poll.
        var raised = await http.PutAsJsonAsync(
            $"/api/clients/{Uri.EscapeDataString(client.ClientId)}/runner-capacity",
            new { maxParallelism = 3, targetLoadPercent = 85, rampStrategy = "aggressive" });
        raised.EnsureSuccessStatusCode();

        var third = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, third.Status);
        Assert.Equal(3, third.DesiredMaxParallelism);
        Assert.Equal(RunnerRampStrategies.Aggressive, third.RampStrategy);
    }

    /// <summary>
    /// Review fix (AGT-2302 / AGT-2376): the deprecated per-project
    /// <c>maxParallelism</c> may narrow the seeded host ceiling, never raise it.
    /// Seeding a project cap of 6 onto a daemon that runs 2 would let the server
    /// hand out three times the slots the host actually has. The editing route is
    /// back because local execution still limits itself by the same value.
    /// </summary>
    [Fact]
    public async Task Project_max_parallelism_narrows_the_host_seed_but_never_raises_it()
    {
        SeedTask(TaskStates.Ready, "AGT-SEED-A", "First", "Prompt.");
        SeedTask(TaskStates.Ready, "AGT-SEED-B", "Second", "Prompt.");
        SeedTask(TaskStates.Ready, "AGT-SEED-C", "Third", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/seed-clamp.git");

        var projectCap = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/max-parallelism", new { maxParallelism = 6 });
        projectCap.EnsureSuccessStatusCode();

        var request = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner")
        {
            BootstrapMaxParallelism = 2,
        };
        var first = await ClaimWithSuccessfulPreflightAsync(client, request);
        Assert.Equal(RClaimStatus.Claimed, first.Status);
        Assert.Equal(2, first.DesiredMaxParallelism);

        var second = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, second.Status);

        // The project asked for 6, the daemon can run 2: the third poll is held.
        var held = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, held.Status);
        Assert.Equal(HostAdmissionReasons.CeilingReached, held.AdmissionReason);

        var clients = await http.GetFromJsonAsync<List<ClientSummary>>("/api/clients");
        Assert.Equal(2, Assert.Single(clients!, item => item.Id == client.ClientId)
            .RunnerDesiredMaxParallelism);
    }

    /// <summary>
    /// Review fix (AGT-2302 / AGT-2376): a daemon that declares no capacity of
    /// its own is not capped from a project value alone. Without a declaration
    /// the server enforces nothing - the fleet keeps behaving exactly as before.
    /// </summary>
    [Fact]
    public async Task Host_that_declares_no_capacity_is_not_capped_by_a_project_value()
    {
        SeedTask(TaskStates.Ready, "AGT-NOCAP-A", "First", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync(ProjectName, "service", CancellationToken.None);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/no-declared-capacity.git");

        var projectCap = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/max-parallelism", new { maxParallelism = 6 });
        projectCap.EnsureSuccessStatusCode();

        // Posted raw: an old daemon sends neither its bootstrap value nor an
        // adopted one, and the runner client would otherwise fill both in.
        var response = await http.PostAsJsonAsync("/api/runner/claim", new
        {
            runnerId = RunnerId,
            runnerName = ProjectName,
            hostname = "host",
            pid = 1,
            backendName = "remote-runner",
            availableSlots = 1,
        });
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(
            !body.RootElement.TryGetProperty("desiredMaxParallelism", out var ceiling)
            || ceiling.ValueKind == JsonValueKind.Null,
            "A project value alone must not become a server-enforced host ceiling.");

        var clients = await http.GetFromJsonAsync<List<ClientSummary>>("/api/clients");
        Assert.Null(Assert.Single(clients!, item => item.Id == client.ClientId)
            .RunnerDesiredMaxParallelism);
    }

    [Fact]
    public async Task Green_project_preflight_is_cached_for_the_following_card()
    {
        SeedTask(TaskStates.Ready, "AGT-PREFLIGHT-A", "First", "Prompt.");
        SeedTask(TaskStates.Ready, "AGT-PREFLIGHT-B", "Second", "Prompt.");
        SeedTask(TaskStates.Ready, "AGT-PREFLIGHT-C", "Third", "Prompt.");
        SeedTask(TaskStates.Ready, "AGT-PREFLIGHT-D", "Fourth", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(
            http,
            RunnerId,
            options: RunnerOptions("claude", hostMaxParallelism: 4));
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/writable-project.git");

        var request = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner");
        var first = await ClaimWithSuccessfulPreflightAsync(client, request);
        Assert.Equal(RClaimStatus.Claimed, first.Status);

        // One direct poll claims the following card. A PreflightRequired reply
        // here would force the daemon into an additional request roundtrip.
        var following = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, following.Status);
        Assert.NotEqual(first.TaskKey, following.TaskKey);

        var branchChange = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/integration-branch",
            new { branch = "release" });
        branchChange.EnsureSuccessStatusCode();
        var branchInvalidated = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, branchInvalidated.Status);
        Assert.Equal("release", branchInvalidated.DefaultBranch);

        var afterBranchChange = await client.ClaimAsync(request with
        {
            ProjectPreflight = new Runner::AgentRunner.RunnerProjectPreflightReport(
                branchInvalidated.ProjectId!, branchInvalidated.RegistrationFingerprint!, true,
                "clone/fetch URLs match registration; write probe succeeded",
                DateTime.UtcNow, branchInvalidated.RepositoryUrl!, branchInvalidated.RepositoryUrl!),
        }, CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, afterBranchChange.Status);

        var registrationChange = await http.PutAsJsonAsync(
            "/api/projects/PROJ-001/urls/url-1",
            new { label = "repo", url = "https://github.com/example/re-registered-project.git" });
        registrationChange.EnsureSuccessStatusCode();
        var invalidated = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, invalidated.Status);
        Assert.Equal("https://github.com/example/re-registered-project.git", invalidated.RepositoryUrl);
    }

    [Fact]
    public async Task Daemon_claim_skips_assigned_project_without_repository_url()
    {
        SeedTask(TaskStates.Ready, TaskKey, "No remote repository", "Prompt.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);

        var assignment = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = true });
        assignment.EnsureSuccessStatusCode();
        // Declared so the preflight row can report the delivery target; blank
        // would mean "derive from the checkout's origin/HEAD", and this fixture
        // deliberately has no checkout.
        (await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/integration-branch",
            new { branch = "develop" })).EnsureSuccessStatusCode();

        // The registry invariant is visible in Remote Hosts before the Runner
        // ever polls. Operators do not need a failed claim to discover the
        // missing repository registration.
        var beforeClaim = await http.GetFromJsonAsync<List<ClientSummary>>("/api/clients");
        var registeredHost = Assert.Single(beforeClaim!, identity => identity.Id == client.ClientId);
        var registryWarning = Assert.Single(registeredHost.RunnerProjectPreflights);
        Assert.Equal("failed", registryWarning.Status);
        Assert.Contains("repositoryUrl is missing", registryWarning.Detail, StringComparison.Ordinal);

        var claim = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner"), CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.Null(claim.RepositoryUrl);
        Assert.Contains("not remote-capable", claim.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("repository URL is not configured", claim.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));

        var identities = await http.GetFromJsonAsync<List<ClientSummary>>("/api/clients");
        var host = Assert.Single(identities!, identity => identity.Id == client.ClientId);
        var projectFailure = Assert.Single(host.RunnerProjectPreflights);
        Assert.Equal("failed", projectFailure.Status);
        Assert.Equal("develop", projectFailure.TargetBranch);
        Assert.Contains("repository URL is not configured", projectFailure.Detail, StringComparison.OrdinalIgnoreCase);

        using var rejectionPublication = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await factory.Services.GetRequiredService<TaskIndexCache>()
            .WaitForCurrentMutationPublicationAsync(rejectionPublication.Token);
        using var grouped = await http.GetAsync("/api/tasks/grouped");
        grouped.EnsureSuccessStatusCode();
        using var groupedJson = JsonDocument.Parse(await grouped.Content.ReadAsStringAsync());
        var card = Assert.Single(groupedJson.RootElement.GetProperty("ready").EnumerateArray());
        var rejection = card.GetProperty("executionLocation").GetProperty("lastRejection");
        Assert.Equal("repository-url-missing", rejection.GetProperty("code").GetString());
        Assert.Equal(RunnerId, rejection.GetProperty("runnerId").GetString());
        Assert.Equal("project has no repositoryUrl", rejection.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Daemon_claim_records_build_profile_gate_on_every_ready_card_before_filtering()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Profile validation blocks pickup", "Prompt.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);

        (await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = true })).EnsureSuccessStatusCode();
        (await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/build-profile",
            new { stack = "dotnet", buildCmds = new[] { "dotnet build" } })).EnsureSuccessStatusCode();

        var claim = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner"), CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));
        using var rejectionPublication = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await factory.Services.GetRequiredService<TaskIndexCache>()
            .WaitForCurrentMutationPublicationAsync(rejectionPublication.Token);
        using var grouped = await http.GetAsync("/api/tasks/grouped");
        grouped.EnsureSuccessStatusCode();
        using var groupedJson = JsonDocument.Parse(await grouped.Content.ReadAsStringAsync());
        var card = Assert.Single(groupedJson.RootElement.GetProperty("ready").EnumerateArray());
        var rejection = card.GetProperty("executionLocation").GetProperty("lastRejection");
        Assert.Equal("build-profile-gate", rejection.GetProperty("code").GetString());
        Assert.Equal(RunnerId, rejection.GetProperty("runnerId").GetString());
        Assert.Contains(
            "not yet validated",
            rejection.GetProperty("reason").GetString(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Daemon_claim_skips_project_that_opts_out_of_remote_execution()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Machine-bound", "Prompt.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);

        var assignment = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = false });
        assignment.EnsureSuccessStatusCode();

        var claim = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner"), CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));
    }

    private sealed class DelayedRedGate : IBuildTestGateRunner
    {
        private readonly TaskCompletionSource<BuildTestGateRequest> _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BuildTestGateRequest> Started => _started.Task;
        public void Release() => _release.TrySetResult();

        public async Task<BuildTestGateResult> RunAsync(BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles, AgentStudio.Shared.BuildProfile? profile,
            PostStepMode mode, TimeSpan timeout, CancellationToken ct)
        {
            _started.TrySetResult(request);
            await _release.Task.WaitAsync(ct);
            return new BuildTestGateResult(BuildTestGateVerdict.Fail, 1, 10,
                "dotnet test failed", "test gate red", true, false)
            {
                ExpectedSha = request.ExpectedSha,
                TestedSha = request.ExpectedSha,
                GateId = request.GateId,
                FailureKind = BuildTestGateFailureKind.Code,
            };
        }
    }

    private WebApplicationFactory<Program> BuildFactory(
        IAtomicJsonFileWriter? writer = null,
        int? remoteRequeueGraceSeconds = null,
        string? additionalProjectName = null,
        string? additionalWatchPath = null,
        ICliOneShot? summaryOneShot = null,
        string? repositoryPath = null,
        string? primaryProjectName = null,
        string? primaryWatchPath = null,
        Func<DateTime>? authorityNow = null,
        int? remoteClaimFailureBudget = null,
        Func<IServiceProvider, ICauseWaitRelease>? causeWaitReleaseFactory = null,
        ICauseWaitMarkerStore? causeWaitMarkers = null,
        TimeProvider? clock = null,
        IBuildTestGateRunner? gateRunner = null,
        Func<DateTime>? leaseNow = null,
        AgentStudio.Security.RunnerPrincipal? claimingRunner = null,
        LeaseRace? leaseRace = null) =>
        new WebApplicationFactory<Program>()
            .WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Test");
                // These end-to-end runs exercise the product workers and the
                // startup sweeps (watcher, runner, review evidence projection,
                // journaled continuations), so they keep the production startup.
                b.UseSetting("Startup:HostedServices", "true");
                b.UseSetting("Startup:RepairSweeps", "true");
                if (claimingRunner is not null)
                    b.ConfigureServices(services => services.AddSingleton<IStartupFilter>(
                        new RunnerPrincipalInjection(claimingRunner, "/api/runner/claim")));
                b.ConfigureAppConfiguration((_, cfg) =>
                {
                    var values = new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _workspace,
                        ["WatchPaths:0:Name"] = primaryProjectName ?? ProjectName,
                        ["WatchPaths:0:Path"] = primaryWatchPath ?? _watchPath,
                        ["WatchPaths:0:RootPath"] = repositoryPath ?? _watchPath,
                        ["WatchPaths:0:RepositoryPath"] = repositoryPath ?? _watchPath,
                        ["ReviewDecisionOrchestrator:Enabled"] = "false",
                        ["Runner:RunLiveness:Enabled"] = authorityNow is null ? null : "false",
                        ["Runner:ReviewInfrastructureRetry:Enabled"] = authorityNow is null ? null : "false",
                        ["Runner:RemoteRequeue:GraceSeconds"] =
                            remoteRequeueGraceSeconds?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["Runner:RemoteClaimFailureBudget"] =
                            remoteClaimFailureBudget?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    };
                    if (!string.IsNullOrWhiteSpace(additionalProjectName)
                        && !string.IsNullOrWhiteSpace(additionalWatchPath))
                    {
                        values["WatchPaths:1:Name"] = additionalProjectName;
                        values["WatchPaths:1:Path"] = additionalWatchPath;
                        values["WatchPaths:1:RootPath"] = additionalWatchPath;
                        values["WatchPaths:1:RepositoryPath"] = additionalWatchPath;
                    }
                    cfg.AddInMemoryCollection(values);
                });
                if (writer is not null || summaryOneShot is not null || authorityNow is not null || leaseNow is not null
                    || causeWaitReleaseFactory is not null || causeWaitMarkers is not null
                    || clock is not null || gateRunner is not null || leaseRace is not null)
                {
                    b.ConfigureTestServices(services =>
                    {
                        if (leaseRace is not null)
                            services.AddSingleton<AgentStudio.Cli.IModelSelectionService>(sp => new LeaseRaceSelection(
                                sp.GetRequiredService<AgentStudio.Cli.ModelSelectionService>(),
                                sp.GetRequiredService<RunLeaseService>, leaseRace));
                        if (gateRunner is not null)
                        {
                            services.RemoveAll<IBuildTestGateRunner>();
                            services.AddSingleton(gateRunner);
                        }
                        if (writer is not null)
                            services.AddSingleton<IAtomicJsonFileWriter>(writer);
                        if (causeWaitReleaseFactory is not null)
                            services.AddSingleton(causeWaitReleaseFactory);
                        if (causeWaitMarkers is not null)
                            services.AddSingleton(causeWaitMarkers);
                        if (clock is not null)
                            services.AddSingleton(clock);
                        if (summaryOneShot is not null)
                        {
                            services.AddSingleton(
                                new CliOneShotRegistry([summaryOneShot]));
                        }
                        if (authorityNow is not null)
                        {
                            services.RemoveAll<AttemptAuthorityService>();
                            services.AddSingleton(sp => new AttemptAuthorityService(
                                sp.GetRequiredService<IConfiguration>(),
                                sp.GetRequiredService<ILogger<AttemptAuthorityService>>(),
                                authorityNow,
                                sp.GetRequiredService<IAtomicJsonFileWriter>()));
                        }
                        if (leaseNow is not null)
                        {
                            services.RemoveAll<RunLeaseService>();
                            services.AddSingleton(sp => new RunLeaseService(
                                sp.GetRequiredService<ILogger<RunLeaseService>>(),
                                sp.GetRequiredService<AttemptAuthorityService>(), leaseNow));
                            services.RemoveAll<AgentStudio.Runner.RemoteRunStopRequestStore>();
                            services.AddSingleton(new AgentStudio.Runner.RemoteRunStopRequestStore(
                                _workspace, leaseNow));
                        }
                    });
                }
            });

    /// <summary>
    /// AGT-2850 fixture: the queued Haiku summary one-shot dies with the load
    /// throttle's <see cref="TaskCanceledException"/> for the first
    /// <c>cancelledCalls</c> summary calls, then recovers.
    /// </summary>
    private sealed class CancellingSummaryOneShot(int cancelledCalls) : ICliOneShot
    {
        private readonly object _gate = new();

        public string CliType => CliTypes.Claude;

        public int SummaryCalls { get; private set; }

        public Task<CliOneShotResult> RunAsync(
            CliOneShotRequest request,
            CancellationToken ct = default)
        {
            var isSummary = string.Equals(
                request.Source,
                AdHocUsageSources.SummaryGeneration,
                StringComparison.Ordinal);
            bool cancel;
            lock (_gate)
            {
                if (isSummary) SummaryCalls++;
                cancel = isSummary && SummaryCalls <= cancelledCalls;
            }
            if (cancel) throw new TaskCanceledException("A task was canceled.");

            const string markdown = """
                # Status

                - Result: Success
                - Case: bugfix
                - Duration: Unknown

                ## Overview

                - Problem: A saturated host refused the Result summary.
                - Solution: Done and verified by the remote result fixture.

                ## What Was Done

                - Published the owed summary from the queued retry.

                ## Open Items

                - None.
                """;
            var requestedAt = DateTime.UtcNow;
            var completedAt = requestedAt.AddMilliseconds(1);
            return Task.FromResult(new CliOneShotResult(
                Ok: true,
                ExitCode: 0,
                Stdout: markdown,
                Stderr: string.Empty,
                Duration: TimeSpan.FromMilliseconds(1),
                ParsedText: markdown,
                Usage: null,
                RichUsage: null,
                Latency: new AgentMessageLatency(
                    RequestedAt: requestedAt,
                    CompletedAt: completedAt,
                    TotalMs: 1),
                Error: null));
        }
    }

    private sealed class StubSummaryOneShot : ICliOneShot
    {
        private readonly object _gate = new();
        private readonly Queue<bool> _outcomes;
        private bool _lastOutcome;

        public StubSummaryOneShot(params bool[] outcomes)
        {
            _outcomes = new Queue<bool>(outcomes.Length == 0 ? [true] : outcomes);
            _lastOutcome = _outcomes.Last();
        }

        public string CliType => CliTypes.Claude;

        public int Calls { get; private set; }

        public Task<CliOneShotResult> RunAsync(
            CliOneShotRequest request,
            CancellationToken ct = default)
        {
            var isSummary = string.Equals(
                request.Source,
                AdHocUsageSources.SummaryGeneration,
                StringComparison.Ordinal);
            bool succeed;
            lock (_gate)
            {
                if (isSummary)
                {
                    Calls++;
                    if (_outcomes.Count > 0) _lastOutcome = _outcomes.Dequeue();
                    succeed = _lastOutcome;
                }
                else
                {
                    succeed = _lastOutcome;
                }
            }
            const string markdown = """
                # Status

                - Result: Success
                - Case: bugfix
                - Duration: Unknown

                ## Overview

                - Problem: The remote task needed a durable result protocol.
                - Solution: Done and verified by the remote result fixture.

                ## What Was Done

                - Uploaded all remote evidence before teardown.

                ## Open Items

                - None.
                """;
            var requestedAt = DateTime.UtcNow;
            var completedAt = requestedAt.AddMilliseconds(1);
            return Task.FromResult(new CliOneShotResult(
                Ok: succeed,
                ExitCode: succeed ? 0 : 1,
                Stdout: succeed ? markdown : string.Empty,
                Stderr: succeed ? string.Empty : isSummary ? "summary fixture failed" : "not a summary fixture",
                Duration: completedAt - requestedAt,
                ParsedText: succeed ? markdown : string.Empty,
                Usage: null,
                RichUsage: null,
                Latency: new AgentMessageLatency(
                    RequestedAt: requestedAt,
                    CompletedAt: completedAt,
                    TotalMs: 1),
                Error: succeed ? null : isSummary ? "summary fixture failed" : "not a summary fixture"));
        }
    }

    private ReviewAttemptDto SeedReviewAttempt(
        IServiceProvider services,
        bool includeResultEnvelope,
        string taskKey = TaskKey,
        Contract.ReviewPlanDto? plan = null,
        string seed = "")
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        const string baseSha = "4136f00d4136f00d4136f00d4136f00d4136f00d";
        const string repositoryUrl = "https://example.invalid/agent-studio.git";
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(repositoryUrl)!;
        var authority = services.GetRequiredService<AttemptAuthorityService>();
        var run = authority.AcquireRun(
            taskKey,
            repositoryId,
            null,
            RunnerId,
            "coding-host",
            120,
            "seed-review-run" + seed).RunAttempt!;
        var envelope = includeResultEnvelope
            ? new Contract.ImmutableResultEnvelope(
                repositoryId,
                run.AttemptId,
                baseSha,
                resultSha,
                "refs/heads/agent-studio/results/review-budget",
                null,
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                RepositoryUrl: repositoryUrl)
            : null;
        var settled = authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId,
                run.LastFence,
                run.AuthorityEpoch,
                "seed-review-completion" + seed),
            Outcome = "done",
            ResultSha = resultSha,
            ResultEnvelope = envelope,
        });
        Assert.True(settled.Accepted);
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey,
            repositoryId,
            resultSha,
            run.AttemptId,
            "requirements",
            "policy",
            [],
            "seed-review-attempt" + seed,
            RepositoryUrl: repositoryUrl,
            Plan: plan));
        Assert.True(created.Accepted);
        return created.ReviewAttempt!;
    }

    /// <summary>
    /// The review registration a current review host sends
    /// (<c>RunnerCapabilityProbe.ReviewRegistrationCapabilities</c>). Since the
    /// versioned review library, a plan built by <c>RemoteReviewPlanBuilder</c>
    /// is sealed as library version 1, and only an executor that registered
    /// <c>review:library-step:v1</c> plus the CLI and provider keys of its
    /// semantic aspects (Codex by default) can claim it.
    /// </summary>
    private static readonly string[] ReviewExecutorCapabilities =
    [
        Contract.ReviewCapabilities.ReviewExecutor,
        Contract.ReviewCapabilities.BaselineComparison,
        Contract.ReviewCapabilities.DependencyPreparation,
        Contract.ReviewCapabilities.GitMaterialization,
        Contract.ReviewCapabilities.SemanticReview,
        Contract.ReviewCapabilities.LibraryStepV1,
        Contract.ReviewCapabilities.ToolStepDependencies,
        Contract.CapabilityProtocol.CliExecution(CliTypes.Codex),
        Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Codex),
    ];

    private static async Task RegisterReviewExecutorAsync(
        HttpClient http,
        string runnerId,
        string instanceId)
    {
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{runnerId}",
            new Contract.RegisterRunnerRequest(
                runnerId,
                "review-host",
                instanceId,
                "1.0.0",
                Contract.TaskServerProtocol.Current,
                ReviewExecutorCapabilities));
        registration.EnsureSuccessStatusCode();
        var registered = (await registration.Content.ReadFromJsonAsync<Contract.RunnerDto>())!;
        var capability = await http.PutAsJsonAsync($"/api/v1/runners/{runnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(runnerId, instanceId,
                Contract.CapabilityProtocol.CurrentSchemaVersion, registered.LastSeenAt, 300, 1,
                [new Contract.AdvertisedCapabilityDto(Contract.ReviewCapabilities.CodexCheckoutRead, "review", "ready")]));
        capability.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// One green candidate evidence row per sealed plan command. A Pass report
    /// on a library-version-1 plan must account for every required step and
    /// echo its envelope, or the report is refused as a step digest mismatch.
    /// </summary>
    private static Contract.ReviewCommandEvidenceDto[] SealedPlanEvidence(Contract.ReviewClaimResponse claim)
    {
        var lease = claim.Lease!;
        var subject = claim.Subject!;
        return subject.Plan.Commands
            .Select(command => new Contract.ReviewCommandEvidenceDto(
                command.StepId,
                command.Aspect,
                command.FileName,
                command.Arguments,
                subject.ExpectedResultSha,
                subject.ExpectedResultSha,
                new string('c', 40),
                lease.AcquiredAt,
                lease.AcquiredAt,
                0,
                null,
                new string('d', 64),
                new string('e', 64),
                ExecutionKind: command.ExecutionKind,
                ExecutorId: lease.ExecutorId,
                HostId: lease.HostId,
                AttemptId: lease.AttemptId,
                LibraryStep: command.LibraryStep))
            .ToArray();
    }

    [Fact]
    public async Task Monolith_v1_review_executor_accepts_capability_advertisement()
    {
        const string reviewRunnerId = "review-runner-capabilities";
        const string reviewInstance = "review-capability-host:4243";

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        var advertisedAt = DateTime.UtcNow;

        var response = await http.PutAsJsonAsync(
            $"/api/v1/runners/{reviewRunnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(
                reviewRunnerId,
                reviewInstance,
                Contract.CapabilityProtocol.CurrentSchemaVersion,
                advertisedAt,
                180,
                1,
                [
                    new(
                        Contract.CapabilityProtocol.ReviewExecutor,
                        "executor",
                        Identity: "review"),
                    new(
                        Contract.ReviewCapabilities.SemanticReview,
                        "review",
                        Identity: "remote-review"),
                    new(
                        Contract.ReviewCapabilities.BaselineComparison,
                        "review",
                        Identity: "merge-base"),
                ]));

        response.EnsureSuccessStatusCode();
        var snapshot =
            await response.Content.ReadFromJsonAsync<Contract.RunnerCapabilitySnapshotDto>();
        Assert.NotNull(snapshot);
        Assert.Equal(reviewRunnerId, snapshot.RunnerId);
        Assert.Equal(reviewInstance, snapshot.InstanceId);
        Assert.Equal("open", snapshot.HostAdmission.AdmissionState);
        Assert.Contains(
            snapshot.Capabilities,
            capability => capability.Key == Contract.CapabilityProtocol.ReviewExecutor
                          && capability.HealthState == Contract.CapabilityHealthStates.Healthy
                          && capability.IsFresh);
    }

    [Fact]
    public async Task Unknown_authority_review_report_returns_LeaseExpired_quickly()
    {
        const string executorId = "review-runner-unknown-authority";
        const string instanceId = "review-host:unknown-authority";
        const string expectedSha = "589c462f589c462f589c462f589c462f589c462f";
        var request = new Contract.ReviewReportRequest(
            executorId,
            instanceId,
            "lease-unknown-authority",
            1,
            "unknown-authority-report",
            "Pass",
            null,
            "The report must fail at the authority boundary.",
            new Contract.ReviewWorkspaceProofDto(
                "repository-unknown-authority",
                expectedSha,
                expectedSha,
                expectedSha,
                false,
                false,
                new string('c', 64),
                "review-unknown-authority-f1"),
            new Contract.ReviewEnvironmentDto(
                "review-host",
                executorId,
                instanceId,
                "linux",
                "x64",
                "10.0",
                new Dictionary<string, string>(),
                new Dictionary<string, string>()),
            [],
            [],
            [new Contract.ReviewVerdictDto(
                "build-tests",
                "pass",
                "Verified",
                "Build and tests passed.")],
            1);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        // Warm the host first: the invariant under test is that the REPORT
        // returns quickly at the authority boundary, not that a cold Kestrel
        // pipeline JITs within the same budget - on a loaded Windows host the
        // first request alone can eat the two seconds.
        (await http.GetAsync("/healthz")).EnsureSuccessStatusCode();
        using var response = await http.PostAsJsonAsync(
                "/api/v1/reviews/attempts/review_unknown_authority/report",
                request)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<Contract.ApiError>();
        Assert.NotNull(error);
        Assert.Equal(AttemptWriteStatus.LeaseExpired.ToString(), error.Code);
    }

    private static Contract.ReviewReportRequest InfrastructureReport(
        Contract.ReviewClaimResponse claim,
        string runnerId,
        string instanceId,
        string idempotencyKey,
        string failureClassification = "SnapshotUnavailable",
        string summary = "The immutable snapshot was unavailable.")
    {
        return new Contract.ReviewReportRequest(
            runnerId,
            instanceId,
            claim.Lease!.LeaseId,
            claim.Lease.Fence,
            idempotencyKey,
            "ReviewInfra",
            failureClassification,
            summary,
            new Contract.ReviewWorkspaceProofDto(
                claim.Subject!.RepositoryId,
                claim.Subject.ExpectedResultSha,
                claim.Subject.ExpectedResultSha,
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                false,
                false,
                "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
                claim.Lease.ResourceNamespace),
            new Contract.ReviewEnvironmentDto(
                "review-host",
                runnerId,
                instanceId,
                "linux",
                "x64",
                "10.0",
                new Dictionary<string, string>(),
                new Dictionary<string, string>()),
            [],
            [],
            [],
            claim.Lease.AuthorityEpoch);
    }

    private static async Task<Runner::AgentRunner.RunnerClaimResponse> ClaimWithSuccessfulPreflightAsync(
        RClient client,
        RClaim request)
    {
        var offered = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, offered.Status);
        Assert.False(string.IsNullOrWhiteSpace(offered.ProjectId));
        Assert.False(string.IsNullOrWhiteSpace(offered.RepositoryUrl));
        Assert.False(string.IsNullOrWhiteSpace(offered.RegistrationFingerprint));

        return await client.ClaimAsync(WithPreflight(request, offered), CancellationToken.None);
    }

    private static async Task<string> RegisterCodingRunnerAsync(
        RClient client,
        HttpClient http,
        CancellationToken ct = default,
        IReadOnlyDictionary<string, string>? cliStatuses = null,
        DateTime? advertisedAt = null,
        IReadOnlyDictionary<string, string>? cliVersions = null)
    {
        var clientId = await client.RegisterAsync(ProjectName, "service", ct);
        var instanceId = $"{Environment.MachineName}:{Environment.ProcessId}";
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            new Contract.RegisterRunnerRequest(
                ProjectName,
                "test-host",
                instanceId,
                "1.0.0",
                Contract.TaskServerProtocol.Current,
                [Contract.ReviewCapabilities.CodingExecutor]),
            ct);
        registration.EnsureSuccessStatusCode();
        await AdvertiseCodingCapabilitiesAsync(
            http,
            cliStatuses
            ?? new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["claude"] = "ready",
                ["codex"] = "ready",
            },
            advertisedAt,
            cliVersions,
            ct);
        return clientId;
    }

    private static async Task AdvertiseCodingCapabilitiesAsync(
        HttpClient http,
        IReadOnlyDictionary<string, string> cliStatuses,
        DateTime? advertisedAt = null,
        IReadOnlyDictionary<string, string>? cliVersions = null,
        CancellationToken ct = default)
    {
        var capabilities = new List<Contract.AdvertisedCapabilityDto>
        {
            new(Contract.CapabilityProtocol.CodingExecutor, "executor"),
            new(Contract.CapabilityProtocol.GitFetch, "source"),
            new(Contract.CapabilityProtocol.GitPush, "source"),
            new(Contract.CapabilityProtocol.RepositoryAccess, "source"),
            new(Contract.CapabilityProtocol.Disk, "foundation"),
            new(Contract.CapabilityProtocol.TaskServerConnectivity, "foundation"),
        };
        foreach (var (cliType, status) in cliStatuses)
        {
            capabilities.Add(new Contract.AdvertisedCapabilityDto(
                Contract.CapabilityProtocol.CliExecution(cliType),
                "cli-execution",
                status,
                Version: cliVersions is not null && cliVersions.TryGetValue(cliType, out var version)
                    ? version
                    : null));
            capabilities.Add(new Contract.AdvertisedCapabilityDto(
                Contract.CapabilityProtocol.ProviderAuthentication(cliType),
                "provider-auth",
                status));
        }
        var response = await http.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(
                RunnerId,
                $"{Environment.MachineName}:{Environment.ProcessId}",
                Contract.CapabilityProtocol.CurrentSchemaVersion,
                advertisedAt ?? DateTime.UtcNow,
                180,
                DateTime.UtcNow.Ticks,
                capabilities),
            ct);
        response.EnsureSuccessStatusCode();
    }

    private static JsonSerializerOptions CreateApiJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    private static async Task AddRepositoryUrlAsync(
        HttpClient http,
        string repositoryUrl,
        string projectId = "PROJ-001")
    {
        var response = await http.PostAsJsonAsync(
            $"/api/projects/{projectId}/urls",
            new { label = "repo", url = repositoryUrl });
        response.EnsureSuccessStatusCode();
    }

    private static async Task AssignRemoteAsync(
        HttpClient http,
        string projectName = ProjectName)
    {
        var assignment = await http.PutAsJsonAsync(
            $"/api/projects/{projectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = true });
        assignment.EnsureSuccessStatusCode();
    }

    private ROptions RunnerOptions(
        string cliBin,
        int hostMaxParallelism = 1,
        string? claudeCliBin = null) => new()
    {
        ServerUrl = "http://in-process",
        RunnerId = RunnerId,
        RunnerName = ProjectName,
        Hostname = Environment.MachineName,
        BackendName = "remote-runner",
        WorkDir = Path.Combine(_workspace, "remote-runner-work"),
        StateDir = Path.Combine(_workspace, "remote-runner-work", ".runner-state"),
        BaseBranch = "main",
        CliType = cliBin.Contains("codex", StringComparison.OrdinalIgnoreCase) ? "codex" : "claude",
        ClaudeCliBin = claudeCliBin ?? cliBin,
        TtlSeconds = 120,
        HeartbeatSeconds = 30,
        RunTimeoutSeconds = 30,
        HostMaxParallelism = hostMaxParallelism,
        PollSeconds = 1,
    };

    private void SeedTask(
        string state, string key, string title, string promptBody,
        string kind = TaskKinds.Task, string? cliType = null, string? model = null,
        string? thinkingLevel = null, string? watchPath = null, int order = 1,
        DateTime? enteredLaneAt = null, string? publicKey = null)
    {
        var dir = Path.Combine(watchPath ?? _watchPath, state, key);
        Directory.CreateDirectory(dir);
        var task = new Dictionary<string, object?> { ["id"] = key };
        if (publicKey is not null) task["key"] = publicKey;
        task["title"] = title;
        task["state"] = state;
        task["order"] = order;
        task["agent"] = cliType ?? "claude";
        task["kind"] = kind;
        task["cliType"] = cliType;
        task["model"] = model;
        task["thinkingLevel"] = thinkingLevel;
        task["enteredLaneAt"] = enteredLaneAt ?? DateTime.UtcNow;
        File.WriteAllText(Path.Combine(dir, "task.json"), JsonSerializer.Serialize(task));
        File.WriteAllText(Path.Combine(dir, "prompt.md"), promptBody);
        File.WriteAllText(Path.Combine(dir, "status.md"), "Result: pending.");
    }

    private async Task<string> SeedOriginAsync()
    {
        var origin = Path.Combine(_workspace, "origin.git");
        var seed = Path.Combine(_workspace, "origin-seed");
        // Pin the bare HEAD: without it the origin's default branch is whatever
        // the host's init.defaultBranch says, and a clone then may or may not
        // auto-check-out "main" (Git for Windows configures "main" system-wide,
        // stock git still defaults to "master").
        await GitAsync(_workspace, "init", "--bare", "--initial-branch=main", origin);
        await GitAsync(_workspace, "init", seed);
        await File.WriteAllTextAsync(Path.Combine(seed, "README.md"), "seed");
        await GitAsync(seed, "add", "--all");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "seed");
        await GitAsync(seed, "branch", "-M", "main");
        await GitAsync(seed, "remote", "add", "origin", origin);
        await GitAsync(seed, "push", "-u", "origin", "main");
        return origin;
    }

    /// <summary>Idle host: the review-slot admission gate opens.</summary>
    private static RTelemetry IdleHostTelemetry(int activeSlots) => new(
        DateTime.UtcNow, 1, 0.0, 0.0, 0.0, 1_000_000_000, 64_000_000_000,
        0, 0, 0, 0, Environment.ProcessorCount, activeSlots);

    /// <summary>One full load per core: the admission gate closes.</summary>
    private static RTelemetry BusyHostTelemetry(int activeSlots) => new(
        DateTime.UtcNow, 100, Environment.ProcessorCount, Environment.ProcessorCount,
        Environment.ProcessorCount, 32_000_000_000, 64_000_000_000,
        0, 0, 0, 0, Environment.ProcessorCount, activeSlots);

    /// <summary>
    /// A review-plan command that appends one line to a file. The plan carries
    /// a concrete executable, and the production plans name the Linux review
    /// host's <c>/bin/sh</c> - which does not exist on the Windows dev host
    /// this MachineBound class also runs on, where the always-present
    /// <c>powershell.exe</c> stands in.
    /// </summary>
    private static Contract.ReviewCommandDto AppendLineCommand(
        string stepId, string path, string line)
        => OperatingSystem.IsWindows()
            ? new Contract.ReviewCommandDto(
                stepId,
                "build-tests",
                "powershell",
                ["-NoProfile", "-Command", $"Add-Content -LiteralPath '{path}' -Value '{line}'"])
            : new Contract.ReviewCommandDto(
                stepId,
                "build-tests",
                "/bin/sh",
                ["-c", $"printf '{line}\\n' >> '{path}'"]);

    /// <summary>
    /// Like <see cref="AppendLineCommand"/> but parks until
    /// <paramref name="awaitedFile"/> exists first - the in-flight command a
    /// daemon restart must adopt rather than repeat.
    /// </summary>
    private static Contract.ReviewCommandDto AwaitFileThenAppendLineCommand(
        string stepId, string awaitedFile, string path, string line)
        => OperatingSystem.IsWindows()
            ? new Contract.ReviewCommandDto(
                stepId,
                "build-tests",
                "powershell",
                [
                    "-NoProfile",
                    "-Command",
                    $"while (-not (Test-Path -LiteralPath '{awaitedFile}')) {{ Start-Sleep -Milliseconds 50 }}; "
                    + $"Add-Content -LiteralPath '{path}' -Value '{line}'",
                ])
            : new Contract.ReviewCommandDto(
                stepId,
                "build-tests",
                "/bin/sh",
                [
                    "-c",
                    $"while [ ! -f '{awaitedFile}' ]; do sleep 0.05; done; "
                    + $"printf '{line}\\n' >> '{path}'",
                ]);

    [Fact]
    public async Task Review_host_runs_tool_and_agent_aspect_end_to_end_with_honest_step_location()
    {
        if (OperatingSystem.IsWindows()) return;
        const string reviewRunnerId = "review-runner-pipeline-parity";
        var origin = await SeedOriginAsync();
        // The claim resolves the project's develop integration line while this
        // fixture uses main for the result ref.
        await GitAsync(origin, "branch", "develop", "main");
        var resultSha = (await GitAsync(origin, "rev-parse", "refs/heads/main")).StdOut.Trim();
        var fakeCodex = Path.Combine(_workspace, "fake-review-codex.sh");
        await File.WriteAllTextAsync(fakeCodex, """
            #!/bin/sh
            printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"Exact subject reviewed.\n[[ASPECT_VERDICT: status=pass; summary=Remote code quality aspect passed.]]"}}'
            printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":34,"output_tokens":9,"cached_input_tokens":7}}'
            """);
        File.SetUnixFileMode(
            fakeCodex,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        SeedTask(
            TaskStates.AutoReview,
            TaskKey,
            "Run the remote pipeline",
            "Execute one tool gate and one semantic aspect on the review host.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(origin)!;
        var run = authority.AcquireRun(
            TaskKey,
            repositoryId,
            null,
            RunnerId,
            "coding-host",
            120,
            "remote-pipeline-run").RunAttempt!;
        var completed = authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId,
                run.LastFence,
                run.AuthorityEpoch,
                "remote-pipeline-run-complete"),
            Outcome = "done",
            ResultSha = resultSha,
            Reason = null,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(
                repositoryId,
                run.AttemptId,
                resultSha,
                resultSha,
                "refs/heads/main",
                null,
                new string('c', 64),
                RepositoryUrl: origin),
        });
        Assert.True(completed.Accepted);
        var task = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(TaskKey, _watchPath)!;
        var remotePlan = factory.Services.GetRequiredService<RemoteReviewPlanBuilder>()
            .Build(task, repositoryPath: null, projectSettings: null, "refs/heads/main");
        Assert.Contains(remotePlan.Commands, command =>
            command.ExecutionKind == Contract.ReviewCommandKinds.Tool);
        Assert.Contains(remotePlan.Commands, command =>
            command.ExecutionKind == Contract.ReviewCommandKinds.AgentAspect
            && command.StepId == "aspect-code-quality");
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            TaskKey,
            repositoryId,
            resultSha,
            run.AttemptId,
            "requirements",
            "remote-pipeline-policy",
            [],
            "remote-pipeline-review-create",
            RepositoryUrl: origin,
            ResultRef: "refs/heads/main",
            Plan: remotePlan));
        Assert.True(created.Accepted);

        var options = ReviewRunnerOptions(
            reviewRunnerId,
            claimMaxLoadPerCore: double.MaxValue,
            codexCliBin: fakeCodex);
        using var client = new RClient(
            http,
            reviewRunnerId,
            usesDurableTaskServer: true,
            options: options,
            runnerInstanceId: "review-host:pipeline-parity");
        await client.EnsureCompatibleAsync(CancellationToken.None);
        await client.RegisterAsync(
            "pipeline parity review host",
            "review-executor",
            CancellationToken.None);
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(
                reviewRunnerId,
                "review-host:pipeline-parity",
                120,
                AvailableSlots: 1),
            CancellationToken.None);
        Assert.Equal("claimed", claim.Status);

        var workspace = new RReviewWorkspace(
            options,
            claim.Subject!,
            claim.Lease!,
            _ => { });
        await workspace.PrepareAsync(client, CancellationToken.None);
        var evidence = await workspace.ExecutePlanAsync(CancellationToken.None);
        var report = await client.ReportReviewAsync(
            claim.Attempt!.AttemptId,
            new Contract.ReviewReportRequest(
                claim.Lease!.ExecutorId,
                claim.Lease.InstanceId,
                claim.Lease.LeaseId,
                claim.Lease.Fence,
                "remote-pipeline-review-report",
                evidence.Outcome,
                null,
                "Remote tool and aspect steps passed.",
                evidence.Workspace,
                workspace.EnvironmentEvidence(),
                evidence.Commands,
                evidence.Artifacts,
                evidence.Verdicts,
                claim.Lease.AuthorityEpoch),
            CancellationToken.None);
        Assert.True(string.Equals("Pass", report.Outcome, StringComparison.Ordinal),
            JsonSerializer.Serialize(report));

        var humanFolder = Path.Combine(_watchPath, TaskStates.HumanReview, TaskKey);
        Assert.True(Directory.Exists(humanFolder));

        // Evidence projection (AGT-2762) now runs on a background queue after
        // the settlement response, so the aspect files and pipeline/timeline
        // entries it writes are not guaranteed to exist the instant the report
        // call returns. Wait on the timeline entries specifically: they are
        // the last thing ProjectAsync writes, after the pipeline steps and
        // aspect files, so their presence orders-after everything else below.
        // A transient IOException (e.g. racing this same request's own lane
        // move) sends a projection through one 5s-backoff retry, so the
        // budget here is longer than WaitUntilAsync's default 10s.
        var timelineLog = factory.Services.GetRequiredService<TimelineLog>();
        await WaitUntilAsync(
            () => timelineLog.ReadAll(humanFolder).Any(item =>
                item.Kind == TimelineEventKinds.PostStepFinished
                && item.RunId == created.ReviewAttempt!.AttemptId
                && item.Details?["pipelineStepId"] == PipelineCatalogue.BuildTestGateStepId),
            () => "Evidence projection did not record the tool-gate timeline entry before the wait budget expired.",
            attempts: 400);

        var pipeline = factory.Services.GetRequiredService<PipelineExecutionLog>().Read(humanFolder)!;
        var tool = Assert.Single(pipeline.Steps, step =>
            step.StepId == PipelineCatalogue.BuildTestGateStepId);
        var aspect = Assert.Single(pipeline.Steps, step =>
            step.StepId == "aspect-code-quality");
        Assert.Equal("remote", tool.ExecutionLocation);
        Assert.Equal("remote", aspect.ExecutionLocation);
        Assert.Equal("review-host", aspect.ExecutionHostId);
        Assert.Equal(reviewRunnerId, aspect.ExecutionExecutorId);
        Assert.Equal(created.ReviewAttempt!.AttemptId, aspect.ExecutionAttemptId);
        Assert.Equal(27, aspect.InputTokens);
        Assert.True(File.Exists(Path.Combine(humanFolder, "aspect-code-quality.md")));
        Assert.True(File.Exists(Path.Combine(humanFolder, "aspect-code-quality.json")));

        var timeline = factory.Services.GetRequiredService<TimelineLog>().ReadAll(humanFolder);
        var remoteSteps = timeline.Where(item =>
                item.Kind == TimelineEventKinds.PostStepFinished
                && item.RunId == created.ReviewAttempt.AttemptId)
            .ToArray();
        Assert.Contains(remoteSteps, item =>
            item.Details?["pipelineStepId"] == PipelineCatalogue.BuildTestGateStepId);
        Assert.Contains(remoteSteps, item =>
            item.Details?["stepId"] == "aspect-code-quality");
        Assert.All(remoteSteps, item => Assert.Equal("remote", item.Details?["executionLocation"]));
        Assert.All(remoteSteps, item => Assert.Equal("review-host", item.Details?["hostId"]));

        Assert.True(await workspace.CleanupAsync());
        var cleanup = await client.CleanupReviewAsync(
            claim.Attempt.AttemptId,
            new Contract.ReviewCleanupRequest(
                claim.Lease.ExecutorId,
                claim.Lease.InstanceId,
                claim.Lease.LeaseId,
                claim.Lease.Fence,
                "remote-pipeline-review-cleanup",
                WorkspaceRemoved: true,
                AuthorityEpoch: claim.Lease.AuthorityEpoch),
            CancellationToken.None);
        Assert.Equal("cleaned", cleanup.Status);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Review_daemon_restart_adopts_six_in_flight_workers_without_losing_or_repeating_commands()
    {
        const string reviewRunnerId = "review-runner-restart";
        const int reviewCount = 6;
        var origin = await SeedOriginAsync();
        var resultSha = (await GitAsync(origin, "rev-parse", "refs/heads/main")).StdOut.Trim();
        var release = Path.Combine(_workspace, "release-review-command");

        using var factory = BuildFactory();
        using var httpOne = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(origin)!;
        var reviews = new List<(string TaskKey, string Marker, string AttemptId)>();
        for (var index = 1; index <= reviewCount; index++)
        {
            var taskKey = $"{TaskKey}-{index:D2}";
            var marker = Path.Combine(_workspace, $"review-command-marker-{index:D2}.txt");
            SeedTask(
                TaskStates.AutoReview,
                taskKey,
                $"Adopt review {index} across daemon restart",
                "Run both review commands once.",
                order: index);
            var run = authority.AcquireRun(
                taskKey,
                repositoryId,
                null,
                RunnerId,
                "coding-host",
                120,
                $"restart-review-run-{index:D2}").RunAttempt!;
            var completed = authority.SettleRun(new SettleRunAttemptRequest
            {
                Write = new AttemptWriteReference(
                    run.AttemptId,
                    run.LastFence,
                    run.AuthorityEpoch,
                    $"restart-review-run-complete-{index:D2}"),
                Outcome = "done",
                ResultSha = resultSha,
                Reason = null,
                ResultEnvelope = new Contract.ImmutableResultEnvelope(
                    repositoryId,
                    run.AttemptId,
                    resultSha,
                    resultSha,
                    "refs/heads/main",
                    null,
                    new string('a', 64),
                    RepositoryUrl: origin),
            });
            Assert.True(completed.Accepted);
            var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
                taskKey,
                repositoryId,
                resultSha,
                run.AttemptId,
                "requirements",
                "restart-adoption-policy",
                [],
                $"restart-review-create-{index:D2}",
                RepositoryUrl: origin,
                ResultRef: "refs/heads/main",
                Plan: new Contract.ReviewPlanDto(
                    [
                        AppendLineCommand("completed-before-restart", marker, "first"),
                        AwaitFileThenAppendLineCommand(
                            "in-flight-during-restart", release, marker, "second"),
                    ],
                    ["build-tests"])));
            Assert.True(created.Accepted);
            reviews.Add((taskKey, marker, created.ReviewAttempt!.AttemptId));
        }

        var options = ReviewRunnerOptions(
            reviewRunnerId,
            hostMaxParallelism: reviewCount,
            claimMaxLoadPerCore: double.MaxValue);
        var firstLogs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var firstClient = new RClient(
            httpOne,
            reviewRunnerId,
            usesDurableTaskServer: true,
            options: options,
            runnerInstanceId: "review-host:generation-1");
        using var firstStop = new CancellationTokenSource();
        // Deterministic idle-host telemetry: the real sampler reads
        // /proc/loadavg, which does not exist on Windows (admission would stay
        // closed forever) and reports whatever the host happens to be doing on
        // Linux. This daemon must be admitted, so its host is idle by fiat.
        var firstDaemon = new RReviewDaemon(
            options,
            firstClient,
            firstLogs.Enqueue,
            telemetryProbe: (activeSlots, _) => IdleHostTelemetry(activeSlots));
        var firstRun = firstDaemon.RunAsync(firstStop.Token);

        // Each detached worker is a separate dotnet process. Seeing the first
        // checkpoint from every slot proves that all six reviews are running
        // concurrently and parked inside their second command at shutdown.
        await WaitUntilAsync(
            () => reviews.All(review =>
                TryReadAllLines(review.Marker) is { } lines
                && lines.SequenceEqual(["first"])),
            () => "not all first review commands completed; daemon log:\n"
                  + string.Join("\n", firstLogs),
            attempts: 1200);
        var firstSlots = new RReviewStateStore(options.StateDir).LoadAll();
        Assert.Equal(reviewCount, firstSlots.Count);
        Assert.Equal(reviewCount, firstSlots.Select(slot => slot.ProcessId).Distinct().Count());
        Assert.All(firstSlots, slot =>
        {
            Assert.NotNull(slot.ProcessId);
            Assert.Equal("review-host:generation-1", slot.Claim.Lease!.InstanceId);
            using var process = Process.GetProcessById(slot.ProcessId.Value);
            Assert.False(process.HasExited);
        });
        var originalFences = firstSlots.ToDictionary(
            slot => slot.AttemptId,
            slot => slot.Claim.Lease!.Fence,
            StringComparer.Ordinal);

        firstStop.Cancel();
        await firstRun.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.All(reviews, review => Assert.Contains(firstLogs, line => line.Contains(
            $"attempt={review.AttemptId}",
            StringComparison.Ordinal)
            && line.Contains(
                "detached worker left running for replacement adoption",
                StringComparison.Ordinal)));

        using var httpTwo = factory.CreateClient();
        var replacementOptions = ReviewRunnerOptions(
            reviewRunnerId,
            // Leave one nominal slot so the busy-host admission signal, not
            // the capacity ceiling, proves that no fresh claim can slip in.
            hostMaxParallelism: reviewCount + 1,
            claimMaxLoadPerCore: double.Epsilon);
        var secondLogs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var secondClient = new RClient(
            httpTwo,
            reviewRunnerId,
            usesDurableTaskServer: true,
            options: replacementOptions,
            runnerInstanceId: "review-host:generation-2");
        using var secondStop = new CancellationTokenSource();
        // Deterministic busy-host telemetry: this daemon must adopt the
        // persisted review but keep NEW claims closed by the load gate. One
        // full load per core is at or above the epsilon threshold on any host;
        // the real sampler could report exactly 0.00 on an idle box and never
        // close the gate.
        var secondDaemon = new RReviewDaemon(
            replacementOptions,
            secondClient,
            secondLogs.Enqueue,
            telemetryProbe: (activeSlots, _) => BusyHostTelemetry(activeSlots));
        var secondRun = secondDaemon.RunAsync(secondStop.Token);

        await WaitUntilAsync(
            () => reviews.All(review => secondLogs.Any(line =>
                line.Contains($"attempt={review.AttemptId}", StringComparison.Ordinal)
                && line.Contains("adopting persisted review", StringComparison.Ordinal))),
            () => "replacement daemon did not adopt all persisted reviews; daemon log:\n"
                  + string.Join("\n", secondLogs),
            attempts: 1200);
        await WaitUntilAsync(
            () => reviews.All(review => secondLogs.Any(line =>
                line.Contains($"attempt={review.AttemptId}", StringComparison.Ordinal)
                && line.Contains("review adoption lease verified", StringComparison.Ordinal))),
            () => "replacement daemon did not verify every adopted lease; daemon log:\n"
                  + string.Join("\n", secondLogs),
            attempts: 1200);
        await WaitUntilAsync(
            () => secondLogs.Any(line => line.Contains(
                "review slot admission closed: load/core",
                StringComparison.Ordinal)),
            "load admission did not close while the persisted review continued",
            attempts: 600);
        await File.WriteAllTextAsync(release, "continue");
        // From here every step rides on the detached worker process plus a
        // daemon poll plus server-side moves; each observation gets the same
        // generous budget instead of a knife-edge 10 s.
        await WaitUntilAsync(
            () => reviews.All(review => Directory.Exists(
                Path.Combine(_watchPath, TaskStates.HumanReview, review.TaskKey))),
            () => "not every adopted review reached Human Review; daemon log:\n"
                  + string.Join("\n", secondLogs),
            attempts: 1200);
        // Slot-state hygiene rides on the adopting daemon noticing the worker's
        // exit and removing the workspace (read-only git objects, Windows file
        // handles) before it deletes the state file. Poll gently - a tight
        // LoadAll loop holds the very files the daemon is deleting - and give
        // the slow path a real budget; on timeout the daemon names its reason.
        await WaitUntilAsync(
            () => !new RReviewStateStore(options.StateDir).LoadAll().Any(),
            () => "adopted review state was not cleaned up; replacement daemon log:\n"
                  + string.Join("\n", secondLogs),
            attempts: 240,
            delayMs: 500);

        secondStop.Cancel();
        await secondRun.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.All(reviews, review =>
        {
            Assert.Equal(["first", "second"], File.ReadAllLines(review.Marker));
            Assert.Contains(secondLogs, line =>
                line.Contains($"attempt={review.AttemptId}", StringComparison.Ordinal)
                && line.Contains("review report accepted", StringComparison.Ordinal));
            var terminal = authority.GetReview(review.AttemptId)!;
            Assert.Equal(AttemptLifecycleState.Completed, terminal.State);
            Assert.Equal(ReviewTerminalOutcome.Pass, terminal.Outcome);
            Assert.Equal(originalFences[review.AttemptId], terminal.LastFence);
            Assert.Single(terminal.Reports);
        });
    }

    [Fact]
    public async Task Backend_restart_during_active_review_is_re_adopted_and_report_lands()
    {
        const string reviewRunnerId = "review-runner-server-restart";
        const string reviewInstance = "review-host:server-restart";
        var now = DateTime.UtcNow;
        SeedTask(
            TaskStates.AutoReview,
            TaskKey,
            "Review survives backend restart",
            "Report the review after authority is re-adopted.");
        var generatedResultPath = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey, "status.md");
        var generatedResult = Encoding.UTF8.GetBytes(
            "# Status\n\n- Result: Success\n- Case: feature\n\n## What Was Done\n\n- Result predates backend restart.\n");
        File.WriteAllBytes(generatedResultPath, generatedResult);

        Contract.ReviewClaimResponse claim;
        using (var firstFactory = BuildFactory(authorityNow: () => now))
        using (var firstHttp = firstFactory.CreateClient())
        {
            var authority = firstFactory.Services.GetRequiredService<AttemptAuthorityService>();
            var run = authority.AcquireRun(
                TaskKey,
                "PROJ-RESTART",
                null,
                RunnerId,
                "coding-host",
                30,
                "review-restart-source").RunAttempt!;
            Assert.True(authority.SettleRun(new SettleRunAttemptRequest
            {
                Write = new AttemptWriteReference(
                    run.AttemptId,
                    run.LastFence,
                    run.AuthorityEpoch,
                    "review-restart-source-complete"),
                Outcome = "done",
                ResultSha = "589c462f589c462f589c462f589c462f589c462f",
                ResultEnvelope = new Contract.ImmutableResultEnvelope(
                    "PROJ-RESTART",
                    run.AttemptId,
                    "4136f00d4136f00d4136f00d4136f00d4136f00d",
                    "589c462f589c462f589c462f589c462f589c462f",
                    "refs/heads/restart-review-result",
                    null,
                    "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
            }).Accepted);
            Assert.True(authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
                TaskKey,
                "PROJ-RESTART",
                "589c462f589c462f589c462f589c462f589c462f",
                run.AttemptId,
                "requirements",
                "policy",
                [],
                "review-restart-create")).Accepted);

            await RegisterReviewExecutorAsync(firstHttp, reviewRunnerId, reviewInstance);
            var claimed = await firstHttp.PostAsJsonAsync(
                $"/api/v1/runners/{reviewRunnerId}/review-claims",
                new Contract.ReviewClaimRequest(
                    reviewRunnerId,
                    reviewInstance,
                    30,
                    AvailableSlots: 1));
            claimed.EnsureSuccessStatusCode();
            claim = (await claimed.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
            Assert.Equal("claimed", claim.Status);
        }

        now = now.AddMinutes(2);
        using var restartedFactory = BuildFactory(authorityNow: () => now);
        using var restartedHttp = restartedFactory.CreateClient();
        restartedHttp.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var registration = await restartedHttp.PutAsJsonAsync(
            $"/api/v1/runners/{reviewRunnerId}",
            new Contract.RegisterRunnerRequest(
                reviewRunnerId,
                "review-host",
                reviewInstance,
                "1.0.0",
                Contract.TaskServerProtocol.Current,
                [
                    Contract.ReviewCapabilities.ReviewExecutor,
                    Contract.ReviewCapabilities.BaselineComparison,
                    Contract.ReviewCapabilities.DependencyPreparation,
                    Contract.ReviewCapabilities.GitMaterialization,
                    Contract.ReviewCapabilities.SemanticReview,
                ],
                ActiveAttempts:
                [
                    new Contract.RunnerActiveAttempt(
                        Contract.RunnerAttemptKinds.Review,
                        claim.Attempt!.AttemptId,
                        claim.Attempt.TaskId,
                        claim.Lease!.LeaseId,
                        claim.Lease.Fence,
                        claim.Lease.AuthorityEpoch,
                        claim.Lease.InstanceId),
                ],
                AttemptLeaseTtlSeconds: 900));
        registration.EnsureSuccessStatusCode();
        var registered = await registration.Content.ReadFromJsonAsync<Contract.RunnerDto>();
        Assert.Equal("adopted", Assert.Single(registered!.AttemptAdoptions!).Status);
        Assert.Equal(generatedResult, File.ReadAllBytes(generatedResultPath));
        var reviewHosts = await restartedHttp.GetFromJsonAsync<
            IReadOnlyList<Contract.RunnerCapabilitySnapshotDto>>(
            "/api/v1/management/remote-hosts");
        Assert.Equal(1, Assert.Single(reviewHosts!, host =>
            host.RunnerId == reviewRunnerId).Telemetry!.ActiveSlots);

        var boardStatus = await restartedHttp.GetFromJsonAsync<AutoReviewStatusView>(
            "/api/auto-review/status");
        Assert.Contains(boardStatus!.ActiveJobs, activity =>
            activity.Project == ProjectName && activity.JobId == TaskKey);

        var report = await restartedHttp.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{claim.Attempt.AttemptId}/report",
            InfrastructureReport(
                claim,
                reviewRunnerId,
                reviewInstance,
                "review-report-after-server-restart"));
        report.EnsureSuccessStatusCode();
        var terminal = restartedFactory.Services
            .GetRequiredService<AttemptAuthorityService>()
            .GetReview(claim.Attempt.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Failed, terminal.State);
        Assert.Single(terminal.Reports);
    }

    [Fact]
    public async Task Backend_restart_during_coding_run_is_re_adopted_and_completion_lands()
    {
        const string codingInstance = "coding-host:server-restart";
        var now = DateTime.UtcNow;
        SeedTask(
            TaskStates.Progress,
            TaskKey,
            "Coding survives backend restart",
            "Complete after authority is re-adopted.",
            publicKey: TaskKey);

        RunAttemptDto run;
        using (var firstFactory = BuildFactory(authorityNow: () => now))
        {
            _ = firstFactory.CreateClient();
            run = firstFactory.Services.GetRequiredService<AttemptAuthorityService>().AcquireRun(
                TaskKey,
                "PROJ-RESTART",
                null,
                RunnerId,
                "coding-host",
                30,
                "coding-restart-claim",
                clientId: RunnerId,
                leaseInstanceId: codingInstance).RunAttempt!;
        }

        now = now.AddMinutes(2);
        using var restartedFactory = BuildFactory(authorityNow: () => now);
        using var restartedHttp = restartedFactory.CreateClient();
        restartedHttp.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var registration = await restartedHttp.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            new Contract.RegisterRunnerRequest(
                ProjectName,
                "coding-host",
                codingInstance,
                "1.0.0",
                Contract.TaskServerProtocol.Current,
                [Contract.ReviewCapabilities.CodingExecutor],
                ActiveAttempts:
                [
                    new Contract.RunnerActiveAttempt(
                        Contract.RunnerAttemptKinds.Coding,
                        run.AttemptId,
                        run.TaskKey,
                        run.Lease!.LeaseId,
                        run.LastFence,
                        run.AuthorityEpoch,
                        codingInstance),
                ],
                AttemptLeaseTtlSeconds: 120));
        registration.EnsureSuccessStatusCode();
        var registered = await registration.Content.ReadFromJsonAsync<Contract.RunnerDto>();
        Assert.Equal("adopted", Assert.Single(registered!.AttemptAdoptions!).Status);
        var codingHosts = await restartedHttp.GetFromJsonAsync<
            IReadOnlyList<Contract.RunnerCapabilitySnapshotDto>>(
            "/api/v1/management/remote-hosts");
        Assert.Equal(1, Assert.Single(codingHosts!, host =>
            host.RunnerId == RunnerId).Telemetry!.ActiveSlots);
        // AGT-3094: resolve from the scanned card, whose TaskKey is the
        // composite scanner key; the badge must still find the claim's lease.
        var scannedTask = restartedFactory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(TaskKey, _watchPath)!;
        var runnerBadge = restartedFactory.Services
            .GetRequiredService<TaskRunnerService>()
            .ResolveRunnerBadge(scannedTask);
        Assert.Equal(run.AttemptId, runnerBadge!.AttemptId);
        Assert.Equal(RunnerId, runnerBadge.RunnerId);

        var completion = await restartedHttp.PostAsJsonAsync(
            "/api/runner/completion",
            new RemoteRunCompletionRequest(
                TaskKey,
                run.Lease.LeaseId,
                run.LastFence,
                RunnerId,
                "Blocked",
                Reason: "controlled server-restart integration test",
                GateItems:
                [
                    "worktree-blocked: controlled restart test retains the fenced worker authority.",
                ],
                AttemptId: run.AttemptId,
                AuthorityEpoch: run.AuthorityEpoch,
                IdempotencyKey: "coding-completion-after-server-restart"));
        completion.EnsureSuccessStatusCode();
        var terminal = restartedFactory.Services
            .GetRequiredService<AttemptAuthorityService>()
            .GetRun(run.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Failed, terminal.State);
        Assert.Equal("blocked", terminal.TerminalOutcome);
    }

    [Fact]
    public async Task Review_daemon_restart_during_preparation_completes_the_same_attempt_without_charging_the_card()
    {
        // AGT-3647: the 9 November variant "no persisted review process
        // identity". The old daemon stopped before it launched a worker; the
        // replacement prepares again under the same lease and the review passes.
        const string reviewRunnerId = "review-runner-cut-preparation";
        var origin = await SeedOriginAsync();
        var resultSha = (await GitAsync(origin, "rev-parse", "refs/heads/main")).StdOut.Trim();
        var marker = Path.Combine(_workspace, "cut-preparation-marker.txt");
        SeedTask(
            TaskStates.AutoReview,
            TaskKey,
            "Relaunch a cut review preparation",
            "A restart never ends the review.");

        using var factory = BuildFactory();
        using var firstHttp = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var created = SeedSettledReview(authority, origin, resultSha, "cut-preparation",
            [AppendLineCommand("only-command", marker, "ran")]);

        var options = ReviewRunnerOptions(reviewRunnerId, claimMaxLoadPerCore: double.MaxValue);
        using (var firstClient = new RClient(
                   firstHttp,
                   reviewRunnerId,
                   usesDurableTaskServer: true,
                   options: options,
                   runnerInstanceId: "review-host:cut-generation"))
        {
            await firstClient.RegisterAsync(reviewRunnerId, "review-executor", CancellationToken.None);
            var claim = await firstClient.ClaimReviewAsync(
                new Contract.ReviewClaimRequest(reviewRunnerId, "review-host:cut-generation", 120),
                CancellationToken.None);
            Assert.Equal("claimed", claim.Status);
            var repositoryPath = Path.Combine(
                options.ReviewWorkDir, claim.Lease!.ResourceNamespace, "repository");
            // Half a preparation: the attempt root exists, no worker was started.
            Directory.CreateDirectory(repositoryPath);
            new RReviewStateStore(options.StateDir).Create(claim, repositoryPath);
        }

        using var replacementHttp = factory.CreateClient();
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var replacementClient = new RClient(
            replacementHttp,
            reviewRunnerId,
            usesDurableTaskServer: true,
            options: options,
            runnerInstanceId: "review-host:replacement-generation");
        using var stop = new CancellationTokenSource();
        var replacement = new RReviewDaemon(options, replacementClient, logs.Enqueue,
                telemetryProbe: (activeSlots, _) => IdleHostTelemetry(activeSlots))
            .RunAsync(stop.Token);

        await WaitUntilAsync(
            () => authority.GetReview(created.AttemptId)?.Outcome is not null,
            () => "relaunched review did not settle; daemon log:\n" + string.Join("\n", logs),
            attempts: 1200);
        stop.Cancel();
        await replacement.WaitAsync(TimeSpan.FromSeconds(30));

        var terminal = authority.GetReview(created.AttemptId)!;
        Assert.Equal(ReviewTerminalOutcome.Pass, terminal.Outcome);
        Assert.NotEqual("ExecutorRestarted", terminal.FailureClassification);
        Assert.Single(terminal.Reports);
        Assert.Equal(["ran"], File.ReadAllLines(marker));
        Assert.Contains(logs, line => line.Contains("relaunching within the same attempt", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("prepareAgain=True", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("settling visible restart loss", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Review_worker_killed_by_a_restart_resumes_the_same_attempt_without_repeating_commands()
    {
        // AGT-3647: the 9 November variant "Process with an Id of ... is not
        // running". A container recreate or a forced restart killed the worker
        // after one of two commands; the replacement daemon relaunches it and
        // the worker resumes from its checkpoint.
        const string reviewRunnerId = "review-runner-killed-worker";
        var origin = await SeedOriginAsync();
        var resultSha = (await GitAsync(origin, "rev-parse", "refs/heads/main")).StdOut.Trim();
        var marker = Path.Combine(_workspace, "killed-worker-marker.txt");
        var release = Path.Combine(_workspace, "killed-worker-release");
        SeedTask(
            TaskStates.AutoReview,
            TaskKey,
            "Resume a killed review worker",
            "A restart never ends the review.");

        using var factory = BuildFactory();
        using var firstHttp = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var created = SeedSettledReview(authority, origin, resultSha, "killed-worker",
            [
                AppendLineCommand("completed-before-kill", marker, "first"),
                AwaitFileThenAppendLineCommand("in-flight-during-kill", release, marker, "second"),
            ]);

        var options = ReviewRunnerOptions(reviewRunnerId, claimMaxLoadPerCore: double.MaxValue);
        var firstLogs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var firstClient = new RClient(
            firstHttp,
            reviewRunnerId,
            usesDurableTaskServer: true,
            options: options,
            runnerInstanceId: "review-host:killed-generation");
        await firstClient.RegisterAsync(reviewRunnerId, "review-executor", CancellationToken.None);
        var claim = await firstClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, "review-host:killed-generation", 120),
            CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        using var firstStop = new CancellationTokenSource();
        // The first generation runs the claimed attempt the way its daemon does.
        var first = new Runner::AgentRunner.RemoteReviewExecutor(
                options, firstClient, new RReviewStateStore(options.StateDir), firstLogs.Enqueue)
            .RunClaimedAsync(claim, firstStop.Token);
        await WaitUntilAsync(
            () => TryReadAllLines(marker) is { } lines && lines.SequenceEqual(["first"]),
            () => "first review command did not complete; daemon log:\n" + string.Join("\n", firstLogs),
            attempts: 1200);
        var slot = Assert.Single(new RReviewStateStore(options.StateDir).LoadAll());
        var fence = slot.Claim.Lease!.Fence;
        firstStop.Cancel();
        await first.WaitAsync(TimeSpan.FromSeconds(30));
        using (var worker = Process.GetProcessById(slot.ProcessId!.Value))
        {
            worker.Kill(entireProcessTree: true);
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }

        using var replacementHttp = factory.CreateClient();
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var replacementClient = new RClient(
            replacementHttp,
            reviewRunnerId,
            usesDurableTaskServer: true,
            options: options,
            runnerInstanceId: "review-host:replacement-generation");
        using var stop = new CancellationTokenSource();
        var replacement = new RReviewDaemon(options, replacementClient, logs.Enqueue,
                telemetryProbe: (activeSlots, _) => IdleHostTelemetry(activeSlots))
            .RunAsync(stop.Token);
        await WaitUntilAsync(
            () => logs.Any(line => line.Contains("review worker relaunch", StringComparison.Ordinal)),
            () => "replacement daemon did not relaunch the worker; daemon log:\n" + string.Join("\n", logs),
            attempts: 1200);
        await File.WriteAllTextAsync(release, "continue");
        await WaitUntilAsync(
            () => authority.GetReview(created.AttemptId)?.Outcome is not null,
            () => "resumed review did not settle; daemon log:\n" + string.Join("\n", logs),
            attempts: 1200);
        stop.Cancel();
        await replacement.WaitAsync(TimeSpan.FromSeconds(30));

        var terminal = authority.GetReview(created.AttemptId)!;
        Assert.Equal(ReviewTerminalOutcome.Pass, terminal.Outcome);
        Assert.Equal(fence, terminal.LastFence);
        Assert.Single(terminal.Reports);
        Assert.Equal(["first", "second"], File.ReadAllLines(marker));
        Assert.Contains(logs, line => line.Contains("resumeCompleted=1", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("settling visible restart loss", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Draining_review_executor_claims_nothing_new_and_reports_drained_when_its_review_ends()
    {
        // AGT-3647: deploy drain. A drained executor keeps its running review,
        // gets no new one, and reports drained once the running review ends.
        const string reviewRunnerId = "review-runner-draining";
        var origin = await SeedOriginAsync();
        var resultSha = (await GitAsync(origin, "rev-parse", "refs/heads/main")).StdOut.Trim();
        SeedTask(TaskStates.AutoReview, TaskKey, "Drain the review host", "Finish, then stop claiming.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var management = factory.CreateClient();
        management.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var marker = Path.Combine(_workspace, "draining-marker.txt");
        var running = SeedSettledReview(authority, origin, resultSha, "draining-first",
            [AppendLineCommand("only-command", marker, "ran")]);
        // The drain is set on the runner's client identity, as on a real host.
        var identity = factory.Services.GetRequiredService<AgentStudio.Clients.ClientIdentityStore>()
            .Register(new RegisterClientRequest { DisplayName = reviewRunnerId, Kind = "service" });
        Assert.Equal(reviewRunnerId, identity.Id);
        var options = ReviewRunnerOptions(reviewRunnerId);
        using var client = new RClient(http, reviewRunnerId, usesDurableTaskServer: true,
            options: options, runnerInstanceId: "review-host:draining");
        await client.RegisterAsync(reviewRunnerId, "review-executor", CancellationToken.None);
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, "review-host:draining", 120), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        Assert.Equal(running.AttemptId, claim.Attempt!.AttemptId);

        (await management.PostAsync($"/api/clients/{reviewRunnerId}/drain", null)).EnsureSuccessStatusCode();
        var draining = (await management.GetFromJsonAsync<AgentStudio.Clients.ClientDrainStatus>(
            $"/api/clients/{reviewRunnerId}/drain-status", ApiJson))!;
        Assert.True(draining.Draining);
        Assert.False(draining.Drained);
        var work = Assert.Single(draining.Running);
        Assert.Equal("review", work.Kind);
        Assert.Equal(running.AttemptId, work.AttemptId);
        // AGT-3852: the host switch is refused before the quiet point.
        Assert.Equal(System.Net.HttpStatusCode.Conflict,
            (await management.PostAsync($"/api/clients/{reviewRunnerId}/deploy-switch", null)).StatusCode);
        Assert.Null(draining.SwitchStartedAt);

        // A second queued review stays unclaimed while the executor drains.
        const string secondTask = TaskKey + "-QUEUED";
        SeedTask(TaskStates.AutoReview, secondTask, "Queued behind the drain", "Wait for resume.", order: 2);
        SeedSettledReview(authority, origin, resultSha, "draining-second",
            [AppendLineCommand("only-command", marker, "second")], secondTask);
        var refused = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, "review-host:draining", 120), CancellationToken.None);
        Assert.NotEqual("claimed", refused.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.ExecutorDraining, refused.Reason);

        var settled = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(running.AttemptId, claim.Lease!.Fence, claim.Lease.AuthorityEpoch,
                "draining-first-settle"),
            resultSha, ReviewTerminalOutcome.InfrastructureFailure, "ReviewWorkerFailed", "test settles the review"));
        Assert.Equal(AttemptWriteStatus.Accepted, settled.Status);
        var drained = (await management.GetFromJsonAsync<AgentStudio.Clients.ClientDrainStatus>(
            $"/api/clients/{reviewRunnerId}/drain-status", ApiJson))!;
        Assert.True(drained.Drained);
        Assert.Empty(drained.Running);

        // AGT-3852: the recorded switch start is what a reload or a second
        // operator reads back; a repeated start keeps the first time.
        var switchStart = await management.PostAsync($"/api/clients/{reviewRunnerId}/deploy-switch", null);
        switchStart.EnsureSuccessStatusCode();
        var started = (await switchStart.Content.ReadFromJsonAsync<AgentStudio.Clients.ClientDrainStatus>(ApiJson))!;
        Assert.NotNull(started.SwitchStartedAt);
        (await management.PostAsync($"/api/clients/{reviewRunnerId}/deploy-switch", null)).EnsureSuccessStatusCode();
        var reloaded = (await management.GetFromJsonAsync<AgentStudio.Clients.ClientDrainStatus>(
            $"/api/clients/{reviewRunnerId}/drain-status", ApiJson))!;
        Assert.Equal(started.SwitchStartedAt, reloaded.SwitchStartedAt);
        Assert.Equal(drained.DrainRequestedAt, reloaded.DrainRequestedAt);

        // AGT-3930: a cancel from a session that loaded before the switch is
        // refused with the current status; the drain and switch start stay.
        var cancel = await management.PostAsync($"/api/clients/{reviewRunnerId}/deploy-cancel", null);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, cancel.StatusCode);
        var refusal = (await cancel.Content.ReadFromJsonAsync<CancelRefusal>(ApiJson))!;
        Assert.Equal("client-switch-started", refusal.Error);
        Assert.Equal(started.SwitchStartedAt, refusal.Status.SwitchStartedAt);
        Assert.True(refusal.Status.Draining);
        var kept = (await management.GetFromJsonAsync<AgentStudio.Clients.ClientDrainStatus>(
            $"/api/clients/{reviewRunnerId}/drain-status", ApiJson))!;
        Assert.Equal(started.SwitchStartedAt, kept.SwitchStartedAt);
        Assert.Equal(drained.DrainRequestedAt, kept.DrainRequestedAt);

        (await management.PostAsync($"/api/clients/{reviewRunnerId}/resume", null)).EnsureSuccessStatusCode();
        var resumed = (await management.GetFromJsonAsync<AgentStudio.Clients.ClientDrainStatus>(
            $"/api/clients/{reviewRunnerId}/drain-status", ApiJson))!;
        Assert.False(resumed.Draining);
        Assert.Null(resumed.SwitchStartedAt);
    }

    private sealed record CancelRefusal(string Error, AgentStudio.Clients.ClientDrainStatus Status);

    /// <summary>A coding run settled with a result and one review attempt over it.</summary>
    private static ReviewAttemptDto SeedSettledReview(
        AttemptAuthorityService authority,
        string origin,
        string resultSha,
        string key,
        IReadOnlyList<Contract.ReviewCommandDto> commands,
        string taskKey = TaskKey)
    {
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(origin)!;
        var run = authority.AcquireRun(
            taskKey, repositoryId, null, RunnerId, "coding-host", 120, $"{key}-run").RunAttempt!;
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId, run.LastFence, run.AuthorityEpoch, $"{key}-run-complete"),
            Outcome = "done",
            ResultSha = resultSha,
            Reason = null,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(
                repositoryId, run.AttemptId, resultSha, resultSha, "refs/heads/main", null,
                new string('b', 64), RepositoryUrl: origin),
        });
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey,
            repositoryId,
            resultSha,
            run.AttemptId,
            "requirements",
            $"{key}-policy",
            [],
            $"{key}-create",
            RepositoryUrl: origin,
            ResultRef: "refs/heads/main",
            Plan: new Contract.ReviewPlanDto([.. commands], ["build-tests"])));
        Assert.True(created.Accepted);
        return created.ReviewAttempt!;
    }

    [Fact]
    public async Task Review_daemon_restart_reports_non_adoptable_process_once_the_relaunch_budget_is_spent()
    {
        const string reviewRunnerId = "review-runner-lost-process";
        var origin = await SeedOriginAsync();
        var resultSha = (await GitAsync(origin, "rev-parse", "refs/heads/main")).StdOut.Trim();
        SeedTask(
            TaskStates.AutoReview,
            TaskKey,
            "Report non-adoptable review",
            "Keep restart loss visible.");

        using var factory = BuildFactory();
        using var firstHttp = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(origin)!;
        var run = authority.AcquireRun(
            TaskKey,
            repositoryId,
            null,
            RunnerId,
            "coding-host",
            120,
            "lost-review-run").RunAttempt!;
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId,
                run.LastFence,
                run.AuthorityEpoch,
                "lost-review-run-complete"),
            Outcome = "done",
            ResultSha = resultSha,
            Reason = null,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(
                repositoryId,
                run.AttemptId,
                resultSha,
                resultSha,
                "refs/heads/main",
                null,
                new string('b', 64),
                RepositoryUrl: origin),
        });
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            TaskKey,
            repositoryId,
            resultSha,
            run.AttemptId,
            "requirements",
            "lost-process-policy",
            [],
            "lost-review-create",
            RepositoryUrl: origin,
            ResultRef: "refs/heads/main",
            Plan: new Contract.ReviewPlanDto([], [])));
        Assert.True(created.Accepted);

        var options = ReviewRunnerOptions(reviewRunnerId);
        using (var firstClient = new RClient(
                   firstHttp,
                   reviewRunnerId,
                   usesDurableTaskServer: true,
                   options: options,
                   runnerInstanceId: "review-host:lost-generation"))
        {
            await firstClient.RegisterAsync(reviewRunnerId, "review-executor", CancellationToken.None);
            var claim = await firstClient.ClaimReviewAsync(
                new Contract.ReviewClaimRequest(
                    reviewRunnerId,
                    "review-host:lost-generation",
                    120),
                CancellationToken.None);
            Assert.Equal("claimed", claim.Status);
            var repositoryPath = Path.Combine(
                options.ReviewWorkDir,
                claim.Lease!.ResourceNamespace,
                "repository");
            // AGT-3647: a worker that already died twice is settled as lost.
            var store = new RReviewStateStore(options.StateDir);
            store.Save(store.Create(claim, repositoryPath) with
            {
                WorkerRelaunches = Runner::AgentRunner.DurableReviewProcess.MaximumWorkerRelaunches,
            });
        }

        using var replacementHttp = factory.CreateClient();
        var replacementLogs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var replacementClient = new RClient(
            replacementHttp,
            reviewRunnerId,
            usesDurableTaskServer: true,
            options: options,
            runnerInstanceId: "review-host:replacement-generation");
        using var replacementStop = new CancellationTokenSource();
        var replacementRun = new RReviewDaemon(
                options,
                replacementClient,
                replacementLogs.Enqueue)
            .RunAsync(replacementStop.Token);

        await WaitUntilAsync(
            () => authority.GetReview(created.ReviewAttempt!.AttemptId)?.Outcome
                  == ReviewTerminalOutcome.InfrastructureFailure,
            "non-adoptable review did not produce an infrastructure terminal");
        replacementStop.Cancel();
        await replacementRun.WaitAsync(TimeSpan.FromSeconds(10));

        var terminal = authority.GetReview(created.ReviewAttempt!.AttemptId)!;
        Assert.Equal("ExecutorRestarted", terminal.FailureClassification);
        Assert.Contains("Lost work extent: 0 of 0 review commands completed", terminal.TerminalReason);
        Assert.Contains("no persisted review process identity", terminal.TerminalReason);
        Assert.Contains(replacementLogs, line => line.Contains(
            "settling visible restart loss",
            StringComparison.Ordinal));
        var reportPath = Path.Combine(
            _watchPath,
            TaskStates.AutoReview,
            TaskKey,
            $"remote-review-grade-{created.ReviewAttempt.AttemptId}.md");
        // Evidence projection (AGT-2762) runs on a background queue after the
        // settlement checked above, so the grade file is not guaranteed to
        // exist the instant the daemon's run task completes. A transient
        // IOException sends it through one 5s-backoff retry, so the budget
        // here is longer than WaitUntilAsync's default 10s.
        await WaitUntilAsync(
            () => File.Exists(reportPath),
            "evidence projection did not write the grade file before the wait budget expired",
            attempts: 400);
        Assert.Contains("ExecutorRestarted", File.ReadAllText(reportPath), StringComparison.Ordinal);
        Assert.Contains("Lost work extent", File.ReadAllText(reportPath), StringComparison.Ordinal);
    }

    private ROptions ReviewRunnerOptions(
        string runnerId,
        int hostMaxParallelism = 1,
        double claimMaxLoadPerCore = 1.5,
        string? codexCliBin = null) => new()
    {
        ServerUrl = "http://in-process",
        RunnerId = runnerId,
        RunnerName = runnerId,
        Hostname = "review-host",
        BackendName = "remote-review",
        Role = "review",
        WorkDir = Path.Combine(_workspace, "coding-work-not-used"),
        ReviewWorkDir = Path.Combine(_workspace, "review-work"),
        StateDir = Path.Combine(_workspace, "review-state"),
        BaseBranch = "main",
        ClaudeCliBin = "unused",
        CodexCliBin = codexCliBin ?? "codex",
        TtlSeconds = 120,
        HeartbeatSeconds = 1,
        RunTimeoutSeconds = 30,
        HostMaxParallelism = hostMaxParallelism,
        PollSeconds = 1,
        ClaimMaxLoadPerCore = claimMaxLoadPerCore,
    };

    /// <summary>
    /// Reads all lines, or null while another process still holds the file
    /// (the marker writer's own handle, for the instant of the append).
    /// </summary>
    private static string[]? TryReadAllLines(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return File.ReadAllLines(path);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static Task WaitUntilAsync(
        Func<bool> condition,
        string failure,
        int attempts = 200)
        => WaitUntilAsync(condition, () => failure, attempts);

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        Func<string> failure,
        int attempts = 200,
        int delayMs = 50)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (condition()) return;
            await Task.Delay(delayMs);
        }
        Assert.Fail(failure());
    }

    [Theory]
    [InlineData(TaskStates.Completed)]
    [InlineData(TaskStates.Archive)]
    public async Task Monolith_v1_review_report_after_operator_acceptance_keeps_terminal_lane_and_records_evidence(
        string terminalState)
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        const string repositoryUrl = "https://example.invalid/agent-studio.git";
        const string reviewRunnerId = "review-runner-post-acceptance";
        const string reviewInstance = "review-host:5252";
        SeedTask(TaskStates.AutoReview, TaskKey, "Accepted before review report", "Keep acceptance terminal.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(repositoryUrl)!;
        var run = authority.AcquireRun(
            TaskKey,
            repositoryId,
            null,
            "coding-runner",
            "coding-host",
            120,
            "post-acceptance-run").RunAttempt!;
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId,
                run.LastFence,
                run.AuthorityEpoch,
                "post-acceptance-run-complete"),
            Outcome = "done",
            ResultSha = resultSha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(
                repositoryId,
                run.AttemptId,
                resultSha,
                resultSha,
                "refs/heads/agent-studio/results/post-acceptance",
                null,
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                RepositoryUrl: repositoryUrl),
        });
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            TaskKey,
            repositoryId,
            resultSha,
            run.AttemptId,
            "requirements",
            "policy",
            [],
            "post-acceptance-review",
            RepositoryUrl: repositoryUrl,
            ResultRef: resultSha,
            Plan: new Contract.ReviewPlanDto([], [])));
        Assert.Equal(AttemptWriteStatus.Accepted, created.Status);

        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{reviewRunnerId}",
            new Contract.RegisterRunnerRequest(
                reviewRunnerId,
                "review-host",
                reviewInstance,
                "1.0.0",
                Contract.TaskServerProtocol.Current,
                [
                    Contract.ReviewCapabilities.ReviewExecutor,
                    Contract.ReviewCapabilities.BaselineComparison,
                    Contract.ReviewCapabilities.DependencyPreparation,
                    Contract.ReviewCapabilities.GitMaterialization,
                    Contract.ReviewCapabilities.SemanticReview,
                ]));
        registration.EnsureSuccessStatusCode();

        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);
        var claim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);
        Assert.Equal("claimed", claim.Status);

        var moved = factory.Services.GetRequiredService<TaskStateMachine>().MoveJob(
            TaskKey,
            terminalState,
            _watchPath,
            TimelineActors.Human("operator"));
        Assert.Equal(MoveJobStatus.Success, moved.Status);

        var reportRequest = PassingV1ReviewReport(claim, "post-acceptance-report");
        var report = await reviewClient.ReportReviewAsync(
            claim.Attempt!.AttemptId,
            reportRequest,
            CancellationToken.None);
        var replay = await reviewClient.ReportReviewAsync(
            claim.Attempt.AttemptId,
            reportRequest,
            CancellationToken.None);

        var completedFolder = Path.Combine(_watchPath, terminalState, TaskKey);
        var evidenceFile = Path.Combine(
            completedFolder,
            $"remote-review-grade-{claim.Attempt.AttemptId}.md");
        Assert.Equal(terminalState, report.TaskState);
        // The replay answers the fast idempotent-duplicate path (AGT-2762): it
        // matches the original settlement in every field except
        // EvidenceProjection, which the original leaves queued and the replay
        // reports as an unrepeated duplicate.
        Assert.Equal(Contract.ReviewEvidenceProjectionStatus.Queued, report.EvidenceProjection);
        Assert.Equal(
            report with { EvidenceProjection = Contract.ReviewEvidenceProjectionStatus.Duplicate },
            replay);
        Assert.False(report.RetryScheduled);
        Assert.True(Directory.Exists(completedFolder));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, TaskKey)));
        // Evidence projection (AGT-2762) now runs on a background queue after
        // the settlement response, so the grade file is not guaranteed to
        // exist the instant the report call returns. A transient IOException
        // sends it through one 5s-backoff retry, so the budget here is longer
        // than WaitUntilAsync's default 10s.
        await WaitUntilAsync(
            () => File.Exists(evidenceFile),
            "evidence projection did not write the grade file before the wait budget expired",
            attempts: 400);
        Assert.Contains("Remote Review Grade", File.ReadAllText(evidenceFile), StringComparison.Ordinal);

        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance).ReadAll(completedFolder);
        var recorded = Assert.Single(
            timeline,
            item => item.Kind == TimelineEventKinds.PostAcceptanceReviewReportRecorded);
        Assert.Equal("post-acceptance review report recorded", recorded.Summary);
        Assert.Equal(Path.GetFileName(evidenceFile), recorded.PayloadRef);
        Assert.DoesNotContain(
            timeline,
            item => item.Kind == TimelineEventKinds.LaneChanged
                    && item.Details?.GetValueOrDefault("to") == TaskStates.HumanReview);
    }

    private static Contract.ReviewReportRequest PassingV1ReviewReport(
        Contract.ReviewClaimResponse claim,
        string idempotencyKey)
    {
        var lease = claim.Lease!;
        var subject = claim.Subject!;
        return new Contract.ReviewReportRequest(
            lease.ExecutorId,
            lease.InstanceId,
            lease.LeaseId,
            lease.Fence,
            idempotencyKey,
            "Pass",
            null,
            "Remote review passed after operator acceptance.",
            new Contract.ReviewWorkspaceProofDto(
                subject.RepositoryId,
                subject.ExpectedResultSha,
                subject.ExpectedResultSha,
                "0123456789abcdef0123456789abcdef01234567",
                false,
                false,
                new string('c', 64),
                lease.ResourceNamespace),
            new Contract.ReviewEnvironmentDto(
                lease.HostId,
                lease.ExecutorId,
                lease.InstanceId,
                "linux",
                "x64",
                "10.0",
                new Dictionary<string, string>(),
                new Dictionary<string, string>()),
            [],
            [],
            [new Contract.ReviewVerdictDto("build-tests", "pass", "Verified", "Build and tests passed.")],
            lease.AuthorityEpoch);
    }

    /// <summary>
    /// task.json is written without a naming policy, so persisted commit entries
    /// keep their CLR casing while the HTTP projection is camelCase. Reading the
    /// card directly has to tolerate both.
    /// </summary>
    private static string? CommitField(JsonElement commit, string name, string cardJson)
    {
        foreach (var property in commit.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value.GetString();
        }
        Assert.Fail($"Persisted commit has no '{name}' field: {cardJson}");
        return null;
    }

    private static async Task<LocalGitResult> GitAsync(
        string cwd, params string[] args)
        => await GitAsync(cwd, args, allowFailure: false);

    private static async Task<LocalGitResult> GitAsync(
        string cwd, string[] args, bool allowFailure)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (!allowFailure && process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
        return new LocalGitResult(process.ExitCode, stdout, stderr);
    }

    [Fact]
    public async Task Review_claim_waits_for_publication_and_replans_the_same_pending_attempt()
    {
        const string reviewer = "published-plan-reviewer";
        const string instance = "published-plan-reviewer:4243";
        var origin = await SeedOriginAsync();
        var checkout = Path.Combine(_workspace, "developer-checkout");
        await GitAsync(_workspace, "clone", origin, checkout);
        await GitAsync(checkout, "switch", "-c", "develop");
        var published = (await GitAsync(checkout, "rev-parse", "HEAD")).StdOut.Trim();
        SeedTask(TaskStates.AutoReview, TaskKey, "Review waits for its plan", "Build and verify.");

        var clock = new FakeTimeProvider();
        using var factory = BuildFactory(repositoryPath: checkout, authorityNow: () => clock.GetUtcNow().UtcDateTime);
        using var http = factory.CreateClient();
        var services = factory.Services;
        var task = services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var plan = services.GetRequiredService<RemoteReviewPlanBuilder>()
            .Build(task, checkout, null, "refs/heads/develop");
        Assert.Null(plan.PlanCommitSha);
        Assert.Contains("origin/develop", plan.PublishedPlanWaitReason);
        var pending = SeedReviewAttempt(services, includeResultEnvelope: true, plan: plan);
        var authority = services.GetRequiredService<AttemptAuthorityService>();
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var request = new Contract.ReviewClaimRequest(reviewer, instance, 120);

        var empty = await client.ClaimReviewAsync(request, CancellationToken.None);
        Assert.Equal("empty", empty.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.PublishedPlanUnavailable, empty.Reason);
        var waiting = authority.GetReview(pending.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Pending, waiting.State);
        Assert.Equal(pending.LastFence, waiting.LastFence);
        Assert.Null(waiting.Outcome);

        await GitAsync(checkout, "push", "origin", "develop");
        var claimed = await client.ClaimReviewAsync(request, CancellationToken.None);
        Assert.Equal("claimed", claimed.Status);
        Assert.Equal(pending.AttemptId, claimed.Attempt!.AttemptId);
        Assert.Equal(published, claimed.Subject!.Plan.PlanCommitSha);
        Assert.Null(claimed.Subject.Plan.PublishedPlanWaitReason);
    }

    [Fact]
    public async Task Review_claim_replans_a_stored_plan_commit_that_origin_cannot_reach()
    {
        const string reviewer = "unpublished-plan-reviewer";
        const string instance = "unpublished-plan-reviewer:4243";
        var origin = await SeedOriginAsync();
        var checkout = Path.Combine(_workspace, "developer-checkout");
        await GitAsync(_workspace, "clone", origin, checkout);
        await GitAsync(checkout, "switch", "-c", "develop");
        await GitAsync(checkout, "push", "origin", "develop");
        var published = (await GitAsync(checkout, "rev-parse", "HEAD")).StdOut.Trim();
        File.WriteAllText(Path.Combine(checkout, "local-only.txt"), "operator change");
        await GitAsync(checkout, "add", "local-only.txt");
        await GitAsync(checkout, "-c", "user.name=t", "-c", "user.email=t@example.invalid",
            "commit", "-m", "local only");
        var unpublished = (await GitAsync(checkout, "rev-parse", "HEAD")).StdOut.Trim();
        SeedTask(TaskStates.AutoReview, TaskKey, "Review replans an unpublished plan", "Build and verify.");

        var clock = new FakeTimeProvider();
        using var factory = BuildFactory(repositoryPath: checkout, authorityNow: () => clock.GetUtcNow().UtcDateTime);
        using var http = factory.CreateClient();
        var services = factory.Services;
        var task = services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var plan = services.GetRequiredService<RemoteReviewPlanBuilder>()
            .Build(task, checkout, null, "refs/heads/develop")
            with { PlanCommitSha = unpublished, PublishedPlanWaitReason = null };
        var pending = SeedReviewAttempt(services, includeResultEnvelope: true, plan: plan);
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);

        var claimed = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewer, instance, 120), CancellationToken.None);

        Assert.Equal("claimed", claimed.Status);
        Assert.Equal(pending.AttemptId, claimed.Attempt!.AttemptId);
        Assert.Equal(published, claimed.Subject!.Plan.PlanCommitSha);
    }

    [Theory]
    [InlineData("Monolith")]
    [InlineData("Engine")]
    public async Task Oversize_review_report_settles_as_infrastructure_and_accepts_cleanup(string mode)
    {
        const string reviewer = "oversize-reviewer";
        const string instance = "oversize-reviewer:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Oversize remote review", "Build and verify.");
        var clock = new FakeTimeProvider();
        using var baselineFactory = BuildFactory(clock: clock, authorityNow: () => clock.GetUtcNow().UtcDateTime);
        using var factory = baselineFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("Orchestration:Transitions:ReviewReport", mode));
        using var http = factory.CreateClient();
        var services = factory.Services;
        SeedReviewAttempt(services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewer, instance, 120), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        var attemptId = claim.Attempt!.AttemptId;
        var passing = PassingV1ReviewReport(claim, "oversize-report");
        var request = passing with
        {
            Environment = passing.Environment with
            {
                Toolchain = new Dictionary<string, string>
                {
                    ["inventory"] = new string('x', RemoteReviewSettlementJournal.MaximumFileBytes),
                },
            },
        };

        var response = await client.ReportReviewAsync(attemptId, request, CancellationToken.None);

        Assert.Equal("ReviewInfra", response.Outcome);
        Assert.Equal("ReviewReportOversize", response.FailureClassification);
        Assert.Equal(mode == "Monolith", response.RetryScheduled);
        if (mode == "Engine")
        {
            var store = services.GetRequiredService<MonolithOrchestrationStore>();
            var run = store.GetByIdempotencyKey($"review-report:{attemptId}:{request.IdempotencyKey}")!;
            Assert.True(store.GetOccurrence(run.RunId)!.Claimable);
            Assert.Contains("ReviewReportOversize", run.PayloadJson, StringComparison.Ordinal);
        }
        var attempt = services.GetRequiredService<AttemptAuthorityService>().GetReview(attemptId)!;
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, attempt.Outcome);
        Assert.Equal(response.FailureClassification, attempt.FailureClassification);
        var task = services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var read = RemoteReviewSettlementJournal.Read(task.FolderPath, attemptId);
        Assert.Equal(RemoteReviewSettlementReadStatus.Ready, read.Status);
        Assert.Equal(response.Outcome, read.Entry!.Report.Outcome);
        Assert.Equal(response.FailureClassification, read.Entry.Report.FailureClassification);
        Assert.Null(read.Entry.Delivery);
        Assert.Null(read.Entry.Continuation);
        Assert.Empty(read.Entry.Report.Verdicts);
        Assert.InRange(new FileInfo(RemoteReviewSettlementJournal.PathFor(task.FolderPath, attemptId)).Length,
            1, RemoteReviewSettlementJournal.MaximumFileBytes);

        var replay = await client.ReportReviewAsync(attemptId, request, CancellationToken.None);
        Assert.Equal(response.ReportId, replay.ReportId);
        Assert.Equal(response.ReportSha256, replay.ReportSha256);
        Assert.Equal(response.Outcome, replay.Outcome);
        var changed = request with { Environment = passing.Environment };
        var conflict = await Assert.ThrowsAsync<Runner::AgentRunner.TaskServerException>(() =>
            client.ReportReviewAsync(attemptId, changed, CancellationToken.None));
        Assert.Equal(409, conflict.StatusCode);
        Assert.Equal("idempotency-conflict", conflict.ErrorCode);
        var lease = claim.Lease!;
        var cleanup = await client.CleanupReviewAsync(attemptId,
            new Contract.ReviewCleanupRequest(reviewer, instance, lease.LeaseId, lease.Fence,
                "oversize-cleanup", true, AuthorityEpoch: lease.AuthorityEpoch), CancellationToken.None);
        Assert.Equal("cleaned", cleanup.Status);
    }

    [Theory]
    [InlineData("RemoteAspectVerdict", "Infra crash recovery loses pending state", false)]
    [InlineData("RemoteAspectVerdict", "The product returns no parseable verdict when input is valid", false)]
    [InlineData("review:unparseable", "Reviewer unavailable.", true)]
    [InlineData("ReviewInfra", "Reviewer unavailable.", true)]
    public async Task Monolith_v1_review_plane_routes_by_explicit_infrastructure_classification(
        string classification, string summary, bool infrastructure)
    {
        const string reviewer = "review-classification";
        const string instance = "review-classification-host:4243";
        const string citedPath = "backend/Features/Runner/ProjectRunner.cs";
        SeedTask(TaskStates.AutoReview, TaskKey, "Aspect classification", "Build and verify.",
            cliType: "codex", model: "gpt-6-sol");
        var now = DateTime.UtcNow;
        using var factory = BuildFactory(authorityNow: () => now);
        using var http = factory.CreateClient();
        // AGT-2916: a semantic block charges the card only when its aspect is
        // a planned agent aspect and its evidence cites a path the delivery
        // changed. A plan-less subject has no semantic aspect, so its block
        // carries no product diagnosis and the report settles as Pass.
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, plan: AgentAspectPlan("code-quality"));
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewer, instance, 120), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        var passing = PassingV1ReviewReport(claim, "classification-report");
        var request = passing with
        {
            Outcome = "ProductFailure",
            Workspace = passing.Workspace with { ChangedPaths = [citedPath] },
            Verdicts = [new Contract.ReviewVerdictDto(
                "code-quality", "block", classification, summary,
                citedPath, "Preserve pending state.")
            {
                FindingClaims =
                [
                    new(citedPath + " Recover", "Preserve pending state.", summary, citedPath + ":24"),
                    new(citedPath + " Recover", "Preserve pending state.",
                        "Recovery duplicates the pending write.", citedPath + ":30"),
                ],
            }],
        };

        var response = await client.ReportReviewAsync(claim.Attempt!.AttemptId, request, CancellationToken.None);

        Assert.Equal(infrastructure ? TaskStates.Escalated : TaskStates.Ready, response.TaskState);
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var followUp = Path.Combine(task.FolderPath, "orchestrator-follow-up.md");
        var attempt = factory.Services.GetRequiredService<AttemptAuthorityService>()
            .GetReview(claim.Attempt.AttemptId)!;
        Assert.Equal(infrastructure ? ReviewTerminalOutcome.InfrastructureFailure : ReviewTerminalOutcome.ProductFailure, attempt.Outcome);
        if (infrastructure)
        {
            Assert.Equal("AspectVerdictUnparseable", attempt.FailureClassification);
            Assert.False(File.Exists(followUp));
        }
        else
        {
            var prompt = File.ReadAllText(followUp);
            Assert.Contains(summary, prompt);
            var settled = RemoteReviewSettlementJournal.Read(task.FolderPath, claim.Attempt.AttemptId).Entry!;
            var ids = settled.Report.FindingRound!.OpenFindings.Select(item => item.Id!).ToArray();
            Assert.Equal(2, ids.Distinct(StringComparer.Ordinal).Count());
            var ledger = ReviewConcernRoundStore.Read(task.FolderPath)!;
            Assert.Equal(RunTriggers.ReviewFinding, ledger.RoundKind);
            Assert.Equal(ids, Contract.ReviewFindingRoundPrompt.RoutedFindingIds(prompt));
            var replay = await client.ReportReviewAsync(claim.Attempt.AttemptId, request, CancellationToken.None);
            Assert.Equal(response.ReportId, replay.ReportId);
            Assert.Equal(prompt, File.ReadAllText(followUp));

            var cleanup = await client.CleanupReviewAsync(claim.Attempt.AttemptId,
                new Contract.ReviewCleanupRequest(reviewer, instance, claim.Lease!.LeaseId, claim.Lease.Fence,
                    "classification-cleanup", true, AuthorityEpoch: claim.Lease.AuthorityEpoch), CancellationToken.None);
            Assert.Equal("cleaned", cleanup.Status);

            using var coding = new RClient(http, RunnerId);
            await RegisterCodingRunnerAsync(coding, http);
            await AssignRemoteAsync(http);
            await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
            var codingClaim = await ClaimWithSuccessfulPreflightAsync(coding,
                new RClaim(RunnerId, ProjectName, "coding-host", 4242, "codex",
                    IdempotencyKey: "classification-fix-claim"));
            Assert.Equal(RClaimStatus.Claimed, codingClaim.Status);
            var codingLease = codingClaim.Lease!;
            var active = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
            var start = Assert.Single(TaskSessionLog.ReadSessionEventsInFolder(active.FolderPath));
            Assert.Equal(codingLease.AttemptId, start.RunAttemptId);
            Assert.Equal(ids, start.ReviewFindingIds);

            const string usage = """{"type":"turn.completed","usage":{"input_tokens":120,"cached_input_tokens":40,"output_tokens":30}}""";
            await coding.IngestLogsAsync(new RLogIngest(codingClaim.TaskKey!, [new RCliLine(start.Ts, "stdout", usage)],
                RunnerId: RunnerId, LeaseId: codingLease.LeaseId, FencingToken: codingLease.FencingToken,
                AttemptId: codingLease.AttemptId, Fence: codingLease.FencingToken,
                AuthorityEpoch: codingLease.AuthorityEpoch, IdempotencyKey: "classification-fix-usage"), CancellationToken.None);
            var receipts = factory.Services.GetRequiredService<RemoteTokenReceiptService>();
            Assert.True(receipts.PersistFromLog(active, start.RunAttemptId!, RunnerId).Persisted);
            Assert.True(receipts.PersistFromLog(active, start.RunAttemptId!, RunnerId).Persisted);
            using var taskJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(active.FolderPath, "task.json")));
            var usageSummary = taskJson.RootElement.GetProperty("tokenSummary");
            var receipt = Assert.Single(usageSummary.GetProperty("Entries").EnumerateArray(), item =>
                item.GetProperty("ParticipantId").GetString()!.StartsWith(
                    $"agent:remote-runner:{start.RunAttemptId}:usage:", StringComparison.Ordinal));
            Assert.Equal(150, receipt.GetProperty("InputTokens").GetInt64()
                + receipt.GetProperty("OutputTokens").GetInt64() + receipt.GetProperty("CacheReadTokens").GetInt64());
            Assert.Equal(150, usageSummary.GetProperty("TotalTokens").GetInt64());
        }
    }

    [Theory]
    [InlineData("repeated-claim")]
    [InlineData("explicit-recheck")]
    [InlineData("omitted")]
    public async Task Remote_report_does_not_route_a_sole_unchecked_recurrence(string recurrence)
    {
        const string reviewer = "review-finding-recurrence";
        const string instance = "review-finding-recurrence-host";
        const string citedPath = "runner/ReviewTestFailureAttribution.cs";
        var finding = new Contract.ReviewFindingClaim(citedPath + " ReadAssertion",
            "Preserve failed test identity.", "The parser selects the wrong test.", citedPath + ":30");
        var verdict = new Contract.ReviewVerdictDto("code-quality", "block", "RemoteAspectVerdict",
            finding.Violation, citedPath, finding.Contract);
        SeedTask(TaskStates.AutoReview, TaskKey, "Recheck the parser", "Preserve assertion boundaries.");
        var clock = new FakeTimeProvider();
        using var factory = BuildFactory(authorityNow: () => clock.GetUtcNow().UtcDateTime, clock: clock);
        using var http = factory.CreateClient();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var plan = AgentAspectPlan("code-quality");
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, plan: plan);
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var claimRequest = new Contract.ReviewClaimRequest(reviewer, instance, 120);
        var first = await client.ClaimReviewAsync(claimRequest, CancellationToken.None);
        Assert.Equal("claimed", first.Status);
        var initial = PassingV1ReviewReport(first, "first-finding");
        initial = initial with
        {
            Outcome = "ProductFailure",
            Workspace = initial.Workspace with { ChangedPaths = [citedPath] },
            Verdicts = [verdict with { FindingClaims = [finding] }],
        };
        Assert.Equal(TaskStates.Ready, (await client.ReportReviewAsync(
            first.Attempt!.AttemptId, initial, CancellationToken.None)).TaskState);
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var original = Assert.Single(RemoteReviewSettlementJournal.Read(task.FolderPath, first.Attempt.AttemptId)
            .Entry!.Report.FindingRound!.OpenFindings);
        var cleanup = await client.CleanupReviewAsync(first.Attempt.AttemptId,
            new Contract.ReviewCleanupRequest(reviewer, instance, first.Lease!.LeaseId, first.Lease.Fence,
                "first-finding-cleanup", true, AuthorityEpoch: first.Lease.AuthorityEpoch), CancellationToken.None);
        Assert.Equal("cleaned", cleanup.Status);
        // Stand in for the next coding delivery while keeping the first review journal.
        var moved = factory.Services.GetRequiredService<TaskStateMachine>().MoveJob(
            TaskKey, TaskStates.AutoReview, _watchPath, TimelineActors.Human("operator"),
            expectedSourceState: TaskStates.Ready);
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        clock.Advance(TimeSpan.FromSeconds(1));
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, plan: plan, seed: "-recurrence");
        var next = await client.ClaimReviewAsync(claimRequest, CancellationToken.None);
        Assert.Equal("claimed", next.Status);
        var report = PassingV1ReviewReport(next, "unchecked-recurrence");
        report = report with
        {
            Outcome = "ProductFailure",
            Workspace = report.Workspace with { ChangedPaths = [citedPath] },
            Verdicts = [recurrence switch
            {
                "repeated-claim" => verdict with { FindingClaims = [finding with { Evidence = citedPath }] },
                "explicit-recheck" => verdict with { FindingRechecks = [new(original.Id!, "still-present", citedPath)] },
                "omitted" => verdict,
                _ => throw new ArgumentOutOfRangeException(nameof(recurrence)),
            }],
        };
        var response = await client.ReportReviewAsync(next.Attempt!.AttemptId, report, CancellationToken.None);

        Assert.Equal(TaskStates.AutoReview, response.TaskState);
        task = scanner.FindJob(TaskKey, _watchPath)!;
        var settled = RemoteReviewSettlementJournal.Read(task.FolderPath, next.Attempt.AttemptId).Entry!;
        Assert.Equal(original, Assert.Single(settled.Report.FindingRound!.OpenFindings));
        Assert.Equal(new Contract.ReviewFindingRecheck(original.Id!, "not-rechecked"),
            Assert.Single(settled.Report.FindingRound.Rechecks));
        Assert.Empty(Assert.Single(settled.Report.Verdicts).FindingClaims!);
        Assert.Null(settled.Continuation);
        var delivery = Assert.IsType<RemoteDeliverySettlementRecord>(RemoteDeliverySettlementStore.Read(task.FolderPath));
        Assert.Equal(RemoteDeliverySettlementStage.IntegrationSettled, delivery.Stage);
        Assert.Equal(AcceptedIntegrationFailureCodes.DeliveryGateFailed, delivery.IntegrationOutcome);
        var payload = new StagePayload(ReviewOutcome: settled.Report.Outcome,
            ReviewAttemptId: next.Attempt.AttemptId, Verdicts: settled.Report.Verdicts);
        Assert.Equal(TransitionAction.HumanReview, StageDecisionPolicy.Review(TaskKey, 1, payload).Transition!.Action);
        Assert.Empty(Assert.Single(StageDecisionPolicy.DeliveredHistory([payload]).Rounds).BlockingAspects);
        Assert.Empty(Assert.Single(ReviewRoundBudgetStore.Read(task.FolderPath).Rounds,
            round => round.AttemptId == next.Attempt.AttemptId).BlockingAspects);
        var timeline = factory.Services.GetRequiredService<TimelineLog>();
        Assert.DoesNotContain(timeline.ReadAll(task.FolderPath), item =>
            item.Kind == TimelineEventKinds.QualityLoopReopened
            && item.Details?.GetValueOrDefault("reviewAttemptId") == next.Attempt.AttemptId);
        var replay = await client.ReportReviewAsync(next.Attempt.AttemptId, report, CancellationToken.None);
        Assert.Equal(response.ReportId, replay.ReportId);
        Assert.Equal(TaskStates.AutoReview, replay.TaskState);
        Assert.Null(OperatorSweepTriggers.FixRound(TaskStates.HumanReview,
            new(next.Attempt.AttemptId, ReviewTerminalOutcome.ProductFailure, report.Workspace.ExpectedResultSha),
            report.Workspace.ExpectedResultSha, [], settled.Report));
    }

    [Theory]
    [InlineData("build-tests")]
    [InlineData("tests-and-evidence")]
    [InlineData("code-quality")]
    public async Task Monolith_v1_review_plane_applies_the_spent_card_budget_once(string aspect)
    {
        // AGT-3054 (D18 A): the same facts as the local orchestrator cases in
        // ReviewDecisionOrchestratorTests. A spent card budget escalates a test
        // block with a receipt and degrades any other block to Pass plus one
        // follow-up card; replaying the report changes nothing.
        const string reviewer = "review-card-budget";
        const string instance = "review-card-budget-host:4243";
        var escalates = aspect != "code-quality";
        SeedTask(TaskStates.AutoReview, TaskKey, "Card budget", "Build and verify.");
        // The degraded row creates its follow-up card in flat storage, and a
        // project with any flat card is scanned in flat storage only. Seed the
        // source card there too, so the scanner keeps it after the follow-up.
        Directory.CreateDirectory(TaskStorageLayout.BucketDir(_watchPath, 0));
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey),
            TaskStorageLayout.JobDir(_watchPath, 0, TaskKey));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var timeline = factory.Services.GetRequiredService<TimelineLog>();
        var seededFolder = scanner.FindJob(TaskKey, _watchPath)!.FolderPath;
        for (var round = 1; round <= CardRoundBudget.DefaultRoundsPerCard; round++)
            timeline.Append(seededFolder, TimelineEventKinds.QualityLoopReopened, TimelineActors.QualityLoop,
                $"Seeded review finding round {round}.",
                details: new Dictionary<string, string>
                {
                    ["reviewAttemptId"] = $"review-seeded-{round}",
                    ["cause"] = "multi-aspect-block",
                });
        // AGT-2916: a block reaches the card budget only when it charges the
        // card. A semantic aspect does so by citing a path the delivery
        // changed; build-tests is a deterministic step and does so through a
        // diagnosed failed command. A plan-less block carries neither and
        // settles as Pass before the budget is asked.
        var semantic = aspect != "build-tests";
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true,
            plan: semantic ? AgentAspectPlan(aspect) : null);
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewer, instance, 120), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        var passing = PassingV1ReviewReport(claim, "card-budget-report");
        var request = passing with
        {
            Outcome = "ProductFailure",
            Workspace = passing.Workspace with { ChangedPaths = ["backend/Other.cs"] },
            Commands = semantic ? [] : DiagnosedBuildTestFailure(claim),
            Verdicts = [new Contract.ReviewVerdictDto(
                aspect, "block", "RemoteAspectVerdict", "The finding persists in backend/Other.cs.",
                "backend/Other.cs", "Fix backend/Other.cs.")],
        };

        var response = await client.ReportReviewAsync(claim.Attempt!.AttemptId, request, CancellationToken.None);

        scanner.InvalidateCache();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var attempt = factory.Services.GetRequiredService<AttemptAuthorityService>()
            .GetReview(claim.Attempt.AttemptId)!;
        var followUps = scanner.ScanAllJobs()
            .Where(item => item.CreationSource == "review-budget-follow-up").ToArray();
        Assert.False(File.Exists(Path.Combine(task.FolderPath, "orchestrator-follow-up.md")));
        Assert.DoesNotContain(timeline.ReadAll(task.FolderPath), item =>
            item.Kind == TimelineEventKinds.QualityLoopReopened
            && item.Details?.GetValueOrDefault("reviewAttemptId") == claim.Attempt.AttemptId);
        if (escalates)
        {
            Assert.Equal(TaskStates.Escalated, response.TaskState);
            Assert.Equal(TaskStates.Escalated, task.State);
            Assert.Equal(ReviewTerminalOutcome.ProductFailure, attempt.Outcome);
            Assert.Empty(followUps);
            var receipt = Assert.Single(timeline.ReadAll(task.FolderPath), item =>
                item.Kind == TimelineEventKinds.OrchestratorEscalated
                && item.Details?.GetValueOrDefault("reviewAttemptId") == claim.Attempt.AttemptId);
            Assert.Equal("card-round-budget", receipt.Details!["cause"]);
            Assert.Equal(nameof(CardRoundBudgetAction.Escalate), receipt.Details["disposition"]);
            Assert.Equal("4", receipt.Details["roundsUsed"]);
            Assert.Equal("4", receipt.Details["roundsAllowed"]);
            Assert.Equal(aspect, receipt.Details["blockingAspects"]);
        }
        else
        {
            Assert.Equal("Pass", response.Outcome);
            Assert.Equal(ReviewTerminalOutcome.Pass, attempt.Outcome);
            Assert.NotEqual(TaskStates.Ready, task.State);
            var followUp = Assert.Single(followUps);
            // The boot backfill keyed the seeded card; references name that key.
            Assert.Contains(task.Key ?? task.Id, followUp.References?.FollowUpOf ?? []);
            var receipt = Assert.Single(timeline.ReadAll(task.FolderPath), item =>
                item.Kind == TimelineEventKinds.CardRoundBudgetDisposition);
            Assert.Equal(nameof(CardRoundBudgetAction.DegradeToFollowUp), receipt.Details!["disposition"]);
            Assert.Equal("4", receipt.Details["roundsUsed"]);
            Assert.Equal(aspect, receipt.Details["blockingAspects"]);
        }

        var promptBefore = File.ReadAllText(Path.Combine(task.FolderPath, "prompt.md"));
        // Evidence projection may still append its own rows in the background;
        // the budget decision rows are the ones a replay must not repeat.
        string[] decisionKinds =
        [
            TimelineEventKinds.LaneChanged, TimelineEventKinds.OrchestratorEscalated,
            TimelineEventKinds.QualityLoopReopened, TimelineEventKinds.CardRoundBudgetDisposition,
        ];
        var timelineBefore = timeline.ReadAll(task.FolderPath).Count(item => decisionKinds.Contains(item.Kind));
        var replay = await client.ReportReviewAsync(claim.Attempt.AttemptId, request, CancellationToken.None);

        Assert.Equal(response.ReportId, replay.ReportId);
        Assert.Equal(Contract.ReviewEvidenceProjectionStatus.Duplicate, replay.EvidenceProjection);
        scanner.InvalidateCache();
        var replayed = scanner.FindJob(TaskKey, _watchPath)!;
        Assert.Equal(task.State, replayed.State);
        Assert.Equal(promptBefore, File.ReadAllText(Path.Combine(replayed.FolderPath, "prompt.md")));
        Assert.Equal(timelineBefore,
            timeline.ReadAll(replayed.FolderPath).Count(item => decisionKinds.Contains(item.Kind)));
        Assert.Equal(followUps.Length, scanner.ScanAllJobs()
            .Count(item => item.CreationSource == "review-budget-follow-up"));
    }

    /// <summary>
    /// The shape <c>RemoteReviewPlanBuilder</c> gives a current subject, cut to
    /// the one semantic aspect a test reports on.
    /// </summary>
    private static Contract.ReviewPlanDto AgentAspectPlan(string aspect) => new(
        [
            new Contract.ReviewCommandDto(
                $"aspect-{aspect}",
                aspect,
                CliTypes.Codex,
                [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect,
                Prompt: $"Review the {aspect} aspect of the delivery.",
                CliType: CliTypes.Codex),
        ],
        [aspect],
        LibraryVersion: Contract.ReviewLibraryStepPolicy.Version);

    /// <summary>
    /// A build-tests step the delivery broke: the candidate fails, the merge
    /// base passes and the clean repeat fails again, so the diagnosis charges
    /// the card.
    /// </summary>
    private static Contract.ReviewCommandEvidenceDto[] DiagnosedBuildTestFailure(Contract.ReviewClaimResponse claim)
    {
        var subject = claim.Subject!;
        var ranAt = claim.Lease!.AcquiredAt;
        var candidate = new Contract.ReviewCommandEvidenceDto(
            "verify-build-tests",
            "build-tests",
            "dotnet",
            ["test", "backend.Tests"],
            subject.ExpectedResultSha,
            subject.ExpectedResultSha,
            new string('c', 40),
            ranAt,
            ranAt,
            1,
            null,
            new string('d', 64),
            new string('e', 64),
            BaselineSha: new string('b', 40),
            NewFailures: ["OtherTests.Fails_after_the_delivery"],
            BaselineExitCode: 0,
            Diagnosis: new Contract.DeliveryFailureDiagnosisResult(
                Contract.DeliveryFailureDiagnosis.Product, 1, ["merge base passed", "clean repeat failed"]));
        return [candidate, candidate with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat", Diagnosis = null }];
    }

    [Fact]
    public async Task Monolith_v1_review_plane_runs_one_concern_fix_round_then_accepts_pass_end_to_end()
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        const string baseSha = "4136f00d4136f00d4136f00d4136f00d4136f00d";
        const string artifactDigest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string reviewRunnerId = "review-runner-e2e";
        const string reviewInstance = "review-host:4243";
        SeedTask(TaskStates.Progress, TaskKey, "Remote review plane", "Build and verify.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var coding = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await coding.RegisterAsync(ProjectName, "service", ct);
        var lease = await coding.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "coding-host", 4242, "codex"), ct);
        Assert.True(lease.Granted);

        var mismatchedRef = await Assert.ThrowsAsync<Runner::AgentRunner.TaskServerException>(() =>
            coding.CompleteRunAsync(new RRemoteComplete(
                TaskKey,
                lease.Lease!.LeaseId,
                lease.Lease.FencingToken,
                RunnerId,
                "Done",
                ResultSha: resultSha,
                AttemptChainId: lease.Lease.LeaseId,
                Repository: "https://example.invalid/agent-studio.git",
                AttemptId: lease.Lease.AttemptId,
                AuthorityEpoch: lease.Lease.AuthorityEpoch,
                IdempotencyKey: "v1-review-plane-wrong-fence-ref",
                BaseSha: baseSha,
                ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                    lease.Lease.AttemptId!,
                    lease.Lease.FencingToken + 1,
                    resultSha),
                ArtifactManifestDigest: artifactDigest), ct));
        Assert.Equal(400, mismatchedRef.StatusCode);
        Assert.Contains("current fenced attempt", mismatchedRef.Message);

        var completion = await coding.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease!.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            ResultSha: resultSha,
            AttemptChainId: lease.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "v1-review-plane-completion",
            BaseSha: baseSha,
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                lease.Lease.AttemptId!,
                lease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest: artifactDigest), ct);
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        var codingRelease = await coding.ReleaseLeaseAsync(new RRelease(
            TaskKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            lease.Lease.AttemptId,
            lease.Lease.AuthorityEpoch,
            "v1-review-plane-coding-release"), ct);
        Assert.Equal("Released", codingRelease.Outcome);

        var compatibility = await http.PostAsJsonAsync(
            "/api/v1/protocol/compatibility",
            new Contract.ProtocolCompatibilityRequest(
                "review-runner",
                "1.0.0",
                Contract.TaskServerProtocol.Current),
            ct);
        compatibility.EnsureSuccessStatusCode();
        var compatible = await compatibility.Content.ReadFromJsonAsync<Contract.ProtocolCompatibilityResponse>(ct);
        Assert.True(compatible!.Supported);
        Assert.Contains("review-plane", compatible.Server.Capabilities!);

        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{reviewRunnerId}",
            new Contract.RegisterRunnerRequest(
                reviewRunnerId,
                "review-host",
                reviewInstance,
                "1.0.0",
                Contract.TaskServerProtocol.Current,
                ReviewExecutorCapabilities),
            ct);
        registration.EnsureSuccessStatusCode();

        using var reviewClient = new RClient(
            http,
            reviewRunnerId,
            usesDurableTaskServer: true);
        var claim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            ct);
        Assert.Equal("claimed", claim.Status);
        Assert.Equal(completion.ReviewAttemptId, claim.Attempt!.AttemptId);
        Assert.True(claim.Lease!.Fence > 0);
        Assert.True(claim.Lease.AuthorityEpoch > 0);
        Assert.Equal(resultSha, claim.Subject!.ExpectedResultSha);

        var renewed = await reviewClient.RenewReviewLeaseAsync(
            claim.Attempt.AttemptId,
            new Contract.ReviewLeaseRenewRequest(
                reviewRunnerId,
                reviewInstance,
                claim.Lease.LeaseId,
                claim.Lease.Fence,
                "v1-review-renew",
                120,
                claim.Lease.AuthorityEpoch),
            ct);
        Assert.Equal(claim.Lease.AuthorityEpoch, renewed.AuthorityEpoch);

        var reportRequest = new Contract.ReviewReportRequest(
            reviewRunnerId,
            reviewInstance,
            claim.Lease.LeaseId,
            claim.Lease.Fence,
            "v1-review-concern",
            "Pass",
            null,
            "Code quality found one actionable concern.",
            new Contract.ReviewWorkspaceProofDto(
                claim.Subject.RepositoryId,
                resultSha,
                resultSha,
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                false,
                false,
                "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
                claim.Lease.ResourceNamespace),
            new Contract.ReviewEnvironmentDto(
                "review-host",
                reviewRunnerId,
                reviewInstance,
                "linux",
                "x64",
                "10.0",
                new Dictionary<string, string>(),
                new Dictionary<string, string>()),
            SealedPlanEvidence(claim),
            [],
            [new Contract.ReviewVerdictDto(
                "code-quality",
                "concerns",
                "RemoteAspectVerdict",
                "Dead assertion in backend.Tests/FooTests.cs.",
                "backend.Tests/FooTests.cs",
                "Remove the dead assertion.")],
            claim.Lease.AuthorityEpoch);
        var concernReport = await reviewClient.ReportReviewAsync(
            claim.Attempt.AttemptId,
            reportRequest,
            ct);
        Assert.Equal("Pass", concernReport.Outcome);
        Assert.Equal(TaskStates.Ready, concernReport.TaskState);
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        Assert.True(Directory.Exists(readyFolder));
        var followUp = await File.ReadAllTextAsync(
            Path.Combine(readyFolder, "orchestrator-follow-up.md"), ct);
        Assert.Contains("Review concern fix round", followUp);
        Assert.Contains("Remove the dead assertion.", followUp);
        var usedRound = Assert.IsType<ReviewConcernRoundLedger>(
            ReviewConcernRoundStore.Read(readyFolder));
        Assert.Equal(1, usedRound.Used);
        Assert.True(usedRound.StillOpen);

        var duplicate = await reviewClient.ReportReviewAsync(
            claim.Attempt.AttemptId,
            reportRequest,
            ct);
        Assert.Equal(concernReport.ReportId, duplicate.ReportId);

        var reportedAttempt = await http.GetFromJsonAsync<Contract.ReviewAttemptDto>(
            $"/api/v1/reviews/attempts/{claim.Attempt.AttemptId}",
            ct);
        Assert.Equal("Pass", reportedAttempt!.Outcome);

        var firstCleanup = await reviewClient.CleanupReviewAsync(
            claim.Attempt.AttemptId,
            new Contract.ReviewCleanupRequest(
                reviewRunnerId,
                reviewInstance,
                claim.Lease.LeaseId,
                claim.Lease.Fence,
                "v1-review-concern-cleanup",
                true,
                AuthorityEpoch: claim.Lease.AuthorityEpoch),
            ct);
        Assert.Equal("cleaned", firstCleanup.Status);

        // Run the continuation through the remote coding claim path. This is
        // intentionally a fresh lease with no resumable CLI session: trigger
        // provenance must still say review-concern rather than initial.
        using var continuationHttp = factory.CreateClient();
        using var continuationCoding = new RClient(continuationHttp, RunnerId);
        await RegisterCodingRunnerAsync(continuationCoding, continuationHttp, ct);
        await AssignRemoteAsync(continuationHttp);
        await AddRepositoryUrlAsync(
            continuationHttp,
            "https://example.invalid/agent-studio.git");
        var continuationClaim = await ClaimWithSuccessfulPreflightAsync(
            continuationCoding,
            new RClaim(
                RunnerId,
                ProjectName,
                "coding-host",
                4242,
                "codex",
                IdempotencyKey: "v1-review-concern-fix-claim"));
        Assert.Equal(RClaimStatus.Claimed, continuationClaim.Status);
        Assert.False(string.IsNullOrWhiteSpace(continuationClaim.TaskKey));
        Assert.NotNull(continuationClaim.Lease);
        var continuationLease = continuationClaim.Lease!;
        var authoritativeRun = factory.Services
            .GetRequiredService<AttemptAuthorityService>()
            .GetRun(continuationLease.AttemptId!);
        Assert.NotNull(authoritativeRun);
        Assert.Equal(authoritativeRun!.TaskKey, continuationClaim.TaskKey);
        var claimedFolder = Assert.Single(Directory.GetDirectories(
            _watchPath, TaskKey, SearchOption.AllDirectories));
        Assert.Equal(TaskStates.Progress, Directory.GetParent(claimedFolder)!.Name);
        var sessions = File.ReadAllLines(TaskPaths.SessionEventsLog(claimedFolder))
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonSerializer.Deserialize<SessionEvent>(line, ApiJson))
            .OfType<SessionEvent>()
            .ToList();
        var concernRun = Assert.Single(sessions, item =>
            string.Equals(item.RunAttemptId, continuationLease.AttemptId, StringComparison.Ordinal));
        Assert.Equal(RunTriggers.ReviewConcern, concernRun.Trigger);
        Assert.Equal("pipeline", concernRun.TriggeredBy);
        Assert.Contains(claim.Attempt!.AttemptId, concernRun.TriggerSource, StringComparison.Ordinal);

        var secondCompletion = await continuationCoding.CompleteRunAsync(new RRemoteComplete(
            continuationClaim.TaskKey!,
            continuationLease.LeaseId,
            continuationLease.FencingToken,
            RunnerId,
            "Done",
            ResultSha: resultSha,
            AttemptChainId: continuationLease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: continuationLease.AttemptId,
            AuthorityEpoch: continuationLease.AuthorityEpoch,
            IdempotencyKey: "v1-review-concern-fix-completion",
            BaseSha: baseSha,
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                continuationLease.AttemptId!,
                continuationLease.FencingToken,
                resultSha),
            ArtifactManifestDigest: artifactDigest), ct);
        Assert.Equal(TaskStates.AutoReview, secondCompletion!.TargetState);

        var secondClaim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            ct);
        Assert.Equal("claimed", secondClaim.Status);
        Assert.Equal(secondCompletion.ReviewAttemptId, secondClaim.Attempt!.AttemptId);
        var passRequest = PassingV1ReviewReport(secondClaim, "v1-review-pass") with
        {
            Summary = "The concern is fixed and the scoped review passed.",
            Commands = SealedPlanEvidence(secondClaim),
            Verdicts =
            [
                new Contract.ReviewVerdictDto(
                    "code-quality",
                    "pass",
                    "RemoteAspectVerdict",
                    "The dead assertion is gone.",
                    "backend.Tests/FooTests.cs",
                    "none"),
            ],
        };
        var passReport = await reviewClient.ReportReviewAsync(
            secondClaim.Attempt.AttemptId,
            passRequest,
            ct);
        Assert.Equal("Pass", passReport.Outcome);
        // AGT-2920: the guarded delivery chain admits Human Review only with an
        // integrated delivery. This fixture's result lives in no repository the
        // merge runner can reach, so the accepted Pass waits in Auto Review in
        // the integrating phase for the delivery-chain reconciler.
        Assert.Equal(TaskStates.AutoReview, passReport.TaskState);
        var integratingFolder = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        Assert.True(Directory.Exists(integratingFolder));
        Assert.Equal(
            LifecyclePhases.Integrating,
            factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!.Phase);
        var settledRound = Assert.IsType<ReviewConcernRoundLedger>(
            ReviewConcernRoundStore.Read(integratingFolder));
        Assert.Equal(1, settledRound.Used);
        Assert.False(settledRound.StillOpen);

        var secondCleanup = await reviewClient.CleanupReviewAsync(
            secondClaim.Attempt.AttemptId,
            new Contract.ReviewCleanupRequest(
                reviewRunnerId,
                reviewInstance,
                secondClaim.Lease!.LeaseId,
                secondClaim.Lease.Fence,
                "v1-review-pass-cleanup",
                true,
                AuthorityEpoch: secondClaim.Lease.AuthorityEpoch),
            ct);
        Assert.Equal("cleaned", secondCleanup.Status);

        var handoff = await http.GetFromJsonAsync<Contract.ResultHandoffDto>(
            $"/api/v1/runs/{lease.Lease.AttemptId}/result-handoff",
            ct);
        Assert.Equal(resultSha, handoff!.Envelope.ResultSha);
        Assert.Equal(lease.Lease.AttemptId, handoff.Envelope.SourceRunAttemptId);
    }

    [Theory]
    [InlineData("QS")]
    [InlineData("CAC")]
    [InlineData("TE")]
    [Trait("Category", "MachineBound")]
    public async Task Monolith_v1_green_remote_delivery_integrates_before_human_review(
        string deliveryProject)
    {
        const string reviewRunnerId = "review-runner-immediate-integration";
        const string reviewInstance = "review-host:immediate-integration";
        var origin = await SeedOriginAsync();
        await GitAsync(origin, "branch", "develop", "main");
        var repository = Path.Combine(_workspace, "integration-repository");
        await GitAsync(_workspace, "clone", origin, repository);
        await GitAsync(repository, "config", "user.name", "Remote Integration Test");
        await GitAsync(repository, "config", "user.email", "remote-integration@example.invalid");
        await GitAsync(repository, "checkout", "-b", "delivery-work", "origin/develop");
        var baseSha = (await GitAsync(repository, "rev-parse", "origin/develop")).StdOut.Trim();
        await File.WriteAllTextAsync(
            Path.Combine(repository, "remote-immediate.txt"),
            "remote delivery\n");
        await GitAsync(repository, "add", "remote-immediate.txt");
        await GitAsync(repository, "commit", "-m", "feat: remote immediate delivery");
        var resultSha = (await GitAsync(repository, "rev-parse", "HEAD")).StdOut.Trim();
        SeedTask(
            TaskStates.Progress,
            TaskKey,
            "Immediate Remote integration",
            "Deliver and integrate before Human Review.");

        using var factory = BuildFactory(
            repositoryPath: repository,
            primaryProjectName: deliveryProject);
        using var http = factory.CreateClient();
        // This test owns acceptance below. The push worker otherwise triggers
        // the automatic rail, which can move the folder while proof is read.
        factory.Services.GetRequiredService<IConfiguration>()["AcceptanceRail:Enabled"] = "false";
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var seededTask = scanner.FindJob(TaskKey, _watchPath)!;
        var canonicalTaskKey = seededTask.Key ?? seededTask.TaskKey;
        factory.Services.GetRequiredService<ProjectSettingsService>()
            .SetIntegrationBranch(deliveryProject, "develop");
        using var coding = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await coding.RegisterAsync(deliveryProject, "service", ct);
        var lease = await coding.AcquireLeaseAsync(
            new RAcquire(canonicalTaskKey, RunnerId, deliveryProject, "coding-host", 4242, "codex"), ct);
        Assert.True(lease.Granted);
        var immutableRef = Contract.FencedGitRefs.ImmutableResult(
            lease.Lease!.AttemptId!,
            lease.Lease.FencingToken,
            resultSha);
        await GitAsync(repository, "push", "origin", $"HEAD:{immutableRef}");
        await GitAsync(repository, "checkout", "main");

        var completion = await coding.CompleteRunAsync(new RRemoteComplete(
            canonicalTaskKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            ResultSha: resultSha,
            AttemptChainId: lease.Lease.LeaseId,
            Repository: origin,
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "immediate-integration-completion",
            BaseSha: baseSha,
            ImmutableResultRef: immutableRef,
            ArtifactManifestDigest: new string('a', 64),
            IntegrationBranch: "refs/heads/develop"), ct);
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);

        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(
            http,
            reviewRunnerId,
            usesDurableTaskServer: true);
        var claim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            ct);
        Assert.Equal("claimed", claim.Status);
        // AGT-2839: the executor reports the integration ref and the merge base
        // it verified the delivery on, so the local gate can later tell an
        // unchanged base from a moved one.
        var reviewedBase = baseSha;
        var reportRequest = PassingV1ReviewReport(claim, "immediate-integration-review") with
        {
            Summary = "All applicable Remote gates passed; build/test is not applicable.",
            Verdicts =
            [
                new Contract.ReviewVerdictDto(
                    "completion",
                    "pass",
                    "Verified",
                    "The immutable delivery is complete."),
            ],
        };
        reportRequest = reportRequest with
        {
            Workspace = reportRequest.Workspace with
            {
                IntegrationRef = "refs/heads/develop",
                MergeBaseSha = reviewedBase,
                IntegrationTipSha = reviewedBase,
            },
        };

        var report = await reviewClient.ReportReviewAsync(
            claim.Attempt!.AttemptId,
            reportRequest,
            ct);
        Assert.Equal(TaskStates.HumanReview, report.TaskState);
        var reviewed = scanner.FindJob(canonicalTaskKey, _watchPath)!;
        var ancestry = await GitAsync(
            repository,
            ["merge-base", "--is-ancestor", resultSha, "develop"],
            allowFailure: true);
        var branches = await GitAsync(repository, "branch", "--all", "--verbose");
        Assert.True(
            ancestry.ExitCode == 0,
            $"Delivery did not reach develop: {ancestry.StdErr}\n{branches.StdOut}\n" +
            (File.Exists(Path.Combine(reviewed.FolderPath, PipelineExecutionLog.FileName))
                ? File.ReadAllText(Path.Combine(reviewed.FolderPath, PipelineExecutionLog.FileName))
                : "no pipeline record"));

        Assert.Equal(TaskStates.HumanReview, reviewed.State);
        var integration = Assert.Single(
            factory.Services.GetRequiredService<TaskIntegrationStatusService>()
                .BuildLookup([reviewed]).Values);
        // AGT-2849: immediate integration merges into the local integration
        // branch and hands the origin push to its own worker. Whether that push
        // has already landed at this instant is a race, so the assertion is the
        // one that is actually decided here - the delivery is merged - and the
        // exact verdict is integrated or merged-locally accordingly.
        Assert.True(
            IntegrationStatuses.IsMerged(integration.Status),
            $"the delivery is not merged into develop: {integration.Status} ({integration.Detail})");

        // AGT-2839: the settle path records what the review verified, durably
        // and synchronously - the merge gate reads it before the async evidence
        // projection has run.
        var verification = ReviewVerificationStore.Read(reviewed.FolderPath);
        Assert.NotNull(verification);
        Assert.Equal(claim.Attempt!.AttemptId, verification!.AttemptId);
        Assert.Equal("Pass", verification.Outcome);
        Assert.Equal(resultSha, verification.ResultSha);
        Assert.Equal("refs/heads/develop", verification.IntegrationRef);
        Assert.Equal(reviewedBase, verification.MergeBaseSha);
        Assert.Equal(reviewedBase, verification.IntegrationTipSha);
        Assert.Equal(reportRequest.Workspace.TreeHash, verification.TestedTreeSha);
        // This plan declares no build/test aspect, so there is no test verdict
        // to reuse and a later merge still runs the full gate.
        Assert.Equal(ReviewBuildTestGateClasses.NotApplicable, verification.BuildTestGate);

        var timeline = factory.Services.GetRequiredService<TimelineLog>()
            .ReadAll(reviewed.FolderPath)
            .ToList();
        var integratedAt = timeline.FindIndex(item =>
            item.Kind == TimelineEventKinds.IntegrationSucceeded
            && item.Details?.GetValueOrDefault("stage") == "pre-human-review");
        var humanReviewAt = timeline.FindIndex(item =>
            item.Kind == TimelineEventKinds.LaneChanged
            && item.Details?.GetValueOrDefault("to") == TaskStates.HumanReview);
        Assert.True(integratedAt >= 0, "Immediate integration evidence was not recorded.");
        Assert.True(humanReviewAt > integratedAt, "Human Review was entered before integration settled.");

        // AGT-2860: the durable resume point travels with the card and reaches
        // its final stage on the happy path, so a restart anywhere inside this
        // sequence has something to resume from instead of a terminal Pass with
        // no record of what the delivery gate decided.
        var settlement = RemoteDeliverySettlementStore.Read(reviewed.FolderPath);
        Assert.NotNull(settlement);
        Assert.Equal(claim.Attempt.AttemptId, settlement!.ReviewAttemptId);
        Assert.True(settlement.ShouldIntegrate);
        Assert.Equal(RemoteDeliverySettlementStage.LaneSettled, settlement.Stage);
        Assert.Equal("develop", settlement.IntegrationBranch);

        var developBeforeAcceptance = (await GitAsync(repository, "rev-parse", "develop")).StdOut.Trim();
        var pipelineBeforeAcceptance = factory.Services.GetRequiredService<PipelineExecutionLog>()
            .Read(reviewed.FolderPath)!.Steps.Single(step =>
                step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        var accepted = await factory.Services.GetRequiredService<TaskTransitionService>()
            .MoveAsync(canonicalTaskKey, TaskStates.Completed, _watchPath, ct);
        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completedTask = scanner.FindJob(canonicalTaskKey, _watchPath)!;
        Assert.Equal(TaskStates.Completed, completedTask.State);
        Assert.Equal(
            developBeforeAcceptance,
            (await GitAsync(repository, "rev-parse", "develop")).StdOut.Trim());
        var pipelineAfterAcceptance = factory.Services.GetRequiredService<PipelineExecutionLog>()
            .Read(completedTask.FolderPath)!.Steps.Single(step =>
                step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.Equal(pipelineBeforeAcceptance.Status, pipelineAfterAcceptance.Status);
        Assert.Equal(pipelineBeforeAcceptance.Verdict, pipelineAfterAcceptance.Verdict);
        Assert.Equal(pipelineBeforeAcceptance.CompletedAt, pipelineAfterAcceptance.CompletedAt);
    }

    [Fact]
    public async Task Monolith_v1_review_claim_terminalizes_legacy_subject_without_result_envelope()
    {
        const string reviewRunnerId = "review-runner-legacy";
        const string reviewInstance = "review-legacy-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Legacy review subject", "Build and verify.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var legacy = SeedReviewAttempt(factory.Services, includeResultEnvelope: false);
        // The claim-time terminalization honours a grace window (rollout of
        // old runner binaries); age the seeded review past it so this test
        // exercises the terminalize path, not the grace.
        factory.Services.GetRequiredService<AttemptAuthorityService>()
            .AgeReviewForTests(legacy.AttemptId, TimeSpan.FromMinutes(16));
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        var firstClaim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);
        Assert.Equal("empty", firstClaim.Status);

        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var terminal = authority.GetReview(legacy.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Failed, terminal.State);
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, terminal.Outcome);
        Assert.Equal("SnapshotUnavailable", terminal.FailureClassification);
        Assert.Equal(
            AttemptAuthorityService.UnmaterializableReviewSubjectReason,
            terminal.TerminalReason);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));

        var terminalAt = terminal.TerminalAt;
        var secondClaim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);
        Assert.Equal("empty", secondClaim.Status);
        Assert.Equal(terminalAt, authority.GetReview(legacy.AttemptId)!.TerminalAt);
        Assert.Single(authority.GetTaskProjection(TaskKey).ReviewAttempts);
    }

    [Fact]
    public async Task Monolith_v1_review_claim_leaves_an_envelope_less_subject_inside_the_grace_alone()
    {
        const string reviewRunnerId = "review-runner-grace";
        const string reviewInstance = "review-grace-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Fresh review subject", "Build and verify.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        // No envelope yet and still inside the grace: the completion ingest may
        // simply be in flight. The subject must neither be killed nor handed to
        // an executor that provably cannot materialize it - it waits.
        var fresh = SeedReviewAttempt(factory.Services, includeResultEnvelope: false);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        var claim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);

        Assert.Equal("empty", claim.Status);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var waiting = authority.GetReview(fresh.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Pending, waiting.State);
        Assert.Null(waiting.Lease);
        Assert.Null(waiting.TerminalAt);
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));
    }

    [Fact]
    public void Monolith_v1_review_terminalization_never_kills_an_actively_leased_subject()
    {
        const string reviewRunnerId = "review-runner-leased";
        const string reviewInstance = "review-leased-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Leased review subject", "Build and verify.");

        using var factory = BuildFactory();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var leased = SeedReviewAttempt(factory.Services, includeResultEnvelope: false);
        var claimed = authority.ClaimReview(
            leased.AttemptId,
            reviewRunnerId,
            "review-host",
            300,
            "leased-envelope-less-claim",
            reviewInstance);
        Assert.True(claimed.Accepted);
        // Age past the grace: the terminalizer would now normally kill it, but a
        // live lease means an executor is working - killing it would clear the
        // lease under the running report.
        authority.AgeReviewForTests(leased.AttemptId, TimeSpan.FromMinutes(16));

        var terminalized = authority.TerminalizeLegacyReviewSubjectsWithoutResultEnvelope();

        Assert.DoesNotContain(terminalized, review => review.AttemptId == leased.AttemptId);
        var survivor = authority.GetReview(leased.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Leased, survivor.State);
        Assert.NotNull(survivor.Lease);
        Assert.Null(survivor.TerminalAt);
    }

    [Fact]
    public async Task Monolith_v1_review_claim_replaces_a_stale_card_integration_branch()
    {
        const string reviewRunnerId = "review-runner-stale-branch";
        const string reviewInstance = "review-stale-branch-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Stale integration branch", "Build and verify.");
        // AGT-2220 shape: the card still records the pre-30.07. integration line
        // while develop is the project's working branch. A merge-base against
        // main is an ancient commit the baseline commands no longer run on.
        SetCardIntegrationBranch(TaskStates.AutoReview, "refs/heads/main");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        // The project truth the stale card must yield to: the configured
        // integration branch (blank would mean the checkout's origin/HEAD,
        // and this fixture has no checkout).
        factory.Services.GetRequiredService<ProjectSettingsService>()
            .SetIntegrationBranch(ProjectName, "develop");
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        var claim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);

        Assert.Equal("claimed", claim.Status);
        Assert.Equal("refs/heads/develop", claim.Subject!.Plan.IntegrationRef);
        Assert.Equal("refs/heads/develop", ReadCardIntegrationBranch(TaskStates.AutoReview));
        var corrected = Assert.Single(
            ReadTimeline(TaskStates.AutoReview),
            entry => entry.GetProperty("kind").GetString() == "integration_branch_corrected");
        var details = corrected.GetProperty("details");
        Assert.Equal("main", details.GetProperty("previousBranch").GetString());
        Assert.Equal("refs/heads/develop", details.GetProperty("integrationRef").GetString());
    }

    [Fact]
    public async Task Review_scheduler_creates_a_missing_attempt_once_after_timeout()
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        const string repositoryUrl = "https://example.invalid/agent-studio.git";
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(repositoryUrl)!;
        SeedTask(
            TaskStates.AutoReview,
            TaskKey,
            "Missing review attempt",
            "Build and verify.",
            enteredLaneAt: DateTime.UtcNow.AddHours(-2));

        // The test drives the recovery tick after the same index publication the hosted scheduler awaits.
        using var parent = BuildFactory();
        using var factory = parent.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Startup:HostedServices", "false");
            builder.UseSetting("Startup:RepairSweeps", "false");
        });
        await factory.Services.GetRequiredService<TaskScannerService>().WaitForFirstPublicationAsync(CancellationToken.None);

        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var run = authority.AcquireRun(
            TaskKey, repositoryId, null, RunnerId, "coding-host", 120, "missing-review-run").RunAttempt!;
        var envelope = new Contract.ImmutableResultEnvelope(
            repositoryId,
            run.AttemptId,
            "4136f00d4136f00d4136f00d4136f00d4136f00d",
            resultSha,
            "refs/heads/agent-studio/results/missing-review",
            null,
            new string('a', 64),
            RepositoryUrl: repositoryUrl);
        Assert.True(authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "missing-review-complete"),
            Outcome = "done",
            ResultSha = resultSha,
            ResultEnvelope = envelope,
        }).Accepted);
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();

        Assert.Equal(1, scheduler.RunOnce());
        Assert.Equal(AttemptLifecycleState.Pending,
            authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!.State);
        Assert.Equal(0, scheduler.RunOnce());
        Assert.Single(authority.GetTaskProjection(TaskKey).ReviewAttempts);
    }

    [Fact]
    public async Task Target_merge_conflict_settles_without_retry_and_queues_the_integration_round()
    {
        const string reviewRunnerId = "review-runner-target-conflict";
        const string reviewInstance = "review-target-conflict:4243";
        const string frozenIntegrationBranch = "release/next";
        var clock = new FakeTimeProvider(WallClockNow());
        SeedTask(TaskStates.AutoReview, TaskKey, "Target merge conflict", "Build and verify.", publicKey: TaskKey);
        using var factory = BuildFactory(authorityNow: () => clock.GetUtcNow().UtcDateTime, clock: clock).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                var hosted = services.Single(item => item.ImplementationType == typeof(RemoteReviewSettlementReconciler));
                services.Remove(hosted);
                services.AddSingleton<RemoteReviewSettlementReconciler>();
            }));
        using var http = factory.CreateClient();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var review = SeedReviewAttempt(factory.Services, includeResultEnvelope: true,
            plan: new Contract.ReviewPlanDto([], [], IntegrationRef: "refs/heads/" + frozenIntegrationBranch));
        var envelope = Assert.IsType<Contract.ImmutableResultEnvelope>(authority.GetRun(review.SourceRunAttemptId)?.ResultEnvelope);
        ReviewSubjectStore.Write(task.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = TaskKey,
            Project = ProjectName,
            RunAttemptId = review.SourceRunAttemptId,
            AttemptChainId = review.SourceRunAttemptId,
            ResultSha = review.Subject.ExpectedResultSha,
            ImmutableResultRef = envelope.ImmutableRemoteRef,
            CompletedAtUtc = clock.GetUtcNow(),
        });
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var client = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);
        var conflict = new Contract.ReviewTargetMergeConflictDto(new string('9', 40), ["src/overlap.cs", " "]);
        var report = InfrastructureReport(claim, reviewRunnerId, reviewInstance, "review-target-merge-conflict");
        report = report with
        {
            Outcome = Contract.ReviewOutcomeKinds.DeliveryMergeConflict,
            FailureClassification = null,
            Summary = conflict.Summary(),
            Workspace = report.Workspace with
            {
                IntegrationRef = "refs/heads/" + frozenIntegrationBranch,
                IntegrationTipSha = conflict.IntegrationTipSha,
            },
            TargetMergeConflict = conflict,
        };

        var response = await client.ReportReviewAsync(review.AttemptId, report, CancellationToken.None);
        Assert.Equal(Contract.ReviewOutcomeKinds.DeliveryMergeConflict, response.Outcome);
        Assert.False(response.RetryScheduled);
        var replay = await client.ReportReviewAsync(review.AttemptId, report, CancellationToken.None);
        Assert.Equal(response.ReportSha256, replay.ReportSha256);
        Assert.False(replay.RetryScheduled);
        Assert.False(authority.HasScheduledReviewInfrastructureRetry(review.AttemptId));
        Assert.Single(authority.GetTaskProjection(TaskKey).ReviewAttempts);
        Assert.True(authority.IsReviewedDeliveryCurrent(review.AttemptId));

        var ledger = await http.GetFromJsonAsync<JsonElement>(
            $"/api/tasks/{TaskKey}/timeline?watchPath={Uri.EscapeDataString(_watchPath)}");
        var conflictRow = Assert.Single(ledger.EnumerateArray(), row => row.GetProperty("kind").GetString()
            == TimelineEventKinds.ReviewTargetMergeConflict);
        Assert.Equal(conflict.Summary(), conflictRow.GetProperty("summary").GetString());

        var reconciler = factory.Services.GetRequiredService<RemoteReviewSettlementReconciler>();
        var status = reconciler.Reconcile(task);
        var ready = scanner.FindJob(TaskKey, _watchPath)!;
        Assert.True(ready.State == TaskStates.Ready, $"Reconciliation {status}, card lane {ready.State}.");
        reconciler.Reconcile(ready);
        var queued = Assert.Single(ReadTimeline(TaskStates.Ready), row => row.GetProperty("kind").GetString()
            == TimelineEventKinds.IntegrationRecoveryQueued);
        var details = queued.GetProperty("details");
        Assert.Equal(conflict.IntegrationTipSha, details.GetProperty("integrationTipSha").GetString());
        Assert.Equal(frozenIntegrationBranch, details.GetProperty("integrationBranch").GetString());
        Assert.Equal(string.Join(", ", conflict.Files), details.GetProperty("conflictedFiles").GetString());
        Assert.Contains("src/overlap.cs", queued.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task Card_timeline_explains_legacy_target_merge_conflicts_from_settled_reports()
    {
        const string reviewRunnerId = "review-runner-legacy-conflict";
        const string reviewInstance = "review-legacy-conflict:4243";
        var integrationTip = new string('9', 40);
        var clock = new FakeTimeProvider(WallClockNow());
        SeedTask(TaskStates.AutoReview, TaskKey, "Legacy target merge conflict", "Build and verify.");
        using var factory = BuildFactory(authorityNow: () => clock.GetUtcNow().UtcDateTime, clock: clock);
        using var http = factory.CreateClient();
        var review = SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var client = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);
        var report = InfrastructureReport(claim, reviewRunnerId, reviewInstance, "legacy-target-merge-conflict",
            "BaselineUnavailable", $"Target merge could not be measured: Auto-merging src/old.cs\n"
            + "CONFLICT (add/add): Merge conflict in src/old.cs\nAutomatic merge failed; fix conflicts.\n"
            + $" [review-diagnosis base={integrationTip}; ref=refs/heads/develop; step=verify-1]");
        Assert.Equal("ReviewInfra", (await client.ReportReviewAsync(review.AttemptId, report, CancellationToken.None)).Outcome);

        var ledger = await http.GetFromJsonAsync<JsonElement>(
            $"/api/tasks/{TaskKey}/timeline?watchPath={Uri.EscapeDataString(_watchPath)}");
        var conflict = Assert.Single(ledger.EnumerateArray(), row => row.GetProperty("kind").GetString()
            == TimelineEventKinds.ReviewTargetMergeConflict);
        Assert.Equal(review.AttemptId, conflict.GetProperty("runId").GetString());
        Assert.Equal(new Contract.ReviewTargetMergeConflictDto(integrationTip, ["src/old.cs"]).Summary(),
            conflict.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task Monolith_v1_review_plane_names_a_repeated_baseline_failure_on_the_card()
    {
        const string reviewRunnerId = "review-runner-repeat-diagnosis";
        const string reviewInstance = "review-repeat-host:4243";
        const string baselineSha = "b649ff8dab649ff8dab649ff8dab649ff8dab649f";
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated baseline failure", "Build and verify.");

        var now = DateTime.UtcNow;
        using var factory = BuildFactory(authorityNow: () => now);
        using var http = factory.CreateClient();
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        // Two attempts, one identical infrastructure cause - the AGT-2220 loop
        // that previously left only a classification behind.
        for (var attemptNumber = 1; attemptNumber <= 2; attemptNumber++)
        {
            var claim = await reviewClient.ClaimReviewAsync(
                new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
                CancellationToken.None);
            Assert.Equal("claimed", claim.Status);
            var report = await reviewClient.ReportReviewAsync(
                claim.Attempt!.AttemptId,
                InfrastructureReport(
                    claim,
                    reviewRunnerId,
                    reviewInstance,
                    $"review-baseline-{attemptNumber}",
                    "BaselineUnavailable",
                    Contract.ReviewInfrastructureDiagnosis.Append(
                        "Baseline command 'verify-2' did not complete normally.",
                        [
                            new(Contract.ReviewInfrastructureDiagnosis.BaseKey, baselineSha),
                            new(Contract.ReviewInfrastructureDiagnosis.RefKey, "refs/heads/develop"),
                            new(Contract.ReviewInfrastructureDiagnosis.StepKey, "verify-2"),
                            new(Contract.ReviewInfrastructureDiagnosis.CommandKey, "sh -lc dotnet test"),
                        ])),
                CancellationToken.None);
            Assert.True(report.RetryScheduled);

            // The successor is not minted in the same instant as the report
            // (AGT-2841's bounded backoff); advance the fake clock past the
            // scheduled delay and drive the scheduler's tick explicitly so the
            // next claim in this loop has something to pick up.
            now = now.AddMinutes(10);
            scheduler.RunOnce();
        }

        var diagnosed = Assert.Single(
            ReadTimeline(TaskStates.AutoReview),
            entry => entry.GetProperty("kind").GetString()
                     == "review_infrastructure_repeat_diagnosed");
        var details = diagnosed.GetProperty("details");
        Assert.Equal("BaselineUnavailable", details.GetProperty("classification").GetString());
        Assert.Equal("2", details.GetProperty("repeatCount").GetString());
        Assert.Equal(baselineSha, details.GetProperty("baselineSha").GetString());
        Assert.Equal("refs/heads/develop", details.GetProperty("integrationRef").GetString());
        Assert.Equal("verify-2", details.GetProperty("step").GetString());
        Assert.Equal("sh -lc dotnet test", details.GetProperty("command").GetString());
        Assert.Contains(
            baselineSha,
            diagnosed.GetProperty("summary").GetString(),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-2836 reproduction (15.09.2026 16:56): a fake aspect model call times
    /// out, the review plane reports ReviewInfra/AspectTimeout, and the card
    /// must not need an operator move to get a new attempt. This asserts the
    /// full acceptance shape end to end: the report response schedules a
    /// retry instead of minting it inline, the card timeline names the retry
    /// number, the budget, and the reason, no successor exists before the
    /// backoff elapses, and once it does the successor reuses the exact same
    /// immutable delivery subject while rebuilding the commands from current
    /// project settings for every infrastructure classification.
    /// </summary>
    [Theory]
    [InlineData("AspectTimeout")]
    [InlineData("PreparationFailed")]
    [InlineData("BaselineUnavailable")]
    [InlineData("CommandStalled")]
    public async Task Monolith_v1_review_plane_rebuilds_the_retry_plan_from_current_settings(
        string classification)
    {
        const string reviewRunnerId = "review-runner-aspect-timeout";
        const string reviewInstance = "review-aspect-timeout-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Fake aspect timeout", "Build and verify.");

        // A fixed clock rather than the 16:56 AGT-2836 incident time: the report
        // endpoint checks lease expiry against the real wall clock (not the
        // injected authority clock), so the fake "now" must track real time.
        var now = DateTime.UtcNow;
        using var factory = BuildFactory(authorityNow: () => now);
        using var http = factory.CreateClient();
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        var claim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        var failedAttemptId = claim.Attempt!.AttemptId;
        var subjectId = claim.Subject!.SubjectId;

        var report = await reviewClient.ReportReviewAsync(
            failedAttemptId,
            InfrastructureReport(
                claim,
                reviewRunnerId,
                reviewInstance,
                "review-aspect-timeout-1",
                classification,
                "Review aspect 'aspect-code-quality' was killed on its timeout, not its toolchain."),
            CancellationToken.None);

        Assert.True(report.RetryScheduled);
        Assert.Equal(TaskStates.AutoReview, report.TaskState);

        var scheduled = Assert.Single(
            ReadTimeline(TaskStates.AutoReview),
            entry => entry.GetProperty("kind").GetString() == "review_infrastructure_retry_scheduled");
        Assert.Equal(
            failedAttemptId,
            scheduled.GetProperty("details").GetProperty("attemptId").GetString());
        Assert.Equal("1", scheduled.GetProperty("details").GetProperty("retryNumber").GetString());
        Assert.Equal(
            AttemptAuthorityService.ReviewInfrastructureRetryBudget.ToString(
                System.Globalization.CultureInfo.InvariantCulture),
            scheduled.GetProperty("details").GetProperty("retryBudget").GetString());
        var summary = scheduled.GetProperty("summary").GetString()!;
        Assert.Contains("review infrastructure retry 1/2 scheduled in 1m", summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(classification, summary, StringComparison.Ordinal);
        Assert.Contains("killed on its timeout", summary, StringComparison.Ordinal);

        // No successor exists yet: the card would still sit unattended without
        // an operator move if the backoff had not elapsed.
        Assert.Equal(AttemptWriteStatus.NotFound, authority.ClaimNextReview("r", "h", "i", 60).Status);

        // A moment before the 1-minute backoff: still nothing due.
        now = now.AddSeconds(59);
        Assert.Equal(0, scheduler.RunOnce());

        // A changed model route must reach the very next attempt for every
        // infrastructure classification, including a withdrawn model.
        factory.Services.GetRequiredService<ProjectSettingsService>().SetPipelineStep(
            ProjectName, "aspect-code-quality", new PipelineStepSetting { Model = "review-model-updated" });
        // Past the backoff: the scheduler mints the successor on its own.
        now = now.AddSeconds(2);
        Assert.Equal(1, scheduler.RunOnce());

        var projection = authority.GetTaskProjection(TaskKey);
        var successor = projection.CurrentReviewAttempt!;
        Assert.NotEqual(failedAttemptId, successor.AttemptId);
        Assert.Equal(failedAttemptId, successor.SourceReviewAttemptId);
        Assert.Equal(subjectId, successor.Subject.SubjectId);
        Assert.Equal(claim.Subject.ExpectedResultSha, successor.Subject.ExpectedResultSha);
        Assert.Equal(AttemptLifecycleState.Pending, successor.State);
        Assert.Contains(successor.Subject.Plan!.Commands, command =>
            command.StepId == "aspect-code-quality" && command.Model == "review-model-updated");
        // The fresh plan still names the failed ReviewInfra attempt for wire
        // compatibility; candidate results are reused only from receipts (AGT-4753).
        Assert.Equal([failedAttemptId], successor.Subject.Plan.VerifyReuseFromAttemptIds);

        Assert.Empty(factory.Services.GetRequiredService<CauseBreakerService>().List(openOnly: true));
    }

    private void SetCardIntegrationBranch(string state, string integrationBranch)
    {
        var path = Path.Combine(_watchPath, state, TaskKey, "task.json");
        var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            File.ReadAllText(path))!;
        fields["integrationBranch"] = JsonSerializer.SerializeToElement(integrationBranch);
        File.WriteAllText(path, JsonSerializer.Serialize(fields));
    }

    private string? ReadCardIntegrationBranch(string state)
    {
        var path = Path.Combine(_watchPath, state, TaskKey, "task.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.TryGetProperty("integrationBranch", out var value)
            ? value.GetString()
            : null;
    }

    private List<JsonElement> ReadTimeline(string state)
    {
        var path = Path.Combine(_watchPath, state, TaskKey, "logs", "timeline.jsonl");
        return ReadTimelineAt(path);
    }

    private static List<JsonElement> ReadTimelineAt(string jobFolderOrTimelinePath)
    {
        var path = jobFolderOrTimelinePath.EndsWith("timeline.jsonl", StringComparison.OrdinalIgnoreCase)
            ? jobFolderOrTimelinePath
            : Path.Combine(jobFolderOrTimelinePath, "logs", "timeline.jsonl");
        if (!File.Exists(path)) return [];
        return File.ReadAllLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
    }

    [Fact]
    public async Task Cause_breaker_disable_endpoint_closes_open_records_before_reenable()
    {
        var clock = new FakeTimeProvider();
        const string nextTaskKey = "AGT-RUNNER-E2E-NEXT";
        SeedTask(TaskStates.AutoReview, TaskKey, "First affected review", "Build and verify.");
        SeedTask(TaskStates.AutoReview, nextTaskKey, "Pending affected review", "Build and verify.");
        // The intervention service creates the cause card in flat storage.
        // Seed both affected cards there too, so the scanner keeps them in
        // its snapshot after the cause card is created.
        Directory.CreateDirectory(TaskStorageLayout.BucketDir(_watchPath, 0));
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey),
            TaskStorageLayout.JobDir(_watchPath, 0, TaskKey));
        var nextTaskFolder = TaskStorageLayout.JobDir(_watchPath, 0, nextTaskKey);
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, nextTaskKey), nextTaskFolder);
        using var factory = BuildFactory(clock: clock);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, taskKey: nextTaskKey);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var next = Assert.IsType<TaskInfo>(scanner.FindJob(nextTaskKey, _watchPath));
        Assert.Equal(TaskStates.AutoReview, next.State);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var first = scanner.FindJob(TaskKey, _watchPath)!;
        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            evidence.StderrTail, 127, "tool:npm");
        for (var number = 1; number <= 3; number++)
            breaker.Observe(first, TaskKey, $"rva-{number}", fingerprint, evidence, evidence.StderrTail);
        Assert.Equal(first.ProjectName, next.ProjectName);
        Assert.NotNull(scanner.FindJob(nextTaskKey, _watchPath));

        var disabled = await http.PutAsJsonAsync($"/api/projects/{Uri.EscapeDataString(ProjectName)}/cause-breaker",
            new { enabled = false, attemptThreshold = 3, cardThreshold = 2, windowHours = 24 });
        disabled.EnsureSuccessStatusCode();
        Assert.Empty(breaker.List(openOnly: true));
        Assert.Equal("disabled", Assert.Single(breaker.List()).CloseReason);
        Assert.DoesNotContain(nextTaskKey, breaker.HoldPendingReviews());
        Assert.Null(CauseWaitMarker.TryRead(nextTaskFolder));

        var enabled = await http.PutAsJsonAsync($"/api/projects/{Uri.EscapeDataString(ProjectName)}/cause-breaker",
            new { enabled = true, attemptThreshold = 3, cardThreshold = 2, windowHours = 24 });
        enabled.EnsureSuccessStatusCode();
        Assert.True(breaker.IsEnabled(ProjectName));
        Assert.Empty(breaker.List(openOnly: true));
        Assert.DoesNotContain(nextTaskKey, breaker.HoldPendingReviews());
        Assert.Null(CauseWaitMarker.TryRead(nextTaskFolder));
    }

    [Fact]
    public void Cause_breaker_rechecks_pending_review_when_another_project_observes_the_open_cause()
    {
        const string otherProjectName = "other-project";
        const string otherFailingKey = "OTH-FAILING";
        const string otherPendingKey = "OTH-PENDING";
        var otherWatchPath = Path.Combine(_workspace, "projects", otherProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(otherWatchPath, state));
        SeedTask(TaskStates.AutoReview, TaskKey, "First affected review", "Build and verify.");
        SeedTask(TaskStates.AutoReview, otherFailingKey, "Failing review elsewhere", "Build and verify.",
            watchPath: otherWatchPath);
        SeedTask(TaskStates.AutoReview, otherPendingKey, "Pending review elsewhere", "Build and verify.",
            watchPath: otherWatchPath, order: 2);
        // Flat storage keeps the cards in the scanner snapshot after the
        // intervention service creates the cause card.
        foreach (var (watchPath, key) in new[]
                 { (_watchPath, TaskKey), (otherWatchPath, otherFailingKey), (otherWatchPath, otherPendingKey) })
        {
            Directory.CreateDirectory(TaskStorageLayout.BucketDir(watchPath, 0));
            Directory.Move(Path.Combine(watchPath, TaskStates.AutoReview, key),
                TaskStorageLayout.JobDir(watchPath, 0, key));
        }
        var pendingFolder = TaskStorageLayout.JobDir(otherWatchPath, 0, otherPendingKey);
        using var factory = BuildFactory(
            additionalProjectName: otherProjectName,
            additionalWatchPath: otherWatchPath);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, taskKey: otherPendingKey);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var first = scanner.FindJob(TaskKey, _watchPath)!;
        var otherFailing = scanner.FindJob(otherFailingKey, otherWatchPath)!;
        Assert.Equal(otherProjectName, otherFailing.ProjectName);
        var fingerprint = OpenPreparationBreaker(breaker, first);

        // The tool-level cause has only been seen in the first project: the
        // other project's pending review is checked, cached and admitted.
        Assert.DoesNotContain(otherPendingKey, breaker.HoldPendingReviews());
        Assert.Null(CauseWaitMarker.TryRead(pendingFolder));

        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        Assert.Equal(CauseBreakerAction.Wait, breaker.Observe(otherFailing, otherFailingKey, "rva-other-1",
            fingerprint, evidence, evidence.StderrTail).Decision.Action);

        // The same cause now applies to the other project; the cached pending
        // attempt must be reconsidered instead of running into it.
        Assert.Contains(otherPendingKey, breaker.HoldPendingReviews());
        Assert.NotNull(CauseWaitMarker.TryRead(pendingFolder));
    }

    [Fact]
    public void Cause_breaker_rechecks_pending_review_when_a_project_known_only_to_a_closed_fingerprint_meets_the_open_cause()
    {
        const string otherProjectName = "other-project";
        const string otherFailingKey = "OTH-FAILING";
        const string otherPendingKey = "OTH-PENDING";
        var otherWatchPath = Path.Combine(_workspace, "projects", otherProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(otherWatchPath, state));
        SeedTask(TaskStates.AutoReview, TaskKey, "First affected review", "Build and verify.");
        SeedTask(TaskStates.AutoReview, otherFailingKey, "Failing review elsewhere", "Build and verify.",
            watchPath: otherWatchPath);
        SeedTask(TaskStates.AutoReview, otherPendingKey, "Pending review elsewhere", "Build and verify.",
            watchPath: otherWatchPath, order: 2);
        foreach (var (watchPath, key) in new[]
                 { (_watchPath, TaskKey), (otherWatchPath, otherFailingKey), (otherWatchPath, otherPendingKey) })
        {
            Directory.CreateDirectory(TaskStorageLayout.BucketDir(watchPath, 0));
            Directory.Move(Path.Combine(watchPath, TaskStates.AutoReview, key),
                TaskStorageLayout.JobDir(watchPath, 0, key));
        }
        var pendingFolder = TaskStorageLayout.JobDir(otherWatchPath, 0, otherPendingKey);
        using var factory = BuildFactory(
            additionalProjectName: otherProjectName,
            additionalWatchPath: otherWatchPath);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, taskKey: otherPendingKey);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var first = scanner.FindJob(TaskKey, _watchPath)!;
        var otherFailing = scanner.FindJob(otherFailingKey, otherWatchPath)!;

        // The other project is already known to the breaker store through a
        // different, still closed fingerprint.
        var dotnetEvidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "dotnet restore: command not found");
        var dotnetFingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            dotnetEvidence.StderrTail, 127, "tool:dotnet");
        Assert.Equal(CauseBreakerAction.Retry, breaker.Observe(otherFailing, otherFailingKey, "rva-other-dotnet",
            dotnetFingerprint, dotnetEvidence, dotnetEvidence.StderrTail).Decision.Action);
        var fingerprint = OpenPreparationBreaker(breaker, first);

        Assert.DoesNotContain(otherPendingKey, breaker.HoldPendingReviews());
        Assert.Null(CauseWaitMarker.TryRead(pendingFolder));

        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        Assert.Equal(CauseBreakerAction.Wait, breaker.Observe(otherFailing, otherFailingKey, "rva-other-npm",
            fingerprint, evidence, evidence.StderrTail).Decision.Action);
        // This project's first observation of the open npm cause adds it to
        // the observed projects. The stamp changes and revokes cached admission.
        Assert.Contains(otherPendingKey, breaker.HoldPendingReviews());
        Assert.NotNull(CauseWaitMarker.TryRead(pendingFolder));
        Assert.Contains(otherPendingKey, breaker.HoldPendingReviews());
    }

    [Fact]
    public void Cause_breaker_rechecks_pending_review_whose_card_reaches_auto_review_after_the_check()
    {
        const string nextTaskKey = "AGT-RUNNER-E2E-NEXT";
        SeedTask(TaskStates.AutoReview, TaskKey, "First affected review", "Build and verify.");
        SeedTask(TaskStates.Ready, nextTaskKey, "Card not yet moved to review", "Build and verify.");
        Directory.CreateDirectory(TaskStorageLayout.BucketDir(_watchPath, 0));
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey),
            TaskStorageLayout.JobDir(_watchPath, 0, TaskKey));
        var nextTaskFolder = TaskStorageLayout.JobDir(_watchPath, 0, nextTaskKey);
        Directory.Move(Path.Combine(_watchPath, TaskStates.Ready, nextTaskKey), nextTaskFolder);
        using var factory = BuildFactory();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, taskKey: nextTaskKey);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        OpenPreparationBreaker(breaker, scanner.FindJob(TaskKey, _watchPath)!);
        Assert.Equal(TaskStates.Ready, scanner.FindJob(nextTaskKey, _watchPath)!.State);

        // The attempt is minted before the board shows the lane move: not
        // held yet, and not settled either.
        Assert.DoesNotContain(nextTaskKey, breaker.HoldPendingReviews());
        Assert.Null(CauseWaitMarker.TryRead(nextTaskFolder));

        var taskJson = JsonNode.Parse(File.ReadAllText(Path.Combine(nextTaskFolder, "task.json")))!;
        taskJson["state"] = TaskStates.AutoReview;
        File.WriteAllText(Path.Combine(nextTaskFolder, "task.json"), taskJson.ToJsonString());
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        Assert.Equal(TaskStates.AutoReview, scanner.FindJob(nextTaskKey, _watchPath)!.State);

        Assert.Contains(nextTaskKey, breaker.HoldPendingReviews());
        Assert.NotNull(CauseWaitMarker.TryRead(nextTaskFolder));
    }

    [Fact]
    public void Cause_breaker_opens_once_parks_claims_and_closes_on_green_probe()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        using var factory = BuildFactory();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var lifecycle = factory.Services.GetRequiredService<ReviewAttemptTaskLifecycleService>();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var firstClaim = authority.ClaimNextReview("review-worker", "review-host", "review-instance", 120);
        var firstReview = Assert.IsType<ReviewAttemptDto>(firstClaim.ReviewAttempt);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(firstReview.AttemptId, firstReview.LastFence,
                firstReview.AuthorityEpoch, "seed-infrastructure-failure"),
            firstReview.Subject.ExpectedResultSha, ReviewTerminalOutcome.InfrastructureFailure,
            "PreparationFailed", "npm ci: command not found")).Status);
        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found", EvidencePointers: ["logs/review-1.json"]);
        var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            "npm ci: command not found", 127, "tool:npm");

        Assert.Equal(CauseBreakerAction.Retry,
            breaker.Observe(task, TaskKey, "rva-1", fingerprint,
                evidence with { EvidencePointers = ["logs/review-1.json"] }, evidence.StderrTail).Decision.Action);
        Assert.Equal(1, breaker.Observe(task, TaskKey, "rva-1", fingerprint, evidence,
            evidence.StderrTail).Decision.Attempts);
        Assert.Equal(CauseBreakerAction.Retry,
            breaker.Observe(task, TaskKey, "rva-2", fingerprint,
                evidence with { EvidencePointers = ["logs/review-2.json"] }, evidence.StderrTail).Decision.Action);
        var opened = breaker.Observe(task, TaskKey, "rva-3", fingerprint,
            evidence with { EvidencePointers = ["logs/review-3.json"] }, evidence.StderrTail);
        Assert.Equal(CauseBreakerAction.Open, opened.Decision.Action);
        Assert.True(opened.Parked);
        Assert.Equal(3, opened.Intervention!.Intervention.EvidencePointers.Count);
        Assert.NotNull(CauseWaitMarker.TryRead(task.FolderPath));
        Assert.Equal(1, opened.Breaker.Opens);
        Assert.NotNull(scanner.FindJob(opened.Breaker.CauseTaskId!, opened.Breaker.CauseWatchPath));

        var waitingEvents = ReadTimeline(TaskStates.AutoReview).Count(entry =>
            entry.GetProperty("kind").GetString() == TimelineEventKinds.CauseBreakerWaiting);
        Assert.Equal(CauseBreakerAction.Wait,
            breaker.Observe(task, TaskKey, "rva-4", fingerprint, evidence, evidence.StderrTail).Decision.Action);
        Assert.Equal(waitingEvents, ReadTimeline(TaskStates.AutoReview).Count(entry =>
            entry.GetProperty("kind").GetString() == TimelineEventKinds.CauseBreakerWaiting));
        Assert.Equal(opened.Breaker.CauseTaskId, Assert.Single(breaker.List()).CauseTaskId);

        var held = breaker.HoldPendingReviews();
        Assert.Contains(TaskKey, held);
        Assert.Equal(AttemptWriteStatus.NotFound,
            lifecycle.ClaimNextReview("executor", "host", "host:1", 120, heldTaskKeys: held).Status);
        Assert.Null(breaker.ObserveGreen(TaskKey, firstReview.AttemptId));
        Assert.True(Assert.Single(breaker.List()).IsOpen);
        Assert.True(Directory.Exists(task.FolderPath));
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure,
            authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.Outcome);
        var waiting = Assert.Single(Assert.Single(breaker.List(openOnly: true)).Waiting);
        var rescanned = scanner.ScanJobFolder(waiting.FolderPath!,
            new WatchPathEntry { Name = task.ProjectName, Path = waiting.WatchPath! },
            TaskStates.AutoReview);
        Assert.NotNull(rescanned);
        Assert.Equal(TaskStates.AutoReview, rescanned.State);

        var probe = breaker.RequestProbe(fingerprint.Value)!;
        Assert.Equal(TaskKey, probe.ProbeTaskKey);
        Assert.False(string.IsNullOrWhiteSpace(probe.ProbeAttemptId));
        Assert.Equal("running", Assert.Single(breaker.List(openOnly: true)).ProbeState);
        Assert.NotEqual(firstReview.AttemptId, probe.ProbeAttemptId);
        Assert.Null(breaker.ObserveGreen(TaskKey, "unrelated-passing-attempt"));
        Assert.True(Assert.Single(breaker.List()).IsOpen);
        Assert.NotNull(CauseWaitMarker.TryRead(task.FolderPath));

        // A product-red probe must free its reservation and return to the
        // visible wait. Its successor is a new review of the same subject,
        // since product failures are not infrastructure retry predecessors.
        var claimedProbe = authority.ClaimNextReview("review-worker", "review-host", "review-instance", 120);
        var firstProbeReview = Assert.IsType<ReviewAttemptDto>(claimedProbe.ReviewAttempt);
        Assert.Equal(probe.ProbeAttemptId, firstProbeReview.AttemptId);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(firstProbeReview.AttemptId, firstProbeReview.LastFence,
                firstProbeReview.AuthorityEpoch, "product-red-probe"),
            firstProbeReview.Subject.ExpectedResultSha, ReviewTerminalOutcome.ProductFailure,
            null, "product finding")).Status);
        Assert.False(breaker.ObserveProbeFailure(task, TaskKey, firstReview.AttemptId, "ProductFailure"));
        Assert.True(breaker.ObserveProbeFailure(task, TaskKey, firstProbeReview.AttemptId, "ProductFailure"));
        Assert.Null(Assert.Single(breaker.List()).ProbeAttemptId);
        Assert.False(CauseWaitMarker.TryRead(task.FolderPath)!.Probe);
        Assert.True(Assert.Single(breaker.List()).IsOpen);

        var secondProbe = breaker.RequestProbe(fingerprint.Value)!;
        Assert.NotEqual(firstProbeReview.AttemptId, secondProbe.ProbeAttemptId);
        var claimedSecondProbe = authority.ClaimNextReview("review-worker", "review-host", "review-instance", 120);
        var secondProbeReview = Assert.IsType<ReviewAttemptDto>(claimedSecondProbe.ReviewAttempt);
        Assert.Equal(secondProbe.ProbeAttemptId, secondProbeReview.AttemptId);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(secondProbeReview.AttemptId, secondProbeReview.LastFence,
                secondProbeReview.AuthorityEpoch, "excluded-infrastructure-probe"),
            secondProbeReview.Subject.ExpectedResultSha, ReviewTerminalOutcome.InfrastructureFailure,
            "AspectTimeout", "malformed aspect exhausted")).Status);
        Assert.True(breaker.ObserveProbeFailure(task, TaskKey, secondProbeReview.AttemptId, "ReviewInfra"));
        Assert.False(CauseWaitMarker.TryRead(task.FolderPath)!.Probe);
        var thirdProbe = breaker.RequestProbe(fingerprint.Value)!;
        Assert.NotEqual(secondProbeReview.AttemptId, thirdProbe.ProbeAttemptId);
        Assert.Null(breaker.ObserveGreen(TaskKey, secondProbeReview.AttemptId));
        var claimedThirdProbe = authority.ClaimNextReview("review-worker", "review-host", "review-instance", 120);
        var thirdProbeReview = Assert.IsType<ReviewAttemptDto>(claimedThirdProbe.ReviewAttempt);
        Assert.Equal(thirdProbe.ProbeAttemptId, thirdProbeReview.AttemptId);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(thirdProbeReview.AttemptId, thirdProbeReview.LastFence,
                thirdProbeReview.AuthorityEpoch, "green-probe"),
            thirdProbeReview.Subject.ExpectedResultSha, ReviewTerminalOutcome.Pass,
            null, "probe passed")).Status);
        Assert.Equal("passed", Assert.Single(breaker.List(openOnly: true)).ProbeState);
        Assert.NotNull(breaker.ObserveGreen(TaskKey, thirdProbe.ProbeAttemptId!));
        Assert.Null(breaker.ObserveGreen(TaskKey, thirdProbe.ProbeAttemptId!));
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
        Assert.False(Assert.Single(breaker.List()).IsOpen);
    }

    [Fact]
    public async Task Cause_breaker_report_endpoint_closes_a_passing_probe_even_if_delivery_stalls()
    {
        var clock = new FakeTimeProvider();
        SeedTask(TaskStates.AutoReview, TaskKey, "Probe report", "Build and verify.");
        Directory.CreateDirectory(TaskStorageLayout.BucketDir(_watchPath, 0));
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey),
            TaskStorageLayout.JobDir(_watchPath, 0, TaskKey));
        using var factory = BuildFactory(clock: clock);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            evidence.StderrTail, 127, "tool:npm");
        for (var number = 1; number <= 3; number++)
            breaker.Observe(task, TaskKey, $"report-rva-{number}", fingerprint,
                evidence, evidence.StderrTail);
        var probe = breaker.RequestProbe(fingerprint.Value)!;
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        var listed = await http.GetFromJsonAsync<List<CauseBreakerRecord>>(
            "/api/cause-breakers?openOnly=true");
        Assert.Equal("running", Assert.Single(listed!).ProbeState);

        const string executor = "probe-review-worker";
        const string instance = "probe-review-host:1";
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var claim = Assert.IsType<ReviewAttemptDto>(authority.ClaimNextReview(
            executor, "review-host", instance, 120).ReviewAttempt);
        Assert.Equal(probe.ProbeAttemptId, claim.AttemptId);
        var lease = Assert.IsType<AttemptLeaseDto>(claim.Lease);
        var isolation = authority.GetReviewLeaseIsolation(claim.AttemptId, lease.LeaseId)!;
        var report = new Contract.ReviewReportRequest(
            executor, instance, lease.LeaseId, claim.LastFence,
            "green-breaker-probe", "Pass", null, "Probe passed.",
            new Contract.ReviewWorkspaceProofDto(claim.Subject.RepositoryId,
                claim.Subject.ExpectedResultSha, claim.Subject.ExpectedResultSha,
                new string('a', 40), false, false, new string('c', 64),
                isolation.ResourceNamespace),
            new Contract.ReviewEnvironmentDto("review-host", executor, instance,
                "linux", "x64", "10.0", new Dictionary<string, string>(),
                new Dictionary<string, string>()),
            [], [], [new Contract.ReviewVerdictDto("build-tests", "pass", "Verified", "Probe passed.")],
            claim.AuthorityEpoch);
        var response = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{Uri.EscapeDataString(claim.AttemptId)}/report", report);
        Assert.True(authority.GetReview(claim.AttemptId)?.Outcome == ReviewTerminalOutcome.Pass,
            $"Report status {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");

        Assert.Empty(breaker.List(openOnly: true));
        Assert.Equal("probe-green", Assert.Single(breaker.List()).CloseReason);
        await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{Uri.EscapeDataString(claim.AttemptId)}/report", report);
        Assert.Empty(breaker.List(openOnly: true));
    }

    /// <summary>
    /// AGT-3617: the cause card's detail view reads its breaker by key, and
    /// "Re-check now" posts the probe without a body.
    /// </summary>
    [Fact]
    public async Task Cause_breaker_cause_view_and_bodiless_recheck_are_reachable_over_http()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated test report failure", "Build and verify.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var fingerprint = OpenPreparationBreaker(breaker, scanner.FindJob(TaskKey, _watchPath)!);
        var causeKey = Assert.Single(breaker.List(openOnly: true)).CauseKey!;

        var none = await http.GetFromJsonAsync<CauseBreakerForCauseResponse>("/api/cause-breakers/by-cause/NOPE-1");
        Assert.Null(none!.Breaker);
        var view = (await http.GetFromJsonAsync<CauseBreakerForCauseResponse>(
            $"/api/cause-breakers/by-cause/{Uri.EscapeDataString(causeKey)}"))!.Breaker!;
        Assert.Equal(fingerprint.Value, view.Fingerprint);
        Assert.Equal("review preparation fails", view.Summary);
        var held = Assert.Single(view.Held);
        Assert.Equal(TaskKey, held.TaskKey);
        Assert.True(held.RecheckFirst);

        var probe = await http.PostAsync($"/api/cause-breakers/{fingerprint.Value}/probe", content: null);
        Assert.True(probe.IsSuccessStatusCode, await probe.Content.ReadAsStringAsync());
        Assert.Equal(TaskKey, Assert.Single(breaker.List(openOnly: true)).ProbeTaskKey);
        Assert.Equal("running", (await http.GetFromJsonAsync<CauseBreakerForCauseResponse>(
            $"/api/cause-breakers/by-cause/{Uri.EscapeDataString(causeKey)}"))!.Breaker!.ProbeState);
    }

    /// <summary>
    /// AGT-3617: "Move to Accepted" on the intervention card was refused for a
    /// missing delivery brief and content verdict. The owner's plain move now
    /// completes it as a recorded decision, and the sweep releases the cards.
    /// </summary>
    [Fact]
    public async Task Owner_moving_the_intervention_card_to_accepted_records_the_decision_and_releases_the_hold()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated test report failure", "Build and verify.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        OpenPreparationBreaker(breaker, task);
        var opened = Assert.Single(breaker.List(openOnly: true));
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();

        var moved = await http.PostAsJsonAsync(
            $"/api/tasks/{Uri.EscapeDataString(opened.CauseTaskId!)}/move?watchPath={Uri.EscapeDataString(_watchPath)}",
            new MoveJobRequest { TargetState = TaskStates.Completed });

        Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync());
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        var cause = scanner.FindJob(opened.CauseTaskId!, opened.CauseWatchPath)!;
        Assert.Equal(TaskStates.Completed, cause.State);
        Assert.Equal(CompletionClaimBases.DeliverableWithoutCode, cause.CompletionClaim!.Basis);
        Assert.Equal(InterventionOwnerDecisionPolicy.RecordedReason, cause.CompletionClaim.Reason);
        Assert.Equal(1, breaker.Sweep());
        Assert.Equal("cause-integrated", Assert.Single(breaker.List()).CloseReason);
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
    }

    [Fact]
    public async Task Cause_breaker_evidence_projection_closes_a_passing_probe()
    {
        var clock = new FakeTimeProvider();
        SeedTask(TaskStates.AutoReview, TaskKey, "Evidence probe", "Build and verify.");
        using var factory = BuildFactory(clock: clock);
        var (breaker, task, review) = SettlePassingProbe(factory.Services, "green-evidence");
        var report = new Contract.ReviewReportRequest(
            "review-worker", "review-instance", "review-lease", review.LastFence,
            "green-evidence", "Pass", null, "Probe passed.",
            new Contract.ReviewWorkspaceProofDto(review.Subject.RepositoryId,
                review.Subject.ExpectedResultSha, review.TestedResultSha!,
                new string('a', 40), false, false, "workspace", "namespace"),
            new Contract.ReviewEnvironmentDto("review-host", "review-worker", "review-instance",
                "linux", "x64", "10.0", new Dictionary<string, string>(),
                new Dictionary<string, string>()),
            [], [], [], review.AuthorityEpoch);
        RemoteReviewSettlementJournal.Write(task.FolderPath, new RemoteReviewSettlementEntry
        {
            AttemptId = review.AttemptId,
            TaskKey = review.TaskKey,
            IdempotencyKey = report.IdempotencyKey,
            ReportSha256 = RemoteReviewSettlementJournal.Hash(report),
            Report = report,
            ReceivedAtUtc = clock.GetUtcNow().UtcDateTime,
            EvidenceComplete = true,
        });
        var worker = new RemoteReviewEvidenceProjectionWorker(
            factory.Services.GetRequiredService<RemoteReviewEvidenceProjectionQueue>(),
            factory.Services.GetRequiredService<TaskScannerService>(),
            factory.Services.GetRequiredService<AttemptAuthorityService>(),
            factory.Services.GetRequiredService<RemotePipelineReviewEvidenceProjector>(),
            NullLogger<RemoteReviewEvidenceProjectionWorker>.Instance, breaker);
        await worker.ProcessAsync(new RemoteReviewEvidenceProjectionRequest(
            review.AttemptId, review.TaskKey, review, report,
            RemoteReviewReportEvidence.EvidenceFileName(review.AttemptId),
            RemoteReviewSettlementJournal.Hash(report),
            clock.GetUtcNow().UtcDateTime, clock.GetUtcNow().UtcDateTime), CancellationToken.None);

        Assert.Empty(breaker.List(openOnly: true));
        Assert.Equal("probe-green", Assert.Single(breaker.List()).CloseReason);
    }

    [Fact]
    public async Task Cause_breaker_delivery_resume_closes_a_passing_probe_before_delivery_progress()
    {
        var clock = new FakeTimeProvider();
        SeedTask(TaskStates.AutoReview, TaskKey, "Resume probe", "Build and verify.");
        using var factory = BuildFactory(clock: clock);
        var (breaker, task, _) = SettlePassingProbe(factory.Services, "green-resume");

        await factory.Services.GetRequiredService<AutoReviewDeliveryResumeService>()
            .ResumeAsync(task, "probe-test");

        Assert.Empty(breaker.List(openOnly: true));
        Assert.Equal("probe-green", Assert.Single(breaker.List()).CloseReason);
    }

    [Fact]
    public void Cause_breaker_sweep_reconciles_an_already_passed_probe()
    {
        var clock = new FakeTimeProvider();
        SeedTask(TaskStates.AutoReview, TaskKey, "Previously passed probe", "Build and verify.");
        using var factory = BuildFactory(clock: clock);
        var (breaker, _, _) = SettlePassingProbe(factory.Services, "green-before-restart");

        Assert.Equal(1, breaker.Sweep());
        Assert.Empty(breaker.List(openOnly: true));
        Assert.Equal("probe-green", Assert.Single(breaker.List()).CloseReason);
        Assert.Equal(0, breaker.Sweep());
    }

    private (CauseBreakerService Breaker, TaskInfo Task, ReviewAttemptDto Review) SettlePassingProbe(
        IServiceProvider services, string idempotencyKey)
    {
        SeedReviewAttempt(services, includeResultEnvelope: true);
        var scanner = services.GetRequiredService<TaskScannerService>();
        var authority = services.GetRequiredService<AttemptAuthorityService>();
        var breaker = services.GetRequiredService<CauseBreakerService>();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            evidence.StderrTail, 127, "tool:npm");
        for (var number = 1; number <= 3; number++)
            breaker.Observe(task, TaskKey, $"settlement-rva-{number}", fingerprint,
                evidence, evidence.StderrTail);
        var probe = breaker.RequestProbe(fingerprint.Value)!;
        var claimed = authority.ClaimNextReview("review-worker", "review-host", "review-instance", 120);
        var review = Assert.IsType<ReviewAttemptDto>(claimed.ReviewAttempt);
        Assert.Equal(probe.ProbeAttemptId, review.AttemptId);
        var settled = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(review.AttemptId, review.LastFence,
                review.AuthorityEpoch, idempotencyKey),
            review.Subject.ExpectedResultSha, ReviewTerminalOutcome.Pass, null, "Probe passed."));
        Assert.Equal(AttemptWriteStatus.Accepted, settled.Status);
        Assert.Equal("passed", Assert.Single(breaker.List(openOnly: true)).ProbeState);
        return (breaker, task, settled.ReviewAttempt!);
    }

    [Fact]
    public void Cause_breaker_closes_when_its_cause_card_is_integrated()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        using var factory = BuildFactory();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            evidence.StderrTail, 127, "tool:npm");
        for (var number = 1; number <= 3; number++)
            breaker.Observe(task, TaskKey, $"rva-{number}", fingerprint, evidence, evidence.StderrTail);
        var opened = Assert.Single(breaker.List(openOnly: true));
        var cause = scanner.FindJob(opened.CauseTaskId!, opened.CauseWatchPath)!;
        var causeFile = Path.Combine(cause.FolderPath, "task.json");
        var causeJson = JsonNode.Parse(File.ReadAllText(causeFile))!;
        causeJson["state"] = TaskStates.Completed;
        File.WriteAllText(causeFile, causeJson.ToJsonString());
        var integratedFolder = Path.Combine(cause.WatchPath, TaskStates.Completed, Path.GetFileName(cause.FolderPath));
        Directory.Move(cause.FolderPath, integratedFolder);
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        Assert.Equal(TaskStates.Completed,
            scanner.FindJob(opened.CauseKey!, opened.CauseWatchPath)!.State);

        Assert.Equal(1, breaker.Sweep());
        Assert.False(Assert.Single(breaker.List()).IsOpen);
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
    }

    [Fact]
    public void Cause_breaker_keeps_wait_until_failed_successor_creation_can_be_retried()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        using var factory = BuildFactory(causeWaitReleaseFactory: services =>
            new FailOnceCauseWaitRelease(new SchedulerCauseWaitRelease(
                services.GetRequiredService<AttemptAuthorityService>(),
                services.GetRequiredService<ReviewInfrastructureRetryScheduler>(),
                services.GetRequiredService<ILogger<SchedulerCauseWaitRelease>>() )));
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var claim = authority.ClaimNextReview("review-worker", "review-host", "review-instance", 120);
        var review = Assert.IsType<ReviewAttemptDto>(claim.ReviewAttempt);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(review.AttemptId, review.LastFence,
                review.AuthorityEpoch, "seed-infrastructure-failure"),
            review.Subject.ExpectedResultSha, ReviewTerminalOutcome.InfrastructureFailure,
            "PreparationFailed", "npm ci: command not found")).Status);
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            evidence.StderrTail, 127, "tool:npm");
        for (var number = 1; number <= 3; number++)
            breaker.Observe(task, TaskKey, $"rva-{number}", fingerprint, evidence, evidence.StderrTail);
        var opened = Assert.Single(breaker.List(openOnly: true));
        var cause = scanner.FindJob(opened.CauseTaskId!, opened.CauseWatchPath)!;
        var causeJson = JsonNode.Parse(File.ReadAllText(Path.Combine(cause.FolderPath, "task.json")))!;
        causeJson["state"] = TaskStates.Completed;
        File.WriteAllText(Path.Combine(cause.FolderPath, "task.json"), causeJson.ToJsonString());
        Directory.Move(cause.FolderPath,
            Path.Combine(cause.WatchPath, TaskStates.Completed, Path.GetFileName(cause.FolderPath)));
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();

        Assert.Equal(0, breaker.Sweep());
        Assert.True(Assert.Single(breaker.List(openOnly: true)).Waiting.Any());
        Assert.NotNull(CauseWaitMarker.TryRead(task.FolderPath));
        Assert.Contains(TaskKey, breaker.HoldPendingReviews());
        Assert.Equal(1, breaker.Sweep());
        Assert.False(Assert.Single(breaker.List()).IsOpen);
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
        var successor = authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId;
        Assert.NotNull(successor);
        Assert.NotEqual(review.AttemptId, successor);
        var replayed = new SchedulerCauseWaitRelease(authority,
            factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>(),
            factory.Services.GetRequiredService<ILogger<SchedulerCauseWaitRelease>>())
            .Release(task, $"cause-breaker-release:{fingerprint.Value}:{opened.Opens}");
        Assert.Equal(successor, replayed);
    }

    private sealed class FailOnceCauseWaitRelease(ICauseWaitRelease inner) : ICauseWaitRelease
    {
        private bool _failed;

        public string? Release(TaskInfo task, string deliveryKey)
        {
            if (!_failed)
            {
                _failed = true;
                return null;
            }
            return inner.Release(task, deliveryKey);
        }
    }

    /// <summary>Delegates to the file store and fails the next N writes or deletes.</summary>
    private sealed class FlakyCauseWaitMarkerStore : ICauseWaitMarkerStore
    {
        private readonly FileCauseWaitMarkerStore _inner = new(NullLogger<FileCauseWaitMarkerStore>.Instance);

        public int FailWrites { get; set; }

        public int FailClears { get; set; }

        public CauseWaitRecord? TryRead(string jobFolder) => _inner.TryRead(jobFolder);

        public bool Write(string jobFolder, CauseWaitRecord marker)
        {
            if (FailWrites > 0)
            {
                FailWrites--;
                return false;
            }
            return _inner.Write(jobFolder, marker);
        }

        public bool Clear(string jobFolder)
        {
            if (FailClears > 0)
            {
                FailClears--;
                return false;
            }
            return _inner.Clear(jobFolder);
        }
    }

    private static ReviewAttemptDto SettleClaimedReviewAsPreparationFailure(AttemptAuthorityService authority)
    {
        var claim = authority.ClaimNextReview("review-worker", "review-host", "review-instance", 120);
        var review = Assert.IsType<ReviewAttemptDto>(claim.ReviewAttempt);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(review.AttemptId, review.LastFence,
                review.AuthorityEpoch, "seed-infrastructure-failure"),
            review.Subject.ExpectedResultSha, ReviewTerminalOutcome.InfrastructureFailure,
            "PreparationFailed", "npm ci: command not found")).Status);
        return review;
    }

    private static CauseFingerprint OpenPreparationBreaker(CauseBreakerService breaker, TaskInfo task)
    {
        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            evidence.StderrTail, 127, "tool:npm");
        for (var number = 1; number <= 3; number++)
            breaker.Observe(task, TaskKey, $"rva-{number}", fingerprint, evidence, evidence.StderrTail);
        return fingerprint;
    }

    private static void IntegrateCauseCard(IServiceProvider services, CauseBreakerRecord opened)
    {
        var scanner = services.GetRequiredService<TaskScannerService>();
        var cause = scanner.FindJob(opened.CauseTaskId!, opened.CauseWatchPath)!;
        var causeJson = JsonNode.Parse(File.ReadAllText(Path.Combine(cause.FolderPath, "task.json")))!;
        causeJson["state"] = TaskStates.Completed;
        File.WriteAllText(Path.Combine(cause.FolderPath, "task.json"), causeJson.ToJsonString());
        // Lane storage carries the state in the folder; flat storage in task.json.
        if (Path.GetFileName(Path.GetDirectoryName(cause.FolderPath)) == cause.State)
            Directory.Move(cause.FolderPath,
                Path.Combine(cause.WatchPath, TaskStates.Completed, Path.GetFileName(cause.FolderPath)));
        services.GetRequiredService<TaskIndexCache>().ForceRefresh();
    }

    [Fact]
    public void Cause_breaker_keeps_wait_when_marker_delete_fails_and_plans_exactly_one_successor()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        var markers = new FlakyCauseWaitMarkerStore();
        using var factory = BuildFactory(causeWaitMarkers: markers);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var review = SettleClaimedReviewAsPreparationFailure(authority);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        OpenPreparationBreaker(breaker, task);
        IntegrateCauseCard(factory.Services, Assert.Single(breaker.List(openOnly: true)));

        markers.FailClears = 1;
        Assert.Equal(0, breaker.Sweep());
        var closing = Assert.Single(breaker.List(openOnly: true));
        Assert.True(Assert.Single(closing.Waiting).Released);
        Assert.NotNull(CauseWaitMarker.TryRead(task.FolderPath));
        var successor = authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId;
        Assert.NotNull(successor);
        Assert.NotEqual(review.AttemptId, successor);
        // The successor is already planned, so the claim admits it while the
        // stale marker waits for its delete to be retried.
        Assert.DoesNotContain(TaskKey, breaker.HoldPendingReviews());

        Assert.Equal(1, breaker.Sweep());
        Assert.False(Assert.Single(breaker.List()).IsOpen);
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
        Assert.Equal(successor, authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId);
        Assert.Single(ReadTimeline(TaskStates.AutoReview), entry =>
            entry.GetProperty("kind").GetString() == TimelineEventKinds.CauseBreakerReleased);
    }

    [Fact]
    public void Cause_breaker_parks_card_when_marker_write_fails_and_sweep_rewrites_the_marker()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        var markers = new FlakyCauseWaitMarkerStore { FailWrites = 1 };
        using var factory = BuildFactory(causeWaitMarkers: markers);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var fingerprint = OpenPreparationBreaker(breaker, task);

        Assert.Equal(0, markers.FailWrites);
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
        Assert.Contains(TaskKey, breaker.HoldPendingReviews());

        Assert.Equal(0, breaker.Sweep());
        var marker = Assert.IsType<CauseWaitRecord>(CauseWaitMarker.TryRead(task.FolderPath));
        Assert.False(marker.Probe);
        Assert.Equal(fingerprint.Value, marker.Fingerprint);
        Assert.Equal(Assert.Single(breaker.List(openOnly: true)).CauseKey, marker.CauseKey);
    }

    [Fact]
    public void Cause_breaker_sweep_releases_a_wait_marker_no_breaker_accounts_for()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Orphaned wait", "Build and verify.");
        using var factory = BuildFactory();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var review = SettleClaimedReviewAsPreparationFailure(authority);
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        // A marker whose breaker is gone (a delete that failed before this
        // fix, or a store lost to corruption) withholds every retry.
        Assert.True(CauseWaitMarker.Write(task.FolderPath, new CauseWaitRecord
        {
            CauseKey = "AGT-GONE",
            Fingerprint = "fp-without-breaker",
            FailureClass = "PreparationFailed",
        }));
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();

        Assert.Equal(0, breaker.Sweep());
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
        var successor = authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId;
        Assert.NotNull(successor);
        Assert.NotEqual(review.AttemptId, successor);
        Assert.Contains(ReadTimeline(TaskStates.AutoReview), entry =>
            entry.GetProperty("kind").GetString() == TimelineEventKinds.CauseBreakerReleased);
        Assert.Empty(breaker.List());
    }

    [Fact]
    public void Cause_breaker_sweep_adopts_a_wait_marker_of_its_open_cause()
    {
        const string nextTaskKey = "AGT-RUNNER-E2E-NEXT";
        SeedTask(TaskStates.AutoReview, TaskKey, "First affected review", "Build and verify.");
        SeedTask(TaskStates.AutoReview, nextTaskKey, "Second affected review", "Build and verify.");
        Directory.CreateDirectory(TaskStorageLayout.BucketDir(_watchPath, 0));
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey),
            TaskStorageLayout.JobDir(_watchPath, 0, TaskKey));
        var nextTaskFolder = TaskStorageLayout.JobDir(_watchPath, 0, nextTaskKey);
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, nextTaskKey), nextTaskFolder);
        using var factory = BuildFactory();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, taskKey: nextTaskKey);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var fingerprint = OpenPreparationBreaker(breaker, scanner.FindJob(TaskKey, _watchPath)!);
        var opened = Assert.Single(breaker.List(openOnly: true));
        Assert.DoesNotContain(opened.Waiting, card => card.TaskKey == nextTaskKey);
        Assert.True(CauseWaitMarker.Write(nextTaskFolder, new CauseWaitRecord
        {
            CauseKey = opened.CauseKey!,
            Fingerprint = fingerprint.Value,
            FailureClass = opened.FailureClass,
        }));
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();

        Assert.Equal(0, breaker.Sweep());
        Assert.Contains(Assert.Single(breaker.List(openOnly: true)).Waiting, card => card.TaskKey == nextTaskKey);
        Assert.Contains(Assert.Single(breaker.List(openOnly: true)).Waiting, card => card.TaskKey == nextTaskKey);
        Assert.NotNull(CauseWaitMarker.TryRead(nextTaskFolder));
        Assert.Contains(nextTaskKey, breaker.HoldPendingReviews());
    }

    [Fact]
    public void Cause_breaker_resolved_breaker_does_not_hold_new_pending_reviews()
    {
        const string nextTaskKey = "AGT-RUNNER-E2E-NEXT";
        SeedTask(TaskStates.AutoReview, TaskKey, "First affected review", "Build and verify.");
        SeedTask(TaskStates.AutoReview, nextTaskKey, "Pending review after the fix", "Build and verify.");
        Directory.CreateDirectory(TaskStorageLayout.BucketDir(_watchPath, 0));
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey),
            TaskStorageLayout.JobDir(_watchPath, 0, TaskKey));
        var nextTaskFolder = TaskStorageLayout.JobDir(_watchPath, 0, nextTaskKey);
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, nextTaskKey), nextTaskFolder);
        using var factory = BuildFactory(causeWaitReleaseFactory: _ => new NeverCauseWaitRelease());
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, taskKey: nextTaskKey);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        OpenPreparationBreaker(breaker,
            factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!);
        IntegrateCauseCard(factory.Services, Assert.Single(breaker.List(openOnly: true)));

        // The first card's release keeps failing, so the breaker stays open
        // with its close reason; the cause itself is fixed.
        Assert.Equal(0, breaker.Sweep());
        Assert.NotNull(Assert.Single(breaker.List(openOnly: true)).CloseReason);
        var held = breaker.HoldPendingReviews();
        Assert.Contains(TaskKey, held);
        Assert.DoesNotContain(nextTaskKey, held);
        Assert.Null(CauseWaitMarker.TryRead(nextTaskFolder));
    }

    [Fact]
    public void Cause_breaker_disable_closes_a_partially_released_open_record()
    {
        var clock = new FakeTimeProvider();
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        using var factory = BuildFactory(clock: clock, causeWaitReleaseFactory: _ => new NeverCauseWaitRelease());
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        OpenPreparationBreaker(breaker, task);
        IntegrateCauseCard(factory.Services, Assert.Single(breaker.List(openOnly: true)));

        Assert.Equal(0, breaker.Sweep());
        Assert.Equal("cause-integrated", Assert.Single(breaker.List(openOnly: true)).CloseReason);

        Assert.Equal(1, breaker.CloseForDisabledProject(ProjectName));
        var disabled = Assert.Single(breaker.List());
        Assert.False(disabled.IsOpen);
        Assert.Equal("disabled", disabled.CloseReason);
        Assert.Single(disabled.Waiting);
        Assert.Empty(breaker.List(openOnly: true));
        var stored = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(_workspace, CauseBreakerService.RelativePath)));
        Assert.Equal("disabled", stored.RootElement[0].GetProperty("closeReason").GetString());
        Assert.Equal("closed", stored.RootElement[0].GetProperty("state").GetString());
    }

    [Fact]
    public void Cause_breaker_sweep_persists_final_waiter_cleanup_on_disabled_record()
    {
        var clock = new FakeTimeProvider();
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        var markers = new FlakyCauseWaitMarkerStore();
        using var factory = BuildFactory(clock: clock, causeWaitMarkers: markers);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        SettleClaimedReviewAsPreparationFailure(factory.Services.GetRequiredService<AttemptAuthorityService>());
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        OpenPreparationBreaker(breaker, task);

        markers.FailClears = 1;
        Assert.Equal(1, breaker.CloseForDisabledProject(ProjectName));
        var disabled = Assert.Single(breaker.List());
        Assert.False(disabled.IsOpen);
        Assert.True(Assert.Single(disabled.Waiting).Released);
        Assert.NotNull(CauseWaitMarker.TryRead(task.FolderPath));

        Assert.Equal(0, breaker.Sweep());
        Assert.Empty(Assert.Single(breaker.List()).Waiting);
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
        var stored = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(_workspace, CauseBreakerService.RelativePath)));
        Assert.Equal(0, stored.RootElement[0].GetProperty("waiting").GetArrayLength());
        Assert.Equal(0, stored.RootElement[0].GetProperty("observations").GetArrayLength());
    }

    private sealed class NeverCauseWaitRelease : ICauseWaitRelease
    {
        public string? Release(TaskInfo task, string deliveryKey) => null;
    }

    [Fact]
    public void Cause_breaker_probe_skips_a_card_whose_probe_marker_cannot_be_written()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        var markers = new FlakyCauseWaitMarkerStore();
        using var factory = BuildFactory(causeWaitMarkers: markers);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var review = SettleClaimedReviewAsPreparationFailure(authority);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var fingerprint = OpenPreparationBreaker(breaker, task);

        markers.FailWrites = 1;
        var skipped = breaker.RequestProbe(fingerprint.Value)!;
        Assert.Null(skipped.ProbeTaskKey);
        Assert.False(CauseWaitMarker.TryRead(task.FolderPath)!.Probe);
        Assert.Equal(review.AttemptId, authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId);
        Assert.Contains(TaskKey, breaker.HoldPendingReviews());

        var probe = breaker.RequestProbe(fingerprint.Value)!;
        Assert.Equal(TaskKey, probe.ProbeTaskKey);
        Assert.True(CauseWaitMarker.TryRead(task.FolderPath)!.Probe);
    }

    [Fact]
    public void Cause_breaker_preserves_a_corrupt_store_and_never_overwrites_an_unreadable_one()
    {
        var storePath = Path.Combine(_workspace, CauseBreakerService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
        File.WriteAllText(storePath, "{ not json");
        using (var factory = BuildFactory())
        {
            Assert.Empty(factory.Services.GetRequiredService<CauseBreakerService>().List());
            var quarantined = Assert.Single(Directory.GetFiles(
                Path.GetDirectoryName(storePath)!, Path.GetFileName(storePath) + ".corrupt-*"));
            Assert.Equal("{ not json", File.ReadAllText(quarantined));
        }

        File.WriteAllText(storePath, """[{"fingerprint":"fp-open","state":"open"}]""");
        using (var factory = BuildFactory())
        {
            var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
            using (new FileStream(storePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<InvalidOperationException>(() => breaker.Sweep());
            }
            Assert.Equal("fp-open", Assert.Single(breaker.List(openOnly: true)).Fingerprint);
        }
    }

    [Theory]
    [InlineData("withdrawn-review-model", 59, 12)]
    [InlineData("repeated-preparation-failure", 411, 411)]
    public void Cause_breaker_E1_window_replay_creates_one_real_cause_card(
        string windowName, int historicalAttempts, int extractedAttempts)
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated review infrastructure failure", "Build and verify.");
        using var factory = BuildFactory();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        using var replay = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "cause-breaker", "e1-attempts.json")));
        var window = replay.RootElement.GetProperty("windows").EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == windowName);
        Assert.Equal(historicalAttempts, window.GetProperty("historicalAttemptCount").GetInt32());
        var observations = window.GetProperty("observations").EnumerateArray().ToArray();
        Assert.Equal(extractedAttempts, observations.Length);
        var attempts = 0;

        foreach (var observation in observations)
        {
            if (observation.GetProperty("outcome").GetString() != "infrastructureFailure") continue;
            var failureClass = observation.GetProperty("failureClassification").GetString()!;
            var text = observation.GetProperty("terminalReason").GetString()!;
            var exitCode = observation.GetProperty("exitCode").GetInt32();
            var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", failureClass, text, exitCode,
                observation.GetProperty("toolchain").GetString());
            var evidencePath = observation.GetProperty("evidencePath").GetString()!;
            var evidence = new FailureCommandEvidence(failureClass, "ReviewInfra", exitCode,
                StderrTail: text, EvidencePointers: [evidencePath]);
            var outcome = breaker.Observe(task, TaskKey,
                observation.GetProperty("attemptId").GetString()!, fingerprint, evidence, text);
            attempts++;
            if (outcome.Decision.Action == CauseBreakerAction.Open) break;
        }

        Assert.Equal(3, attempts);
        var opened = Assert.Single(breaker.List(openOnly: true));
        Assert.Equal(3, opened.Observations.Count);
        Assert.NotNull(CauseWaitMarker.TryRead(task.FolderPath));
        Assert.Single(scanner.ScanAllAutomationJobs(), card =>
            card.Title.StartsWith("Intervention:", StringComparison.Ordinal));
    }

    /// <summary>
    /// The bounded chain: three infrastructure retries, then Escalated. Each
    /// attempt fails for a different reason: three identical failures are one
    /// cause, and AGT-W57's cause breaker parks the card on a cause card
    /// instead of spending its retry budget. The AGT-3089 row sends the
    /// AGT-3033 report of a worker that predates the diagnosis contract once.
    /// A retry on the unchanged SHA would give the same report, so it escalates
    /// at once and names the worker release.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Monolith_v1_review_plane_exhausts_three_infrastructure_retries_to_escalated(
        bool preDiagnosisWorker)
    {
        const string reviewRunnerId = "review-runner-budget";
        const string reviewInstance = "review-budget-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Remote review retry budget", "Build and verify.");

        var now = DateTime.UtcNow;
        using var factory = BuildFactory(authorityNow: () => now);
        using var http = factory.CreateClient();
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        Contract.ReviewReportDto? terminal = null;
        var reports = preDiagnosisWorker ? 1 : AttemptAuthorityService.ReviewInfrastructureRetryBudget + 1;
        for (var attemptNumber = 1; attemptNumber <= reports; attemptNumber++)
        {
            var claim = await reviewClient.ClaimReviewAsync(
                new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
                CancellationToken.None);
            Assert.Equal("claimed", claim.Status);

            var report = await reviewClient.ReportReviewAsync(
                claim.Attempt!.AttemptId,
                preDiagnosisWorker
                    ? PreDiagnosisWorkerReport(claim, reviewRunnerId, reviewInstance, $"review-infra-{attemptNumber}")
                    : InfrastructureReport(
                        claim,
                        reviewRunnerId,
                        reviewInstance,
                        $"review-infra-{attemptNumber}",
                        DistinctInfrastructureCauses[attemptNumber - 1]),
                CancellationToken.None);
            if (attemptNumber < reports)
            {
                Assert.True(report.RetryScheduled);
                Assert.Equal(TaskStates.AutoReview, report.TaskState);

                // AGT-2841: the successor is scheduled with bounded backoff, not
                // minted synchronously - advance the fake clock past the
                // longest configured delay and fire the scheduler so the next
                // claim in this loop has a successor to pick up.
                now = now.Add(AttemptAuthorityService.ReviewInfrastructureRetryBackoff[^1])
                          .Add(TimeSpan.FromSeconds(1));
                Assert.Equal(1, scheduler.RunOnce());
            }
            else
            {
                terminal = report;
            }
        }

        Assert.NotNull(terminal);
        Assert.False(terminal.RetryScheduled);
        Assert.Equal(TaskStates.Escalated, terminal.TaskState);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));

        var projection = factory.Services
            .GetRequiredService<AttemptAuthorityService>()
            .GetTaskProjection(TaskKey);
        Assert.Equal(reports, projection.ReviewAttempts.Count);
        Assert.All(
            projection.ReviewAttempts,
            attempt => Assert.Equal(
                projection.CurrentReviewSubject!.SubjectId,
                attempt.Subject.SubjectId));
        Assert.DoesNotContain(
            projection.ReviewAttempts,
            attempt => attempt.State is AttemptLifecycleState.Pending or AttemptLifecycleState.Leased);
        if (!preDiagnosisWorker) return;

        Assert.Equal("ReviewInfra", terminal.Outcome);
        Assert.Equal(
            Contract.ReviewReportDiagnosisPolicy.DiagnosisContractUnsupported,
            terminal.FailureClassification);
        Assert.Equal(0, scheduler.RunOnce());
        Assert.DoesNotContain(
            ReadTimeline(TaskStates.Escalated),
            entry => entry.GetProperty("kind").GetString() == "review_infrastructure_retry_scheduled");
        var status = await File.ReadAllTextAsync(
            Path.Combine(_watchPath, TaskStates.Escalated, TaskKey, "status.md"));
        var category = status
            .Split('\n')
            .First(line => line.StartsWith("- Category: ", StringComparison.Ordinal));
        Assert.Contains(HumanReviewEscalationCategories.Environmental, category, StringComparison.Ordinal);
        var reason = status
            .Split('\n')
            .First(line => line.StartsWith("- Reason: ", StringComparison.Ordinal));
        Assert.Contains(
            $"Review worker {PreDiagnosisWorkerRelease} on {reviewRunnerId} predates the diagnosis contract",
            reason,
            StringComparison.Ordinal);
        Assert.DoesNotContain("exhausted its budget", reason, StringComparison.Ordinal);
    }

    /// <summary>One retryable infrastructure class per attempt of the bounded chain.</summary>
    private static readonly string[] DistinctInfrastructureCauses =
        ["SnapshotUnavailable", "PreparationFailed", "BaselineUnavailable", "CommandStalled"];

    /// <summary>Release the AGT-3033 review host reported (commit of 27.09.).</summary>
    private const string PreDiagnosisWorkerRelease = "20260928T1211Z-v0.9.4-6759fe303";

    /// <summary>
    /// The AGT-3033 report of a worker that predates the AGT-2916 diagnosis
    /// contract: ProductFailure, one failed candidate verify command without a
    /// diagnosis, no clean repeat, and the worker release in the environment.
    /// </summary>
    private static Contract.ReviewReportRequest PreDiagnosisWorkerReport(
        Contract.ReviewClaimResponse claim,
        string runnerId,
        string instanceId,
        string idempotencyKey)
    {
        var report = InfrastructureReport(claim, runnerId, instanceId, idempotencyKey);
        var ranAt = claim.Lease!.AcquiredAt;
        string[] failures =
        [
            "TestClockGuardTests.Test_files_do_not_read_the_wall_clock_or_date_data_without_a_clock",
            "WaitsOnEndpointsTests.PutWaitsOn_DropsUnsatisfiableDependency_AndReleasesReadyCard",
        ];
        return report with
        {
            Outcome = "ProductFailure",
            FailureClassification = "NewTestFailures",
            Summary = "2 new failures; Step verify-3 is already exiting 1 on the merge base.",
            Environment = report.Environment with
            {
                Worker = new Contract.ReviewWorkerProvenanceDto(
                    PreDiagnosisWorkerRelease,
                    "/opt/agent-runner/AgentRunner",
                    PreDiagnosisWorkerRelease),
            },
            Commands =
            [
                new Contract.ReviewCommandEvidenceDto(
                    "verify-3",
                    "build-tests",
                    "dotnet",
                    ["test", "backend.Tests", "--no-build"],
                    claim.Subject!.ExpectedResultSha,
                    claim.Subject.ExpectedResultSha,
                    report.Workspace.TreeHash,
                    ranAt,
                    ranAt,
                    1,
                    null,
                    new string('d', 64),
                    new string('e', 64),
                    BaselineSha: "13dfb3cc813dfb3cc813dfb3cc813dfb3cc813df",
                    NewFailures: failures,
                    PreExistingFailures: [],
                    RetryPerformed: true,
                    BaselineExitCode: 1),
            ],
            Verdicts =
            [
                new Contract.ReviewVerdictDto(
                    "build-tests",
                    "block",
                    "NewTestFailures",
                    "2 new failures; 0 pre-existing failures. Step verify-3 is already exiting 1 on the merge base.",
                    "command:verify-3",
                    string.Join(", ", failures)),
            ],
        };
    }

    /// <summary>
    /// AGT-2220 acceptance: when the last, youngest attempt of an exhausted
    /// chain carries a HARDER classification than the ones before it, the park
    /// summary must be built from that youngest cause. The frequency reading
    /// ("all attempts were SnapshotUnavailable, so it is a baseline infra
    /// problem") would send the operator after a remedy that cannot work.
    /// </summary>
    [Fact]
    public async Task Monolith_v1_review_escalation_summary_names_the_youngest_failure_class()
    {
        const string reviewRunnerId = "review-runner-divergent";
        const string reviewInstance = "review-divergent-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Remote review divergent chain", "Build and verify.");

        var now = WallClockNow();
        using var factory = BuildFactory(authorityNow: () => now);
        using var http = factory.CreateClient();
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        var last = AttemptAuthorityService.ReviewInfrastructureRetryBudget + 1;
        // Keep the first failures in the same class for the divergent-chain
        // assertion, while giving each a distinct cause. Repeating one cause
        // opens the fleet breaker before the retry budget is spent.
        string[] snapshotFailures =
        [
            "The immutable snapshot was unavailable while fetching the remote ref.",
            "The immutable snapshot was unavailable while opening the workspace.",
            "The immutable snapshot was unavailable while reading the result tree.",
        ];
        for (var attemptNumber = 1; attemptNumber <= last; attemptNumber++)
        {
            var claim = await reviewClient.ClaimReviewAsync(
                new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
                CancellationToken.None);
            Assert.Equal("claimed", claim.Status);

            // The youngest attempt fails differently and harder than its
            // predecessors: an immutable Result-SHA that was never materializable.
            var report = attemptNumber == last
                ? InfrastructureReport(
                    claim, reviewRunnerId, reviewInstance, $"review-infra-{attemptNumber}",
                    "ShaMismatch",
                    "Materialized HEAD '744deb892' does not match expected Result-SHA 'f538f896'.")
                : InfrastructureReport(
                    claim, reviewRunnerId, reviewInstance, $"review-infra-{attemptNumber}",
                    "SnapshotUnavailable", snapshotFailures[attemptNumber - 1]);
            await reviewClient.ReportReviewAsync(claim.Attempt!.AttemptId, report, CancellationToken.None);

            if (attemptNumber < last)
            {
                // AGT-2841: bounded backoff - advance past the longest
                // configured delay and fire the scheduler so the chain keeps
                // moving without an operator move.
                now = now.Add(AttemptAuthorityService.ReviewInfrastructureRetryBackoff[^1])
                          .Add(TimeSpan.FromSeconds(1));
                scheduler.RunOnce();
            }
        }

        var status = await File.ReadAllTextAsync(
            Path.Combine(_watchPath, TaskStates.Escalated, TaskKey, "status.md"));

        // 1. The youngest attempt owns the situation report.
        Assert.Contains("ReviewInfra/ShaMismatch", status);
        Assert.Contains("Materialized HEAD", status);
        Assert.Contains("- Newest attempt: ", status);
        // 2. Every distinct class is enumerated, dated, and none is dropped.
        Assert.Contains("- Failure classifications (2 distinct, complete, newest first):", status);
        Assert.Contains("ReviewInfra/ShaMismatch: 1 attempt, ", status);
        Assert.Contains(
            $"ReviewInfra/SnapshotUnavailable: {AttemptAuthorityService.ReviewInfrastructureRetryBudget} attempts, ",
            status);
        Assert.Contains(
            $"- Divergent attempts: {AttemptAuthorityService.ReviewInfrastructureRetryBudget} of {last} attempts are classified differently",
            status);
        // 3. The options match the youngest cause, not the majority one.
        Assert.Contains("- Operator options for the newest cause ReviewInfra/ShaMismatch:", status);
        Assert.Contains("Re-run the source coding attempt", status);
        Assert.DoesNotContain("Restore the baseline ref", status);
        // The board's status-stub contract stays intact: exactly one Category
        // line and one Reason line, and the Reason names the youngest cause.
        Assert.Equal(1, CountLines(status, "- Category: "));
        Assert.Equal(1, CountLines(status, "- Reason: "));
        var reason = status
            .Split('\n')
            .First(line => line.StartsWith("- Reason: ", StringComparison.Ordinal));
        Assert.Contains("ReviewInfra/ShaMismatch", reason);
        Assert.Contains("Divergent chain", reason);
    }

    /// <summary>
    /// AGT-3690 (S5-F14): the operator crisis playthrough killed the review host
    /// mid-review. The runner settled the lost review as ReviewInfra /
    /// ExecutorRestarted and the Task Server scheduled retry 1 of 3, yet the
    /// card's CURRENT line said only "review ended (infrastructureFailure)". The
    /// card names the restart, the host and the retry, and a chain the host
    /// keeps losing escalates on the restarts, not on "cannot be materialized".
    /// </summary>
    [Fact]
    public async Task Monolith_v1_review_host_restart_names_the_host_and_retry_then_escalates_on_the_restarts()
    {
        const string reviewRunnerId = "first-run-review";
        const string reviewInstance = "review-restart-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Remote review lost to host restarts", "Build and verify.");

        var now = WallClockNow();
        using var factory = BuildFactory(authorityNow: () => now);
        using var http = factory.CreateClient();
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        // One adoption failure per restart, worded as RemoteReviewExecutor does.
        // Identical wording would open the fleet-wide cause breaker at the
        // third restart and park the card on a cause card before the budget
        // is spent; that path is the cause breaker's, not this test's.
        string[] adoptionFailures =
        [
            "worker process is gone",
            "daemon stopped during workspace preparation",
            "worker identity file names another process",
            "worker exited without writing a result",
        ];
        var last = AttemptAuthorityService.ReviewInfrastructureRetryBudget + 1;
        for (var attemptNumber = 1; attemptNumber <= last; attemptNumber++)
        {
            var claim = await reviewClient.ClaimReviewAsync(
                new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
                CancellationToken.None);
            Assert.Equal("claimed", claim.Status);
            var lostAt = now;
            var report = await reviewClient.ReportReviewAsync(
                claim.Attempt!.AttemptId,
                InfrastructureReport(
                    claim, reviewRunnerId, reviewInstance, $"review-restart-{attemptNumber}",
                    "ExecutorRestarted",
                    $"The replacement daemon could not adopt the persisted review process: "
                    + $"{adoptionFailures[attemptNumber - 1]}. Lost work extent: 1 of 5 review commands "
                    + "completed (12 command-seconds; steps: verify-1)."),
                CancellationToken.None);

            if (attemptNumber == 1)
            {
                Assert.True(report.RetryScheduled);
                var activity = authority.ReadBoardAuthoritySnapshot().Reviews[TaskKey];
                var queue = TaskLiveStatusProjection.ReviewQueueFor(true, activity, null, null, null, now)!;
                Assert.Equal(TaskLiveQueueStates.RetryScheduled, queue.State);
                Assert.Equal(TaskLiveReviewLossCauses.HostRestarted, queue.Lost!.Cause);
                Assert.Equal("review-host", queue.Lost.HostId);
                Assert.Equal(reviewRunnerId, queue.Lost.ExecutorId);
                Assert.Equal(lostAt, queue.Lost.At);
                Assert.Equal(1, queue.Retry!.Number);
                Assert.Equal(AttemptAuthorityService.ReviewInfrastructureRetryBudget, queue.Retry.Budget);
                Assert.Equal(lostAt.Add(AttemptAuthorityService.ReviewInfrastructureRetryBackoff[0]), queue.Retry.DueAt);
                Assert.StartsWith("Review lost: review host restarted (review-host, ", queue.Reason);
                Assert.EndsWith(
                    $"Automatic retry 1 of {AttemptAuthorityService.ReviewInfrastructureRetryBudget} at "
                    + $"{queue.Retry.DueAt:yyyy-MM-dd HH:mm:ss}Z.",
                    queue.Reason);
            }

            if (attemptNumber < last)
            {
                now = now.Add(AttemptAuthorityService.ReviewInfrastructureRetryBackoff[^1])
                          .Add(TimeSpan.FromSeconds(1));
                scheduler.RunOnce();
            }
        }

        var status = await File.ReadAllTextAsync(
            Path.Combine(_watchPath, TaskStates.Escalated, TaskKey, "status.md"));
        var reason = status
            .Split('\n')
            .First(line => line.StartsWith("- Reason: ", StringComparison.Ordinal));
        Assert.Contains($"The review was lost to {last} review host restarts: review-host ", reason);
        Assert.Contains(
            $"The automatic retry budget of {AttemptAuthorityService.ReviewInfrastructureRetryBudget} is spent",
            reason);
        Assert.DoesNotContain("cannot be materialized", status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"- Category: {HumanReviewEscalationCategories.Environmental}", status);
        Assert.Contains("Find out why the review host restarted", status);
    }

    /// <summary>
    /// The report endpoint checks lease expiry against the wall clock, so a
    /// fake authority clock in these tests starts at it.
    /// </summary>
    private static DateTime WallClockNow() => DateTime.UtcNow;

    private static int CountLines(string text, string prefix) => text
        .Split('\n')
        .Count(line => line.StartsWith(prefix, StringComparison.Ordinal));

        }

internal sealed record LocalGitResult(int ExitCode, string StdOut, string StdErr);
