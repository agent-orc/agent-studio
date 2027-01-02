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

// Exercise the real runner client against the monolith lease and ingestion routes.
using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;
using RAcquire = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseAcquireRequest;
using RHeartbeat = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseHeartbeatRequest;
using RRelease = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseReleaseRequest;
using RClaim = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimRequest;
using RTelemetry = AgentStudio.TaskServer.Contracts.RunnerWire.HostTelemetrySample;
using RClaimStatus = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus;
using RGitCapability = Runner::AgentRunner.RunnerGitCapabilityRequest;
using RLogIngest = AgentStudio.TaskServer.Contracts.RunnerWire.LogIngestRequest;
using RResultPushOutbox = Runner::AgentRunner.MonolithResultPushOutbox;
using RCliLine = AgentStudio.TaskServer.Contracts.RunnerWire.CliOutputLine;
using RArtifactIngest = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactIngestRequest;
using RArtifact = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerArtifactUpload;
using RArtifactIssue = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactTransferIssue;
using RArtifactReport = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactTransferReportRequest;
using RRemoteComplete = AgentStudio.TaskServer.Contracts.RunnerWire.RemoteRunCompletionRequest;
using ROptions = Runner::AgentRunner.RunnerOptions;
using RTaskRunner = Runner::AgentRunner.RemoteTaskRunner;
using RDurableAgentProcess = Runner::AgentRunner.DurableAgentProcess;
using RRemoteCompletionResponse = AgentStudio.TaskServer.Contracts.RunnerWire.RemoteRunCompletionResponse;
using RReviewDaemon = Runner::AgentRunner.RemoteReviewDaemon;
using RReviewStateStore = Runner::AgentRunner.ReviewStateStore;
using RReviewWorkspace = Runner::AgentRunner.RemoteReviewWorkspace;

namespace AgentStudio.Tests;

public sealed partial class RemoteRunnerEndToEndTests
{
    [Theory]
    [MemberData(nameof(ModelQualificationTests.FreshCards), MemberType = typeof(ModelQualificationTests))]
    public async Task Remote_claim_qualifies_a_fresh_card_before_host_admission(string cli, string type,
        string mode, string title, string workClass, string condition, bool large)
    {
        SeedTask(TaskStates.Ready, TaskKey, title, "Prompt.", cliType: cli,
            model: cli == "codex" ? "gpt-6-sol" : "claude-sonnet-5", thinkingLevel: "max");
        var path = Path.Combine(_watchPath, TaskStates.Ready, TaskKey, "task.json");
        var card = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        card["modelExplicit"] = false;
        card["thinkingLevelExplicit"] = false;
        card["taskType"] = type;
        card["mode"] = mode;
        card["estimatedSize"] = large ? "large" : "small";
        File.WriteAllText(path, card.ToJsonString());

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId, options: RunnerOptions(cli, hostMaxParallelism: 2));
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var request = new RClaim(RunnerId, ProjectName, "coding-host", 4242, cli,
            IdempotencyKey: "dial-claim", EnforcesWebAccess: true,
            CapabilityInstanceId: $"{Environment.MachineName}:{Environment.ProcessId}");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, request);
        Assert.True(claim.Status == RClaimStatus.Claimed, $"{claim.Status}: {claim.Message}");
        var spec = Assert.IsType<Contract.RunnerWire.RunSpecDto>(claim.RunSpec);
        var provider = cli == "codex" ? TokenEconomy.DialCli.Codex : TokenEconomy.DialCli.Claude;
        var dial = TokenEconomy.EffortDial.Default;
        var pick = dial.Pick(50, workClass, provider, condition.Length == 0 ? [] : [condition]);
        var rung = large ? dial.Escalate(workClass, provider, pick.Rung.Id)! : pick.Rung;
        Assert.Equal((cli, rung.ModelId, rung.Effort.ToString().ToLowerInvariant()),
            (spec.CliType, spec.Model, spec.ThinkingLevel));
        var replay = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal((spec.CliType, spec.Model, spec.ThinkingLevel),
            (replay.RunSpec?.CliType, replay.RunSpec?.Model, replay.RunSpec?.ThinkingLevel));
        var log = Path.Combine(_watchPath, TaskStates.Progress, TaskKey, ModelQualificationService.LogFileName);
        var receipt = JsonNode.Parse(Assert.Single(File.ReadAllLines(log)))!;
        Assert.Equal(rung.Id, receipt["dial"]!["rungId"]!.GetValue<string>());
        Assert.Equal(spec.Model, receipt["selectedModel"]!.GetValue<string>());
        var ledger = factory.Services.GetRequiredService<AgentStudio.Cli.ModelSelectionLedger>();
        var row = Assert.Single(ledger.Query().Events, row => row.Dial is not null);
        Assert.Equal(workClass, row.Dial!.WorkClass);
        Assert.Equal(50, row.Dial.Position);
        Assert.Equal(typeof(TokenEconomy.EffortDial).Assembly.GetName().Version!.ToString(3), row.Dial.LibraryVersion);
        Assert.Equal(rung.Id, row.Dial.RungId);
        Assert.Equal(spec.Model, row.To?.Model);
        Assert.Equal(receipt["reason"]!.GetValue<string>(), row.Reason);

        // Simulate an interrupted claim with a durable lease but no session start event.
        var events = AgentStudio.Shared.TaskPaths.SessionEventsLog(Path.GetDirectoryName(log)!);
        Assert.True(File.Exists(events));
        File.Delete(events);
        var retry = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(claim.Lease!.AttemptId, retry.Lease?.AttemptId);
        Assert.Equal((spec.CliType, spec.Model, spec.ThinkingLevel),
            (retry.RunSpec?.CliType, retry.RunSpec?.Model, retry.RunSpec?.ThinkingLevel));
    }

    [Fact]
    public async Task Remote_catalogue_claim_admits_and_records_the_new_model()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Catalogue", "Prompt.", cliType: CliTypes.Gemini);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId, options: RunnerOptions(CliTypes.Gemini));
        await RegisterCodingRunnerAsync(client, http, cliStatuses: new Dictionary<string, string>
        {
            [CliTypes.Gemini] = "ready",
        });
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var request = new RClaim(RunnerId, ProjectName, "coding-host", 4242, CliTypes.Gemini,
            IdempotencyKey: "catalogue-claim", EnforcesWebAccess: true,
            CapabilityInstanceId: $"{Environment.MachineName}:{Environment.ProcessId}");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, request);
        Assert.True(claim.Status == RClaimStatus.Claimed, $"{claim.Status}: {claim.Message}");
        Assert.Equal((CliTypes.Gemini, ModelIds.Gemini25Flash), (claim.RunSpec?.CliType, claim.RunSpec?.Model));
        var log = Path.Combine(_watchPath, TaskStates.Progress, TaskKey, ModelQualificationService.LogFileName);
        var receipt = JsonNode.Parse(Assert.Single(File.ReadAllLines(log)))!;
        Assert.Equal("policy", receipt["selectionSource"]!.GetValue<string>());
        Assert.Equal(claim.RunSpec!.Model, receipt["selectedModel"]!.GetValue<string>());
    }

    [Fact]
    public async Task Server_advertises_artifact_limit_and_records_partial_board_fact()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Artifact policy", "Deliver bounded evidence.", publicKey: TaskKey);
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

    private static async Task<AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimResponse> PreflightOfferAsync(RClient client, RClaim request)
    {
        var offered = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, offered.Status);
        return offered;
    }

    private static RClaim WithPreflight(RClaim request, AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimResponse offered) => request with
    {
        ProjectPreflight = new AgentStudio.TaskServer.Contracts.RunnerWire.RunnerProjectPreflightReport(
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

        public bool RecordExecution(string? selectionId, string? provider, string cause)
            => inner.RecordExecution(selectionId, provider, cause);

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

    /// <summary>
    /// AGT-5502: failed calls for short card versions must not take Claude away from coding.
    /// </summary>
    [Fact]
    public async Task Failing_short_versions_do_not_block_a_coding_claim()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Coding continues", "Prompt.");
        var clock = new PauseClock();
        var model = new StubSummaryOneShot(false);
        using var factory = BuildFactory(summaryOneShot: model, shortVersionClock: clock);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        // Six failures: one more than the provider circuit needs to open.
        for (var failure = 0; failure < 6; failure++)
            clock.Advance(await clock.NextPauseAsync());
        await clock.NextPauseAsync();
        Assert.Equal(7, model.Calls);

        var claimed = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "coding-host", 4242, "claude", IdempotencyKey: "short-version-failures"));

        Assert.True(claimed.Status == RClaimStatus.Claimed, $"{claimed.Status}: {claimed.Message}");
        Assert.Equal(TaskKey, claimed.JobId);
    }
}
