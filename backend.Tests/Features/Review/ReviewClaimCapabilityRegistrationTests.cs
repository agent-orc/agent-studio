extern alias Runner;

using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Xunit;

using AgentStudio.Cli;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Watcher;
using Contract = AgentStudio.TaskServer.Contracts;
using RunnerOptions = Runner::AgentRunner.RunnerOptions;
using RunnerProbe = Runner::AgentRunner.RunnerCapabilityProbe;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-2987: from Task Server 0.9.3 every ReviewAttempt carried a sealed
/// library-v1 plan whose dotnet and npm steps require <c>toolchain:*</c> keys,
/// while the review executor registered none of them (they lived only in the
/// minutely advertisement). The claim filter reads the registration, so 18
/// attempts sat unclaimable for 24 hours behind an HTTP 200 "nothing queued"
/// and a stagnation flag that any legacy dequeue reset. These tests pin the
/// registration, the typed empty answer, and the claim-side alarm.
/// </summary>
public sealed class ReviewClaimCapabilityRegistrationTests : IDisposable
{
    private const string ProjectName = "agent-runner-01";
    private const string RunnerId = "review-runner-capabilities";
    private const string Instance = "review-host:8484";

    private readonly string _workspace = Path.Combine(
        Path.GetTempPath(), "atp-review-capabilities-" + Guid.NewGuid().ToString("N"));
    private readonly string _watchPath;

    public ReviewClaimCapabilityRegistrationTests()
    {
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    // ---- (a) registration carries what plans require -----------------------

    [Fact]
    public void Plan_requiring_dotnet_is_claimable_by_an_executor_whose_probe_found_dotnet()
    {
        var authority = NewAuthority();
        CreatePendingReviewAttempt(authority, "AGT-1", new string('1', 40), DotNetPlan());
        var registered = RunnerProbe
            .ReviewRegistrationCapabilities(ReviewOptions(), onPath: tool => tool == "dotnet")
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains(Contract.CapabilityProtocol.DotNet, registered);
        Assert.Empty(authority.ListUnclaimableReviews(registered));
        var claimed = authority.ClaimNextReview(RunnerId, "review-host", Instance, 60, registered);

        Assert.Equal(AttemptWriteStatus.Accepted, claimed.Status);
        Assert.Equal("AGT-1", claimed.ReviewAttempt!.TaskKey);
    }

    [Fact]
    public void Plan_requiring_dotnet_is_named_unclaimable_when_the_probe_did_not_find_dotnet()
    {
        var authority = NewAuthority();
        CreatePendingReviewAttempt(authority, "AGT-1", new string('1', 40), DotNetPlan());
        var registered = RunnerProbe
            .ReviewRegistrationCapabilities(ReviewOptions(), onPath: _ => false)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(
            AttemptWriteStatus.NotFound,
            authority.ClaimNextReview(RunnerId, "review-host", Instance, 60, registered).Status);
        var unclaimable = Assert.Single(authority.ListUnclaimableReviews(registered));
        Assert.Equal("AGT-1", unclaimable.TaskKey);
        Assert.Equal([Contract.CapabilityProtocol.DotNet], unclaimable.MissingCapabilities);
    }

    [Fact]
    public void Operator_required_capabilities_stay_an_additive_override()
    {
        var options = ReviewOptions(requiredCapabilities: ["toolchain:custom"]);

        var registered = RunnerProbe.ReviewRegistrationCapabilities(options, onPath: tool => tool == "node");

        Assert.Contains("toolchain:custom", registered);
        Assert.Contains(Contract.CapabilityProtocol.Node, registered);
        Assert.DoesNotContain(Contract.CapabilityProtocol.DotNet, registered);
    }

    [Fact]
    public void Capability_routes_include_pending_aspect_pins_and_active_deep_review()
    {
        var authority = NewAuthority();
        var plan = new Contract.ReviewPlanDto(
            [new Contract.ReviewCommandDto("aspect-code-quality", "code-quality", "claude", [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect,
                CliType: "claude", Model: "claude-opus-5-5", ThinkingLevel: "high"),
             new Contract.ReviewCommandDto("aspect-requirement-fit", "requirement-fit", "codex", [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect,
                CliType: "codex", Model: ModelIds.Gpt6Sol, ThinkingLevel: "high")],
            ["code-quality", "requirement-fit"]);
        CreatePendingReviewAttempt(authority, "AGT-2", new string('2', 40), plan);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["DeepReview:Mode"] = "active" }).Build();

        var routes = V1ReviewPlaneEndpoints.ReviewConfiguredModelRoutes(
            authority.ListPendingReviewAttempts(), configuration,
            [new CliModelRouteProfile
            {
                CliType = "claude", PrimaryModel = "claude-opus-5-5",
                FallbackCliType = "codex", FallbackModel = "gpt-6.3-sol",
            }]);

        Assert.Contains(new Contract.ConfiguredModelRouteDto("claude", "claude-opus-5-5"), routes);
        Assert.Contains(new Contract.ConfiguredModelRouteDto("codex", ModelIds.Gpt62Sol), routes);
        Assert.Contains(new Contract.ConfiguredModelRouteDto("codex", ModelIds.Gpt6Sol), routes);
        Assert.Contains(new Contract.ConfiguredModelRouteDto("codex", "gpt-6.3-sol"), routes);
        Assert.True(routes.Count <= 4);

        var defaultRoutes = V1ReviewPlaneEndpoints.ReviewConfiguredModelRoutes(
            [], new ConfigurationBuilder().Build());
        Assert.Equal(new Contract.ConfiguredModelRouteDto("codex", ModelIds.Gpt62Sol), Assert.Single(defaultRoutes));
    }

    // ---- (d) contract: registration is a superset of every emitted key ------

    [Fact]
    public void Registration_is_a_superset_of_every_toolchain_key_the_review_catalogue_can_require()
    {
        var repository = Path.Combine(_workspace, "mixed-repository");
        Write(repository, "agent-taskboard.sln", "Microsoft Visual Studio Solution File");
        Write(repository, "frontend/package.json",
            """{ "scripts": { "build": "ng build", "test": "ng test", "lint": "ng lint" } }""");
        var catalogue = V1ReviewPlaneEndpoints.FallbackPlan(repository, profile: null, integrationRef: "main");
        // Every invocation token the library recognises, so a key added to
        // ReviewLibraryStepPolicy.ToolchainRequirements is covered without
        // editing this test.
        var everyTool = Contract.ReviewLibraryStepPolicy.ToolchainRequirements
            .SelectMany(requirement => requirement.InvocationTools)
            .Select((tool, index) => new Contract.ReviewCommandDto(
                $"tool-{index}", "build-tests", "sh", ["-lc", $"{tool} --version"]))
            .ToArray();
        var render = new Contract.ReviewCommandDto(
            "compose-render", "build-tests", "sh",
            ["-lc", Contract.ComposeRenderGatePolicy.GuardedCommand(Contract.ComposeRenderGatePolicy.Scripts[0])]);
        var plan = Contract.ReviewLibraryStepPolicy.Seal(
            catalogue with { Commands = [.. catalogue.Commands, .. everyTool, render] },
            "sha-contract");
        var emitted = Contract.ReviewLibraryStepPolicy.RequiredCapabilities(plan)
            .Where(key => key.StartsWith("toolchain:", StringComparison.Ordinal))
            .ToArray();

        var registered = RunnerProbe.ReviewRegistrationCapabilities(
            ReviewOptions(), onPath: _ => true, composeRenderVersion: () => "2.40.3");

        Assert.Contains(Contract.CapabilityProtocol.DotNet, emitted);
        Assert.Contains(Contract.CapabilityProtocol.Node, emitted);
        Assert.Contains(Contract.CapabilityProtocol.Playwright, emitted);
        Assert.Contains(Contract.CapabilityProtocol.ComposeRender,
            Contract.ReviewLibraryStepPolicy.RequiredCapabilities(plan));
        Assert.Empty(emitted.Except(registered, StringComparer.Ordinal));
        Assert.True(Contract.ReviewLibraryStepPolicy.Supports(plan, registered.ToHashSet(StringComparer.Ordinal)));
    }

    // ---- (b) typed empty reason and one server log per attempt per hour ----

    [Fact]
    public async Task Executor_lacking_a_required_key_receives_the_typed_reason_and_the_server_logs_it_once()
    {
        SeedTask("AGT-7");
        var logs = new CapturingLoggerProvider();
        using var factory = BuildFactory(logs);
        using var http = factory.CreateClient();
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            new Contract.RegisterRunnerRequest(
                RunnerId, "review-host", Instance, "1.0.0", Contract.TaskServerProtocol.Current,
                // The 0.9.3 registration: everything but the toolchain keys.
                [.. RunnerProbe.ReviewRegistrationCapabilities(ReviewOptions(), onPath: _ => false)]));
        registration.EnsureSuccessStatusCode();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        CreatePendingReviewAttempt(authority, "AGT-7", new string('7', 40), DotNetPlan());

        var first = await ClaimAsync(http);
        var second = await ClaimAsync(http);

        Assert.Equal("empty", first.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.UnclaimablePlanRequirements, first.Reason);
        Assert.Equal([Contract.CapabilityProtocol.DotNet], first.MissingCapabilities);
        var attempt = Assert.Single(first.UnclaimableAttempts!);
        Assert.Equal("AGT-7", attempt.TaskKey);
        Assert.Contains(Contract.CapabilityProtocol.DotNet, first.Message!, StringComparison.Ordinal);
        Assert.Equal(first.Reason, second.Reason);
        var logged = Assert.Single(logs.Messages, message =>
            message.Contains("review-claim-unclaimable", StringComparison.Ordinal));
        Assert.Contains(attempt.AttemptId, logged, StringComparison.Ordinal);
        Assert.Contains(Contract.CapabilityProtocol.DotNet, logged, StringComparison.Ordinal);

        var queue = factory.Services.GetRequiredService<AutoReviewQueueStagnationWatchdog>().Refresh();
        Assert.Equal(attempt.AttemptId, queue.OldestPendingAttemptId);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.UnclaimablePlanRequirements, queue.UnclaimableReason);
    }

    [Fact]
    public async Task Queue_projection_scopes_refusals_to_current_instances_and_tracks_fleet_coverage()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 6, 30, 0, TimeSpan.Zero));
        var laneEntry = time.GetUtcNow().UtcDateTime.AddHours(-2);
        SeedTask("AGT-7", enteredLaneAt: laneEntry);
        using var factory = BuildFactory(new CapturingLoggerProvider(), time);
        using var http = factory.CreateClient();
        var services = factory.Services;
        services.GetRequiredService<TaskScannerService>().ScanAllJobs();
        CreatePendingReviewAttempt(services.GetRequiredService<AttemptAuthorityService>(),
            "AGT-7", new string('7', 40), DotNetPlan());

        await RegisterAsync(http, RunnerId, "host-first", Instance, hasTools: false);
        await RegisterAsync(http, "second", "host-second", Instance, hasTools: true);
        var first = await ClaimAsync(http);
        var waiting = await WaitingAsync();
        Assert.Equal(laneEntry, waiting.LaneEntryAt);
        Assert.Equal(time.GetUtcNow().UtcDateTime, waiting.AttemptCreatedAt);
        Assert.Null(waiting.LastDeliveredClaim);
        var refusal = Assert.Single(waiting.Refusals);
        Assert.Equal(first.UnclaimableAttempts![0].AttemptId, refusal.AttemptId);
        Assert.Equal(RunnerId, refusal.ExecutorId);
        Assert.Equal(time.GetUtcNow().UtcDateTime, refusal.ObservedAt);
        Assert.Contains(new ReviewStepRequirement("verify-1", Contract.CapabilityProtocol.DotNet), refusal.Steps);
        Assert.Equal("one-host-refused", Assert.Single(waiting.Coverage).Status);

        await RegisterAsync(http, "second", "host-second", "restarted-without-tools", hasTools: false);
        Assert.Equal("incomplete-observations", Assert.Single((await WaitingAsync()).Coverage).Status);
        await ClaimAsync(http, "second", "restarted-without-tools");
        Assert.Equal("all-eligible-hosts-refused", Assert.Single((await WaitingAsync()).Coverage).Status);

        await RegisterAsync(http, "second", "host-second", "new-instance", hasTools: false);
        Assert.Equal("incomplete-observations", Assert.Single((await WaitingAsync()).Coverage).Status);
        Assert.Equal(RunnerId, Assert.Single((await WaitingAsync()).Refusals).ExecutorId);

        var restricted = services.GetRequiredService<QueueEvidenceProjection>().Read(project => project == "Other", 1);
        Assert.Empty(restricted.WaitingWork);
        Assert.Empty(restricted.StallEpisodes);

        async Task<WaitingWork> WaitingAsync()
        {
            var projection = await http.GetFromJsonAsync<QueueEvidenceResponse>("/api/watcher/queue-evidence");
            return Assert.Single(projection!.WaitingWork);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queue_projection_links_the_claim_to_the_latest_matching_checkout_repair(bool laterReceipt)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 6, 30, 0, TimeSpan.Zero));
        SeedTask("AGT-7");
        SeedTask("AGT-8");
        var claimCompletion = new ClaimResponseCompletion();
        using var factory = BuildFactory(new CapturingLoggerProvider(), time, claimCompletion);
        using var http = factory.CreateClient();
        var services = factory.Services;
        services.GetRequiredService<TaskScannerService>().ScanAllJobs();
        var authority = services.GetRequiredService<AttemptAuthorityService>();
        CreatePendingReviewAttempt(authority, "AGT-7", new string('7', 40), DotNetPlan());
        time.Advance(TimeSpan.FromSeconds(1));
        CreatePendingReviewAttempt(authority, "AGT-8", new string('8', 40), DotNetPlan());
        time.Advance(TimeSpan.FromMinutes(97) - TimeSpan.FromSeconds(1));
        var attempt = Assert.Single(authority.ListPendingReviewAttempts(), row => row.TaskKey == "AGT-7");
        var receiptDirectory = Path.Combine(_workspace, ".metadata", "review-claim-recovery");
        Directory.CreateDirectory(receiptDirectory);
        File.WriteAllText(Path.Combine(receiptDirectory, "checkout-repair.json"), JsonSerializer.Serialize(new
        {
            id = "checkout-repair",
            taskKey = attempt.TaskKey,
            attemptId = attempt.AttemptId,
            at = time.GetUtcNow().UtcDateTime,
            summary = "Lifted the review claim pause.",
            executorIds = new[] { RunnerId },
        }, JsonSerializerOptions.Web));

        var watchdog = services.GetRequiredService<AutoReviewQueueStagnationWatchdog>();
        watchdog.RefreshAndRepair(time.GetUtcNow().UtcDateTime);
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, "AGT-7");
        ReviewRoundBudgetStore.Record(folder, ReviewRoundBudgetLedger.Empty,
            new DeliveredReviewRound("review-delivered", ["code-quality"], []));
        var timeline = services.GetRequiredService<TimelineLog>();
        var receipt = Assert.Single(timeline.ReadAll(folder), row => row.Kind == TimelineEventKinds.ReviewClaimPauseScoped);
        Assert.True(timeline.Append(folder, receipt));
        Assert.True(timeline.Append(folder, receipt with
        {
            Details = new() { ["receiptId"] = "historical-receipt" },
            Ts = default,
        }));
        const string supersedingId = "later-checkout-repair";
        if (laterReceipt)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            var boundary = time.GetUtcNow().UtcDateTime;
            services.GetRequiredService<ReviewQueueEvidence>().ObserveStall(
                new AutoReviewQueueSnapshot { ObservedAt = boundary }, null);
            Assert.True(timeline.Append(folder, receipt with
            {
                Details = new(receipt.Details!) { ["receiptId"] = supersedingId },
                Ts = boundary,
            }));
        }

        var before = await http.GetFromJsonAsync<QueueEvidenceResponse>("/api/watcher/queue-evidence?includeRounds=true");
        Assert.All(before!.WaitingWork, row => Assert.Null(row.LaneEntryAt));
        var gap = Assert.Single(before.StallEpisodes, row => row.State is "open" or "resolved");
        Assert.Equal(TimeSpan.FromMinutes(97), gap.ObservedAt - gap.StartedAt);
        Assert.Equal(0, gap.ActiveJobs);
        var rounds = Assert.Single(before.ReviewRounds!, row => row.CardReference == "AGT-7");
        Assert.Equal(1, rounds.DeliveredCount);
        Assert.Equal("review-delivered", Assert.Single(rounds.Rounds).AttemptId);
        Assert.Empty(services.GetRequiredService<QueueEvidenceProjection>()
            .Read(project => project == "Other", 50, includeRounds: true).ReviewRounds!);
        var original = Assert.Single(before.StallEpisodes.SelectMany(row => row.Repairs), repair => repair.Id == receipt.Details!["receiptId"]);
        Assert.Equal("unconfirmed", original.Outcome);
        Assert.Null(before.StallEpisodes.Single(row => row.Id == "repair:historical-receipt").StartedAt);
        time.Advance(TimeSpan.FromSeconds(1));
        const string restarted = "review-host:restart";
        await RegisterAsync(http, RunnerId, "review-host", restarted, hasTools: true);
        Assert.Equal("claimed", (await ClaimAsync(http, instance: restarted)).Status);
        await claimCompletion.WaitAsync();
        watchdog.Refresh(time.GetUtcNow().UtcDateTime);

        var after = await http.GetFromJsonAsync<QueueEvidenceResponse>("/api/watcher/queue-evidence");
        var repairedEpisode = Assert.Single(after!.StallEpisodes, episode =>
            episode.Repairs.Any(repair => repair.Id == (laterReceipt ? supersedingId : original.Id)));
        var repaired = Assert.Single(repairedEpisode.Repairs);
        if (laterReceipt)
        {
            Assert.Equal($"repair:{supersedingId}", repairedEpisode.Id);
            var older = Assert.Single(after.StallEpisodes.SelectMany(row => row.Repairs), repair => repair.Id == original.Id);
            Assert.Equal("unconfirmed", older.Outcome);
            Assert.Null(older.NextDeliveredClaim);
        }
        Assert.Equal("claim-observed", repaired.Outcome);
        Assert.Equal(restarted, repaired.NextDeliveredClaim!.InstanceId);
        Assert.Equal(receipt.RunId, repaired.NextDeliveredClaim.AttemptId);
        Assert.Equal(repaired.NextDeliveredClaim, Assert.Single(after.WaitingWork).LastDeliveredClaim);
        Assert.All(after.StallEpisodes.Where(row => row.StartedAt is null && row.Id != repairedEpisode.Id).SelectMany(row => row.Repairs),
            repair => Assert.Equal("unconfirmed", repair.Outcome));
    }

    [Fact]
    public async Task Queue_projection_attributes_a_claim_to_the_latest_scoped_restart_even_across_cases()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 6, 30, 0, TimeSpan.Zero));
        SeedTask("AGT-7");
        var claimCompletion = new ClaimResponseCompletion();
        using var factory = BuildFactory(new CapturingLoggerProvider(), time, claimCompletion);
        using var http = factory.CreateClient();
        var services = factory.Services;
        services.GetRequiredService<TaskScannerService>().ScanAllJobs();
        CreatePendingReviewAttempt(services.GetRequiredService<AttemptAuthorityService>(),
            "AGT-7", new string('7', 40), DotNetPlan());
        SaveRestart("older", affectedCard: "AGT-7");
        SaveRestart("latest-match", affectedCard: "AGT-7");
        SaveRestart("unrelated", affectedCard: "AGT-8");
        await RegisterAsync(http, RunnerId, "review-host", Instance, hasTools: true);
        var claim = await ClaimAsync(http);
        Assert.Equal("claimed", claim.Status);
        await claimCompletion.WaitAsync();

        var response = await http.GetFromJsonAsync<QueueEvidenceResponse>("/api/watcher/queue-evidence");
        var effects = response!.StallEpisodes.ToDictionary(episode => episode.Id, episode => Assert.Single(episode.Repairs));
        Assert.Equal("unconfirmed", effects["older"].Outcome);
        Assert.Null(effects["older"].NextDeliveredClaim);
        Assert.Equal("claim-observed", effects["latest-match"].Outcome);
        Assert.Equal(claim.Attempt!.AttemptId, effects["latest-match"].NextDeliveredClaim!.AttemptId);
        Assert.Equal("unconfirmed", effects["unrelated"].Outcome);

        void SaveRestart(string id, string affectedCard)
        {
            var now = time.GetUtcNow().UtcDateTime;
            var subject = $"stall:review-host:review:{id}";
            services.GetRequiredService<WatcherCaseStore>().Save(_workspace, new WatcherCase
            {
                Id = id, Fingerprint = id, DetectorClass = "stall", Project = ProjectName,
                Subject = subject, SinceUtc = now, LastSeenUtc = now,
            });
            services.GetRequiredService<StallInterventionStore>().Save(new StallInterventionRecord
            {
                Id = $"si-{id}", WriteKey = id, CaseId = id, Subject = subject, Kind = "stall",
                Project = ProjectName, Host = "review-host", AffectedCards = [affectedCard],
                Action = StallInterventionActions.RestartService, Autonomy = "A1", Disposition = "Act",
                ReasonCode = "stalled", Status = StallInterventionStatuses.Verified, DecidedAtUtc = now,
                RestartObservedAtUtc = now, EffectObserved = true,
            });
            time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Watchdog_evidence_rolls_over_when_the_oldest_pending_attempt_changes(bool knownStart)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 6, 30, 0, TimeSpan.Zero));
        var evidence = new ReviewQueueEvidence(time);
        var now = time.GetUtcNow().UtcDateTime;
        DateTime? startedAt = knownStart ? now.AddMinutes(-30) : null;
        var first = new AutoReviewQueueSnapshot
        {
            ReviewClaimStagnant = true, OldestPendingAttemptId = "review-1",
            OldestPendingTaskKey = "AGT-7", ObservedAt = now,
        };
        evidence.ObserveStall(first, startedAt);
        time.Advance(TimeSpan.FromSeconds(1));
        var next = first with { OldestPendingAttemptId = "review-2", ObservedAt = time.GetUtcNow().UtcDateTime };
        evidence.ObserveStall(next, startedAt);

        Assert.Collection(evidence.Read(next.ObservedAt).Stalls,
            closed =>
            {
                Assert.Equal(first.OldestPendingAttemptId, closed.AttemptId);
                Assert.Equal(startedAt, closed.StartedAt);
                Assert.Equal(next.ObservedAt, closed.EndedAt);
            },
            open =>
            {
                Assert.Equal(next.OldestPendingAttemptId, open.AttemptId);
                Assert.Equal(startedAt, open.StartedAt);
                Assert.Null(open.EndedAt);
            });
    }

    [Fact]
    public async Task Queue_projection_rechecks_dependency_state_after_the_target_completes()
    {
        SeedTask("AGT-7", lane: TaskStates.Ready, dependsOn: "AGT-8");
        SeedTask("AGT-8", lane: TaskStates.Backlog);
        using var factory = BuildFactory(new CapturingLoggerProvider());
        using var http = factory.CreateClient();
        var services = factory.Services;
        var scanner = services.GetRequiredService<TaskScannerService>();
        scanner.ScanAllJobs();

        var before = await http.GetFromJsonAsync<QueueEvidenceResponse>("/api/watcher/queue-evidence");
        var blocked = Assert.Single(before!.WaitingWork);
        Assert.Equal("dependency", blocked.Cause);
        Assert.Equal(1, blocked.UnfulfilledDependencyCount);

        var source = Path.Combine(_watchPath, TaskStates.Backlog, "AGT-8");
        var target = Path.Combine(_watchPath, TaskStates.Completed, "AGT-8");
        Directory.Move(source, target);
        var taskJson = Path.Combine(target, "task.json");
        var metadata = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(taskJson))!;
        metadata["state"] = TaskStates.Completed;
        File.WriteAllText(taskJson, metadata.ToJsonString());
        scanner.MoveCoreFromFolder(source, target, _watchPath, ProjectName, TaskStates.Completed);
        var cache = services.GetRequiredService<TaskIndexCache>();
        cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);
        await cache.WaitForCurrentMutationPublicationAsync(CancellationToken.None);

        var after = await http.GetFromJsonAsync<QueueEvidenceResponse>("/api/watcher/queue-evidence");
        var ready = Assert.Single(after!.WaitingWork);
        Assert.Null(ready.Cause);
        Assert.Equal(0, ready.UnfulfilledDependencyCount);
    }

    private static async Task RegisterAsync(HttpClient http, string runnerId, string host, string instance, bool hasTools)
    {
        using var response = await http.PutAsJsonAsync($"/api/v1/runners/{runnerId}",
            new Contract.RegisterRunnerRequest(runnerId, host, instance, "1.0.0", Contract.TaskServerProtocol.Current,
                [.. RunnerProbe.ReviewRegistrationCapabilities(ReviewOptions(), onPath: _ => hasTools)]));
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task An_empty_queue_answers_the_typed_queue_empty_reason()
    {
        using var factory = BuildFactory(new CapturingLoggerProvider());
        using var http = factory.CreateClient();
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            new Contract.RegisterRunnerRequest(
                RunnerId, "review-host", Instance, "1.0.0", Contract.TaskServerProtocol.Current,
                [.. RunnerProbe.ReviewRegistrationCapabilities(ReviewOptions(), onPath: _ => false)]));
        registration.EnsureSuccessStatusCode();

        var claim = await ClaimAsync(http);

        Assert.Equal("empty", claim.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.QueueEmpty, claim.Reason);
        Assert.Null(claim.MissingCapabilities);
    }

    /// <summary>
    /// AGT-4653: a checkout-read failure used to pause the whole executor until
    /// the stagnation watchdog scoped it 20 minutes later (runner_5fcea8 idled
    /// 449 min on 2026-11-30). It now holds only the reviews that need checkout
    /// reads, at once and across a same-instance registration.
    /// </summary>
    [Fact]
    public async Task Checkout_failure_holds_only_reviews_that_need_checkout_reads()
    {
        SeedTask("AGT-7");
        SeedTask("AGT-8");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 6, 30, 0, TimeSpan.Zero));
        using var factory = BuildFactory(new CapturingLoggerProvider(), time);
        using var http = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        CreatePendingReviewAttempt(authority, "AGT-7", new string('7', 40), DotNetPlan());
        time.Advance(TimeSpan.FromSeconds(5));
        var checkoutPlan = new Contract.ReviewPlanDto(
            [new Contract.ReviewCommandDto("concept-fit", "concept-fit", "codex", [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect, CliType: "codex",
                RequiresCheckoutReads: true)],
            ["concept-fit"]);
        CreatePendingReviewAttempt(authority, "AGT-8", new string('8', 40), checkoutPlan);
        Assert.True(authority.SetReviewPriority("AGT-8", "urgent"));

        var runners = new[] { RunnerId, RunnerId + "-2" };
        foreach (var runner in runners)
        {
            await RegisterAsync(http, runner);
            var failed = await http.PostAsJsonAsync($"/api/v1/runners/{runner}/capability-failures",
                new Contract.CapabilityFailureRequest(runner, Instance, Contract.ReviewCapabilities.CodexCheckoutRead,
                    Contract.ReviewCheckoutReadPolicy.FailureClassification, "The Codex sandbox could not start.",
                    time.GetUtcNow().UtcDateTime, "checkout-failure"));
            failed.EnsureSuccessStatusCode();
            var response = (await failed.Content.ReadFromJsonAsync<Contract.CapabilityFailureResponse>())!;
            Assert.Equal(Contract.CapabilityHealthStates.Draining, response.HealthState);
            Assert.StartsWith("Only attempts that need this capability", response.Message);
        }
        // Containers can restart as the same PID. Full registration then
        // keeps the checkout failure of the existing instance.
        await RegisterAsync(http, runners[1]);

        var claim = await ClaimAsync(http);
        Assert.Equal("claimed", claim.Status);
        Assert.Equal("AGT-7", claim.Subject!.TaskId);
        var blocked = await ClaimAsync(http, runners[1]);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.UnclaimablePlanRequirements, blocked.Reason);
        Assert.Contains(Contract.ReviewCapabilities.CodexCheckoutRead, blocked.MissingCapabilities!);
        Assert.Equal("AGT-8", Assert.Single(authority.ListPendingReviewAttempts()).TaskKey);
    }

    /// <summary>
    /// AGT-4653 acceptance: a drained Codex capability blocks only the reviews
    /// that would launch Codex. The executor keeps claiming Claude-planned
    /// reviews instead of answering executor-paused for every claim.
    /// </summary>
    [Fact]
    public async Task Drained_codex_capability_still_lets_the_executor_claim_claude_planned_reviews()
    {
        SeedTask("AGT-7");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 6, 30, 0, TimeSpan.Zero));
        using var factory = BuildFactory(new CapturingLoggerProvider(), time);
        using var http = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        CreatePendingReviewAttempt(authority, "AGT-7", new string('7', 40), new Contract.ReviewPlanDto(
            [new Contract.ReviewCommandDto("concept-fit", "concept-fit", "claude", [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect, CliType: "claude")],
            ["concept-fit"]));
        var codex = Contract.CapabilityProtocol.CliExecution("codex");
        await RegisterAsync(http, RunnerId, Contract.ReviewCapabilities.SemanticReview,
            Contract.CapabilityProtocol.CliExecution("claude"), codex);
        Contract.CapabilityFailureResponse? response = null;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var failed = await http.PostAsJsonAsync($"/api/v1/runners/{RunnerId}/capability-failures",
                new Contract.CapabilityFailureRequest(RunnerId, Instance, codex, "ProcessStartFailed",
                    "codex exited before its first event.", time.GetUtcNow().UtcDateTime, $"codex-failure-{attempt}"));
            failed.EnsureSuccessStatusCode();
            response = await failed.Content.ReadFromJsonAsync<Contract.CapabilityFailureResponse>();
            time.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Equal(Contract.CapabilityHealthStates.Draining, response!.HealthState);

        var claim = await ClaimAsync(http);

        Assert.NotEqual(Contract.ReviewClaimEmptyReasons.ExecutorPaused, claim.Reason);
        Assert.Equal("claimed", claim.Status);
        Assert.Equal("AGT-7", claim.Subject!.TaskId);
    }

    /// <summary>
    /// Releases before AGT-4653 journaled a receipt when they lifted a
    /// checkout pause. A receipt left on disk is still published once to the
    /// card timeline and the operations feed after the upgrade.
    /// </summary>
    [Fact]
    public async Task A_journaled_checkout_pause_receipt_is_replayed_once_after_upgrade()
    {
        SeedTask("AGT-7");
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, "AGT-7");
        var receiptDirectory = Path.Combine(_workspace, ".metadata", "review-claim-recovery");
        Directory.CreateDirectory(receiptDirectory);
        var at = new DateTime(2026, 11, 30, 17, 49, 0, DateTimeKind.Utc);
        const string summary = "Lifted the review claim pause on runner_5fcea8 after the queue passed "
            + "20 minutes without a claim. Codex checkout reads remain blocked on those executors.";
        File.WriteAllText(Path.Combine(receiptDirectory, "receipt-1.json"), JsonSerializer.Serialize(new
        {
            id = "receipt-1", taskKey = "AGT-7", attemptId = "review_legacy", watchPath = _watchPath,
            jobId = "AGT-7", at, summary,
        }, JsonSerializerOptions.Web));

        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 6, 0, 0, TimeSpan.Zero));
        using var factory = BuildFactory(new CapturingLoggerProvider(), time);
        using var http = factory.CreateClient();
        var watchdog = factory.Services.GetRequiredService<AutoReviewQueueStagnationWatchdog>();
        watchdog.RefreshAndRepair(time.GetUtcNow().UtcDateTime);
        watchdog.RefreshAndRepair(time.GetUtcNow().UtcDateTime);

        var receipt = Assert.Single(factory.Services.GetRequiredService<TimelineLog>().ReadAll(folder),
            item => item.Kind == TimelineEventKinds.ReviewClaimPauseScoped);
        Assert.Equal("review_legacy", receipt.RunId);
        var feed = await http.GetFromJsonAsync<JsonElement>($"/api/runner/{ProjectName}/orchestrator-log");
        var entries = feed.GetProperty("entries").Deserialize<OrchestratorLogEntry[]>(JsonSerializerOptions.Web)!;
        var replayed = Assert.Single(entries,
            item => item.Topic == OrchestratorLogTopics.Recovery && item.Summary == summary);
        Assert.Equal("AGT-7", replayed.JobId);
        Assert.Equal("receipt-1", replayed.ReceiptId);
        Assert.Empty(Directory.EnumerateFiles(receiptDirectory));
    }

    private static async Task RegisterAsync(HttpClient http, string runner, params string[] extra)
    {
        var registration = await http.PutAsJsonAsync($"/api/v1/runners/{runner}",
            new Contract.RegisterRunnerRequest(runner, "review-host", Instance, "1.0.0",
                Contract.TaskServerProtocol.Current,
                [Contract.ReviewCapabilities.ReviewExecutor, Contract.ReviewCapabilities.BaselineComparison,
                    Contract.ReviewCapabilities.DependencyPreparation, Contract.ReviewCapabilities.LibraryStepV1,
                    Contract.ReviewCapabilities.ToolStepDependencies,
                    Contract.ReviewCapabilities.GitMaterialization, Contract.CapabilityProtocol.DotNet,
                    .. extra]));
        registration.EnsureSuccessStatusCode();
    }

    [Fact]
    public void Unclaimable_log_repeats_an_attempt_only_after_its_reason_changes()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 9, 27, 15, 8, 0, TimeSpan.Zero));
        var logs = new CapturingLoggerProvider();
        var log = new ReviewClaimUnclaimableLog(logs.CreateLogger<ReviewClaimUnclaimableLog>(), time);
        Contract.ReviewUnclaimableAttemptDto[] attempts =
            [new("review-1", "AGT-1", time.GetUtcNow().UtcDateTime, [Contract.CapabilityProtocol.Node])];

        Assert.Equal(1, log.Record("reviewer", attempts));
        time.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(0, log.Record("reviewer", attempts));
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, log.Record("another-reviewer", attempts));
        Assert.Equal(1, log.Record("reviewer", attempts, "model-acceptance:claude:claude-opus-5-5 unknown"));
        Assert.Equal(0, log.Record("another-reviewer", attempts, "model-acceptance:claude:claude-opus-5-5 unknown"));
        Assert.Equal("model-acceptance:claude:claude-opus-5-5 unknown", log.Latest("review-1")!.Reason);
        Assert.Equal([Contract.CapabilityProtocol.Node], log.Latest("review-1")!.MissingCapabilities);
    }

    [Fact]
    public void Concurrent_unclaimable_records_log_once_per_attempt_and_state()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 9, 27, 15, 8, 0, TimeSpan.Zero));
        var logs = new CapturingLoggerProvider();
        var log = new ReviewClaimUnclaimableLog(logs.CreateLogger<ReviewClaimUnclaimableLog>(), time);
        Contract.ReviewUnclaimableAttemptDto[] attempts =
            [new("review-parallel", "AGT-1", time.GetUtcNow().UtcDateTime, [Contract.CapabilityProtocol.Node])];

        var recorded = 0;
        Parallel.For(0, 64, _ => Interlocked.Add(ref recorded, log.Record("reviewer", attempts)));
        Assert.Equal(1, recorded);
        Assert.Single(logs.Messages, message => message.Contains("review-claim-unclaimable", StringComparison.Ordinal));

        time.Advance(TimeSpan.FromHours(1));
        Parallel.For(0, 64, _ => Interlocked.Add(ref recorded, log.Record("reviewer", attempts)));
        Assert.Equal(1, recorded);

        Parallel.For(0, 64, _ => Interlocked.Add(ref recorded,
            log.Record("reviewer", attempts, "model-acceptance:claude:claude-opus-5-5 unknown")));
        Assert.Equal(2, recorded);
        Assert.Equal(2, logs.Messages.Count(message => message.Contains("review-claim-unclaimable", StringComparison.Ordinal)));
    }

    [Fact]
    public void Review_quota_admission_logs_once_per_attempt_and_decision_change()
    {
        SeedTask("AGT-10");
        var logs = new CapturingLoggerProvider();
        using var factory = BuildFactory(logs);
        using var http = factory.CreateClient();
        var info = factory.Services.GetRequiredService<TaskScannerService>().FindJob("AGT-10", _watchPath)!;
        var recorder = factory.Services.GetRequiredService<QuotaAdmissionRecorder>();
        var waiting = new QuotaAdmissionPlan(
            QuotaAdmissionOutcome.Wait, "claude", "claude-opus-5-5", "high", false,
            "waiting: model is not accepted by the claiming host", null, null);
        var ready = waiting with
        {
            Outcome = QuotaAdmissionOutcome.LaunchPrimary,
            Reason = "launch: quota ok",
        };

        recorder.EmitAdmissionDecision(info, waiting, "review-claim", "attempt-1");
        recorder.EmitAdmissionDecision(info, waiting, "review-claim", "attempt-1");
        recorder.EmitAdmissionDecision(info, waiting, "review-claim", "attempt-2");
        recorder.EmitAdmissionDecision(info, ready, "review-claim", "attempt-1");
        recorder.EmitAdmissionDecision(info, waiting, "review-claim", "attempt-1");

        var admissionMessages = logs.Messages.Where(message =>
            message.Contains("cli_quota_admission_decision source=\"review-claim\"", StringComparison.Ordinal)).ToArray();
        Assert.Equal(4, admissionMessages.Length);
    }

    // ---- stagnation policy matrix -----------------------------------------

    public static TheoryData<int, int?, int?, int, bool> StagnationCases => new()
    {
        // pending, oldestCreatedMinutesAgo, lastClaimMinutesAgo, thresholdMinutes, stagnant
        { 0, null, null, 20, false },
        { 1, 25, null, 20, true },
        { 1, 19, null, 20, false },
        { 3, 600, 21, 20, true },
        { 3, 600, 5, 20, false },
        // A fresh attempt behind a long-idle lane gets the full threshold.
        { 1, 5, 600, 20, false },
    };

    [Theory]
    [MemberData(nameof(StagnationCases))]
    public void Review_claim_stagnation_policy_matrix(
        int pending, int? oldestMinutesAgo, int? lastClaimMinutesAgo, int thresholdMinutes, bool stagnant)
    {
        var now = new DateTime(2026, 9, 28, 14, 0, 0, DateTimeKind.Utc);
        var activity = new ReviewClaimActivity(
            pending,
            pending > 0 ? "review-1" : null,
            pending > 0 ? "AGT-1" : null,
            oldestMinutesAgo is { } oldest ? now.AddMinutes(-oldest) : null,
            lastClaimMinutesAgo is { } claim ? now.AddMinutes(-claim) : null);

        var verdict = ReviewClaimStagnationPolicy.Evaluate(activity, now, TimeSpan.FromMinutes(thresholdMinutes));

        Assert.Equal(stagnant, verdict.IsStagnant);
    }

    // ---- alarm names the oldest pending attempt and the reason ------------

    [Fact]
    public async Task Lane_drain_alarm_names_the_oldest_pending_attempt_and_its_unclaimable_reason()
    {
        var now = new DateTime(2026, 9, 28, 14, 0, 0, DateTimeKind.Utc);
        SeedTask("AGT-9");
        var authority = NewAuthority(() => now.AddHours(-2));
        CreatePendingReviewAttempt(authority, "AGT-9", new string('9', 40), DotNetPlan());
        var logs = new CapturingLoggerProvider();
        var unclaimable = new ReviewClaimUnclaimableLog(NullLogger<ReviewClaimUnclaimableLog>.Instance);
        unclaimable.Record(RunnerId, authority.ListUnclaimableReviews(new HashSet<string>(StringComparer.Ordinal)
        {
            Contract.ReviewCapabilities.LibraryStepV1,
            Contract.ReviewCapabilities.BaselineComparison,
        }));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = ProjectName,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = _watchPath,
        }).Build();
        var watchdog = new AutoReviewQueueStagnationWatchdog(
            new AutoReviewPostProcessingQueue(), authority, unclaimable, new AutoReviewStatusSnapshot(),
            configuration, NullLogger<AutoReviewQueueStagnationWatchdog>.Instance);
        var scanner = new TaskScannerService(
            configuration,
            NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration));
        var orchestratorLog = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var service = new PipelineHealthService(
            new PipelineHealthDetector(),
            scanner,
            new TimelineLog(NullLogger<TimelineLog>.Instance),
            orchestratorLog,
            logs.CreateLogger<PipelineHealthService>(),
            watchdog);

        await service.EvaluateAsync(now);

        var alarm = Assert.Single(logs.Messages, message =>
            message.Contains("pipeline_health_alarm kind=lane-drain-stalled", StringComparison.Ordinal)
            && message.Contains("review attempt", StringComparison.Ordinal));
        var attemptId = Assert.Single(authority.ListPendingReviewAttempts()).AttemptId;
        Assert.Contains(attemptId, alarm, StringComparison.Ordinal);
        Assert.Contains("unclaimable-plan-requirements", alarm, StringComparison.Ordinal);
        Assert.Contains(Contract.CapabilityProtocol.DotNet, alarm, StringComparison.Ordinal);
        var entry = Assert.Single(orchestratorLog.Read(_watchPath), item =>
            item.Summary.Contains("review attempt", StringComparison.Ordinal));
        Assert.Equal("AGT-9", entry.JobId);
        Assert.Equal("alarm", service.Snapshot(ProjectName, now)!.Status);
    }

    // ---- helpers -----------------------------------------------------------

    private static Contract.ReviewPlanDto DotNetPlan()
        => new(
            [new Contract.ReviewCommandDto("verify-1", "build-tests", "sh", ["-lc", "dotnet test"],
                TimeoutSeconds: 120, CompareToBaseline: true)],
            ["build-tests"],
            LibraryVersion: Contract.ReviewLibraryStepPolicy.Version);

    private static RunnerOptions ReviewOptions(IReadOnlyList<string>? requiredCapabilities = null) => new()
    {
        RequiredCapabilities = requiredCapabilities ?? [],
        ServerUrl = "http://127.0.0.1:5031",
        RunnerId = RunnerId,
        RunnerName = RunnerId,
        Hostname = "review-host",
        BackendName = "test",
        Role = "review",
        WorkDir = Path.GetTempPath(),
        BaseBranch = "main",
        ClaudeCliBin = "sh",
    };

    private AttemptAuthorityService NewAuthority(Func<DateTime>? now = null)
    {
        Directory.CreateDirectory(_workspace);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace,
        }).Build();
        return new AttemptAuthorityService(config, NullLogger<AttemptAuthorityService>.Instance, now);
    }

    private static void CreatePendingReviewAttempt(
        AttemptAuthorityService authority, string taskKey, string sha, Contract.ReviewPlanDto plan)
    {
        var run = authority.AcquireRun(
            taskKey, ProjectName, null, "coding-runner", "coding-host", 60, "acquire-" + taskKey).RunAttempt!;
        var envelope = new Contract.ImmutableResultEnvelope(
            run.RepositoryId, run.AttemptId, new string('0', 40), sha,
            "refs/agent-studio/results/" + run.AttemptId, null, new string('1', 64));
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle-" + taskKey),
            Outcome = "done",
            ResultSha = sha,
            ResultEnvelope = envelope,
            ResultEnvelopeDigest = Contract.ResultEnvelopeDigest.Compute(envelope),
        });
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, ProjectName, sha, run.AttemptId, "requirements-hash", "policy-hash", [],
            "review-create-" + taskKey, Plan: plan));
        Assert.True(created.Accepted, created.Message);
    }

    private static void Write(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private void SeedTask(string taskKey, string lane = TaskStates.AutoReview, DateTime? enteredLaneAt = null, string? dependsOn = null)
    {
        var taskFolder = Path.Combine(_watchPath, lane, taskKey);
        Directory.CreateDirectory(taskFolder);
        File.WriteAllText(
            Path.Combine(taskFolder, "task.json"),
            JsonSerializer.Serialize(new
            {
                id = taskKey,
                key = taskKey,
                title = "Unclaimable review",
                state = lane,
                enteredLaneAt,
                references = new { dependsOn = dependsOn is null ? [] : new[] { new { key = dependsOn } } },
                order = 1,
                agent = "codex",
                kind = TaskKinds.Task,
            }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        File.WriteAllText(Path.Combine(taskFolder, "prompt.md"), "Review the delivery.");
        File.WriteAllText(Path.Combine(taskFolder, "status.md"), "Result: pending.");
    }

    private static async Task<Contract.ReviewClaimResponse> ClaimAsync(HttpClient http, string runnerId = RunnerId, string instance = Instance)
    {
        var response = await http.PostAsJsonAsync(
            $"/api/v1/runners/{runnerId}/review-claims",
            new Contract.ReviewClaimRequest(runnerId, instance, 120, 1));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
    }

    private WebApplicationFactory<Program> BuildFactory(CapturingLoggerProvider logs, TimeProvider? time = null,
        ClaimResponseCompletion? claimCompletion = null) =>
        new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                if (claimCompletion is not null)
                    builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(claimCompletion));
                if (time is not null)
                    builder.ConfigureServices(services =>
                    {
                        services.AddSingleton(time);
                        services.AddSingleton(provider => new AttemptAuthorityService(
                            provider.GetRequiredService<IConfiguration>(),
                            provider.GetRequiredService<ILogger<AttemptAuthorityService>>(),
                            () => time.GetUtcNow().UtcDateTime));
                    });
                builder.ConfigureLogging(logging =>
                {
                    logging.SetMinimumLevel(LogLevel.Information);
                    logging.AddProvider(logs);
                });
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _workspace,
                        ["WatchPaths:0:Name"] = ProjectName,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _watchPath,
                        ["WatchPaths:0:RepositoryPath"] = _watchPath,
                        ["ReviewDecisionOrchestrator:Enabled"] = "false",
                    }));
            });

    private sealed class ClaimResponseCompletion : IStartupFilter
    {
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitAsync() => _completed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, downstream) =>
            {
                if (HttpMethods.IsPost(context.Request.Method)
                    && context.Request.Path == $"/api/v1/runners/{RunnerId}/review-claims")
                {
                    // Callbacks run in reverse registration order, after the response body reaches the client.
                    // Register before the endpoint so its delivery evidence is recorded before this signal.
                    context.Response.OnCompleted(() =>
                    {
                        _completed.TrySetResult();
                        return Task.CompletedTask;
                    });
                }
                return downstream(context);
            });
            next(app);
        };
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get { lock (_messages) return _messages.ToArray(); }
        }

        public ILogger CreateLogger(string categoryName) => new Capturing(_messages);

        public ILogger<T> CreateLogger<T>() => new Capturing<T>(_messages);

        public void Dispose()
        {
        }

        private class Capturing(List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel)) return;
                lock (messages) messages.Add(formatter(state, exception));
            }
        }

        private sealed class Capturing<T>(List<string> messages) : Capturing(messages), ILogger<T>;
    }
}
