extern alias Runner;

using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AgentStudio.Cli;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Runner;
using AgentStudio.RunnerProtocol;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;
using RClaimResponse = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimResponse;
using RClaimStatus = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus;
using RClient = Runner::AgentRunner.TaskServerClient;
using Wire = AgentStudio.TaskServer.Contracts.RunnerWire;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5481: a Codex card is claimed only on a host with a free Codex sign-in,
/// and a run that waited too long for one gives the card back unchanged.
/// </summary>
public sealed partial class LeasePlacementEndpointsTests
{
    private const string SecondRunner = "second-runner";
    private const string AllInUse = "All places for Codex sign-ins on the connected hosts are in use. "
        + "On test-host, coding runs use 1 place and reviews use 0 places.";

    /// <summary>The clock of the server under test, so a report is fresh when the claim reads it.</summary>
    private TimeProvider? _hostClock;

    [Theory]
    [InlineData(CliTypes.Claude, ModelIds.ClaudeOpus56, CliTypes.Codex, ModelIds.Gpt62Sol)]
    [InlineData(CliTypes.Codex, ModelIds.Gpt62Sol, CliTypes.Claude, ModelIds.ClaudeOpus56)]
    [InlineData(CliTypes.Codex, ModelIds.Gpt62Sol, CliTypes.Codex, ModelIds.Gpt62Sol)]
    [InlineData(CliTypes.Claude, ModelIds.ClaudeOpus56, null, null)]
    public async Task Immediate_claim_uses_the_continue_route_or_keeps_the_card_route(
        string previousCli, string previousModel, string? cliType, string? model)
    {
        SeedReviewedRound(previousCli, previousModel);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseRoundHostAsync(http, client, "ok");

        await ContinueReviewedRoundAsync(factory, http, cliType, model);
        var claim = await ClaimWithSuccessfulPreflightAsync(client, Claim("round"));

        Assert.Equal("LP-ROUND", KeyOf(claim));
        Assert.Equal((cliType ?? previousCli, model ?? previousModel, cliType is null ? "medium" : "high"),
            (claim.RunSpec!.CliType, claim.RunSpec.Model, claim.RunSpec.ThinkingLevel));
        Assert.Equal("Check the result again.", claim.RunSpec.FollowUp!.Prompt.Trim());
        Assert.Null(LatestRun("LP-ROUND").RouteChange);
        if (cliType is null) return;

        // A redelivery reads the consumed prompt from disk. Even a leftover
        // quota marker from the last run must not change the already granted run.
        QuotaFallbackMarker.Write(Path.Combine(_watchPath, TaskStates.Progress, "LP-ROUND"),
            new QuotaFallbackRecord { CliType = previousCli, Model = previousModel, ThinkingLevel = "medium" });
        var replay = await client.ClaimAsync(Claim("round"), CancellationToken.None);
        Assert.Equal(claim.Lease!.AttemptId, replay.Lease!.AttemptId);
        Assert.Equal((cliType, model, "high"), (replay.RunSpec!.CliType, replay.RunSpec.Model, replay.RunSpec.ThinkingLevel));
        Assert.Equal(claim.RunSpec.FollowUp.Prompt, replay.RunSpec.FollowUp!.Prompt);
    }

    [Theory]
    [InlineData("worker-lost", false)]
    [InlineData("revoke", false)]
    [InlineData("timeout", false)]
    [InlineData("worker-lost", true)]
    public async Task Interrupted_follow_up_keeps_its_route_until_a_session_is_captured(string outcome, bool restart)
    {
        SeedReviewedRound(CliTypes.Claude, ModelIds.ClaudeOpus56);
        using (var factory = BuildFactory())
        {
            using var http = factory.CreateClient();
            using var client = new RClient(http, RunnerId);
            await PrepareSignInHostAsync(client, http, factory);
            await AdvertiseRoundHostAsync(http, client, "ok");
            await ContinueReviewedRoundAsync(factory, http, CliTypes.Codex, ModelIds.Gpt62Sol);
            var first = await ClaimWithSuccessfulPreflightAsync(client, Claim("first-round"));
            Assert.Equal("LP-ROUND", KeyOf(first));
            Assert.Equal(ModelIds.Gpt62Sol, first.RunSpec!.Model);
            var lease = first.Lease!;
            await RenewAsync(http, first, null, first.RunSpec.FollowUp!.PromptSha256);
            Assert.Null(factory.Services.GetRequiredService<TaskMutationService>().ReadStashedPendingIntent(
                Path.Combine(_watchPath, TaskStates.Progress, "LP-ROUND")));
            if (outcome == "revoke")
            {
                var move = await http.PostAsJsonAsync($"/api/tasks/LP-ROUND/move?watchPath={Uri.EscapeDataString(_watchPath)}",
                    new { targetState = TaskStates.Ready, runIntent = "revoke" });
                Assert.True(move.IsSuccessStatusCode, await move.Content.ReadAsStringAsync());
            }
            else
            {
                const string branch = "agent-studio/salvage/host/LP-ROUND/fence-1";
                var sha = new string('a', 40);
                if (outcome == "timeout")
                {
                    var completed = await client.CompleteRunAsync(new Wire.RemoteRunCompletionRequest(
                        lease.TaskKey, lease.LeaseId, lease.FencingToken, RunnerId, "unknown", "Timeout",
                        Source: ProjectName, AttemptId: lease.AttemptId, AuthorityEpoch: lease.AuthorityEpoch,
                        IdempotencyKey: "timeout-round", SalvageBranch: branch, SalvageCommitSha: sha,
                        ResultSha: sha, BaseSha: new string('b', 40), AttemptChainId: lease.LeaseId,
                        ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(lease.AttemptId!, lease.FencingToken, sha),
                        ArtifactManifestDigest: new string('d', 64)),
                        CancellationToken.None);
                    Assert.True(completed?.TargetState == TaskStates.Ready, completed?.Message);
                    Assert.Contains("Automatic continuation", completed!.Message);
                }
                (await http.PostAsJsonAsync("/api/runner/lease/release", new Wire.RunLeaseReleaseRequest(
                    lease.TaskKey, lease.LeaseId, lease.FencingToken, RunnerId, lease.AttemptId, lease.AuthorityEpoch,
                    "release-round", outcome, SalvageBranch: branch, SalvageCommitSha: sha))).EnsureSuccessStatusCode();
            }
            var readyCard = factory.Services.GetRequiredService<TaskScannerService>().FindJob("LP-ROUND", _watchPath)!;
            Assert.Equal(TaskStates.Ready, readyCard.State);
            Assert.False(readyCard.PendingIntent?.UseCardRoute == true);
            var local = CodingSelectionCalls.For(readyCard, ProjectName, 0, _hostClock!.GetUtcNow().UtcDateTime, null);
            Assert.Null(local.Request.Continuation);
            Assert.Equal(ModelIds.Gpt62Sol, local.Request.Pins.Model);
            if (!restart)
            {
                CheckRetry(await client.ClaimAsync(Claim("retry"), CancellationToken.None));
                return;
            }
        }

        using var restarted = BuildFactory();
        using var nextHttp = restarted.CreateClient();
        using var nextClient = new RClient(nextHttp, RunnerId);
        await PrepareSignInHostAsync(nextClient, nextHttp, restarted);
        await AdvertiseRoundHostAsync(nextHttp, nextClient, "ok");
        CheckRetry(await ClaimWithSuccessfulPreflightAsync(nextClient, Claim("after-restart")));

        void CheckRetry(RClaimResponse retry)
        {
            Assert.Equal("LP-ROUND", KeyOf(retry));
            Assert.Null(retry.PreviousSession);
            if (outcome != "revoke") Assert.Equal(new string('a', 40), retry.ContinuationBaseSha);
            Assert.Equal((CliTypes.Codex, ModelIds.Gpt62Sol, "high"),
                (retry.RunSpec!.CliType, retry.RunSpec.Model, retry.RunSpec.ThinkingLevel));
        }
    }

    [Theory]
    [InlineData(CliTypes.Codex)]
    [InlineData(CliTypes.Claude)]
    public async Task Continue_checks_capacity_on_the_requested_provider(string cli)
    {
        var codex = cli == CliTypes.Codex;
        if (codex) SeedReviewedRound(CliTypes.Claude, ModelIds.ClaudeOpus56);
        else SeedReviewedRound(CliTypes.Codex, ModelIds.Gpt62Sol);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseRoundHostAsync(http, client, codex ? "busy" : "ok");
        if (!codex)
        {
            factory.Services.GetRequiredService<ModelSelectionPolicyStore>().SetClaudeParallelLimit(1, _ => { });
            var leases = factory.Services.GetRequiredService<RunLeaseService>();
            Assert.True(leases.TryAcquire(new RunLeaseAcquireRequest("OTHER-1", SecondRunner, "other",
                "other-host", 1, "remote", 600), null, new ProviderLeaseUse(CliTypes.Claude, null)).Granted);
        }

        await ContinueReviewedRoundAsync(factory, http, cli, codex ? ModelIds.Gpt62Sol : ModelIds.ClaudeOpus56);
        var result = await client.ClaimAsync(Claim("held"), CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, result.Status);
        Assert.Null(QuotaFallbackMarker.TryRead(Path.Combine(_watchPath, TaskStates.Ready, "LP-ROUND")));
        var card = await TaskAsync(http, "LP-ROUND");
        Assert.Equal(TaskStates.Ready, (string?)card["state"]);
        if (codex) Assert.Contains("coding runs use 0 places and reviews use 0 places", (string?)card["waitingReason"]);
        else Assert.Contains(ClaudeParallelCap.Code, (string?)card["waitingReason"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, System.Net.HttpStatusCode.Conflict, "card-route-refused")]
    [InlineData(false, System.Net.HttpStatusCode.BadRequest, "invalid-continue-route")]
    public async Task Refused_route_does_not_queue_the_prompt_or_promote_the_card(
        bool busy, System.Net.HttpStatusCode status, string error)
    {
        SeedReviewedRound(CliTypes.Claude, ModelIds.ClaudeOpus56);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var card = Assert.IsType<TaskInfo>(scanner.FindJob("LP-ROUND", _watchPath));
        using var mark = busy ? LeaseEndpoints.TryEnterCardAdmission(card, "another route edit", out _) : null;
        if (busy) Assert.NotNull(mark);

        await ContinueReviewedRoundAsync(factory, http, CliTypes.Codex,
            busy ? ModelIds.Gpt62Sol : ModelIds.ClaudeOpus56, status, error);

        var current = scanner.FindJob("LP-ROUND", _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, current.State);
        Assert.Equal((CliTypes.Claude, ModelIds.ClaudeOpus56), (current.CliType, current.Model));
        Assert.Null(current.PendingIntent);
        Assert.NotNull(QuotaFallbackMarker.TryRead(current.FolderPath));
    }

    private void SeedQuotaFallback()
    {
        SeedReviewedRound(CliTypes.Claude, ModelIds.ClaudeOpus56);
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, "LP-ROUND");
        PatchCard(folder, card =>
        {
            card["cliType"] = CliTypes.Codex;
            card["agent"] = CliTypes.Codex;
            card["model"] = ModelIds.Gpt62Sol;
            card["thinkingLevel"] = "high";
            card["pinMode"] = "preference";
        });
        var previous = new SessionEvent
        {
            RunAttemptId = "run_earlier", Kind = "start", Cli = "remote-runner", ExecutionCli = CliTypes.Claude,
            Model = ModelIds.ClaudeOpus56, ThinkingLevel = "medium", CapturedSessionId = "fixture-session",
            RouteChange = "claude / " + ModelIds.ClaudeOpus56 + " / medium. The previous provider reached its quota.",
            Result = "done",
        };
        var path = TaskPaths.SessionEventsLog(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(previous,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) + "\n");
    }

    [Fact]
    public async Task Review_follow_up_returns_to_Codex_after_a_Claude_quota_fallback()
    {
        SeedQuotaFallback();
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseRoundHostAsync(http, client, "ok");
        await ContinueReviewedRoundAsync(factory, http, null, null);
        var claim = await ClaimWithSuccessfulPreflightAsync(client, Claim("review-return"));

        Assert.Equal("LP-ROUND", KeyOf(claim));
        Assert.Equal((CliTypes.Codex, ModelIds.Gpt62Sol, "high"),
            (claim.RunSpec!.CliType, claim.RunSpec.Model, claim.RunSpec.ThinkingLevel));
        Assert.Null(claim.PreviousSession);
        Assert.Equal("card-route-available", claim.FreshRunReason);
        var run = LatestRun("LP-ROUND");
        Assert.Contains("codex / " + ModelIds.Gpt62Sol + " / high", run.RouteChange);
        Assert.Contains("Started a fresh session", run.RouteChange);
        var replay = await client.ClaimAsync(Claim("review-return"), CancellationToken.None);
        Assert.Equal(claim.Lease!.AttemptId, replay.Lease!.AttemptId);
        Assert.Equal(claim.FreshRunReason, replay.FreshRunReason);
        Assert.Null(replay.PreviousSession);
    }

    [Fact]
    public async Task Busy_Codex_continues_the_Claude_substitute_session()
    {
        SeedQuotaFallback();
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseRoundHostAsync(http, client, "busy");
        await ContinueReviewedRoundAsync(factory, http, null, null);
        var claim = await ClaimWithSuccessfulPreflightAsync(client, Claim("review-busy"));

        Assert.Equal("LP-ROUND", KeyOf(claim));
        Assert.Equal(CliTypes.Claude, claim.RunSpec!.CliType);
        Assert.Equal("fixture-session", claim.PreviousSession?.CapturedSessionId);
        Assert.Null(claim.FreshRunReason);
    }

    [Fact]
    public void Quota_hold_keeps_the_substitute_until_the_card_route_passes_admission()
    {
        SeedQuotaFallback();
        using var factory = BuildFactory();
        var services = factory.Services;
        var card = services.GetRequiredService<TaskScannerService>().FindJob("LP-ROUND", _watchPath)!;
        var service = services.GetRequiredService<IModelSelectionService>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var coding = CodingSelectionCalls.For(card, ProjectName, 0, now, null, preview: true);
        QuotaAdmissionPlan Select(int used) => service.Select(coding with
        {
            SnapshotOverride = cli => new QuotaSnapshot
            {
                CliType = cli!, FetchedAt = now,
                Windows = [new QuotaWindow { Label = "Weekly", UsedPct = cli == CliTypes.Codex ? used : 10,
                    ResetAt = now.AddDays(1) }],
            },
        }).Admission;

        var held = Select(100);
        Assert.True(held.ShouldLaunch, held.Reason);
        Assert.Equal(CliTypes.Claude, held.CliType);
        Assert.True(held.ContinuesSession);
        var recovered = Select(10);
        Assert.Equal(CliTypes.Codex, recovered.CliType);
        Assert.True(recovered.ReturnedToCardRoute);
        Assert.False(recovered.ContinuesSession);
    }

    private void SeedReviewedRound(string cli, string model)
    {
        SeedTask(TaskStates.HumanReview, "LP-ROUND");
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, "LP-ROUND");
        PatchCard(folder, card =>
        {
            card["cliType"] = cli;
            card["agent"] = cli;
            card["model"] = model;
            card["thinkingLevel"] = "medium";
        });
        SessionContinuationLedgerStore.Append(folder, new Contract.SessionContinuationLedgerEntry(
            "run_earlier", "LP-ROUND", cli, "repo", "/worktree", "branch", null, null, null, null,
            "fixture-session", "fresh-run", null, false, 0, null, null, null, null, null,
            new DateTime(2026, 12, 28, 3, 0, 0, DateTimeKind.Utc), Model: model, ThinkingLevel: "medium"));
        QuotaFallbackMarker.Write(folder, new QuotaFallbackRecord { CliType = cli, Model = model, ThinkingLevel = "medium" });
    }

    private async Task ContinueReviewedRoundAsync(WebApplicationFactory<Program> factory, HttpClient http,
        string? cliType, string? model, System.Net.HttpStatusCode expected = System.Net.HttpStatusCode.Accepted,
        string? error = null)
    {
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        Assert.True(factory.Services.GetRequiredService<TaskRunnerService>()
            .EnsureRunner(scanner.GetWatchPaths().Single(entry => entry.Name == ProjectName)));
        using var response = await http.PostAsJsonAsync($"/api/tasks/LP-ROUND/continue?project={ProjectName}",
            new { prompt = "Check the result again.", cliType, model, thinkingLevel = cliType is null ? null : "high" });
        Assert.Equal(expected, response.StatusCode);
        if (error is not null)
            Assert.Equal(error, (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]);
    }

    [Fact]
    public async Task Partial_occupancy_survives_the_report_and_a_new_lease_takes_the_last_place()
    {
        SeedCodexTask("LP-X-1", 1);
        SeedCodexTask("LP-X-2", 2);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseHostAsync(http, client, RunnerId, CurrentCodingRoutes(), ["ok"], placesInUse: 2, placeLimit: 3);
        var rejected = await Assert.ThrowsAsync<HttpRequestException>(() =>
            AdvertiseHostAsync(http, client, RunnerId, CurrentCodingRoutes(), ["busy"], placesInUse: 1, placeLimit: 3));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("LP-X-1", KeyOf(await ClaimWithSuccessfulPreflightAsync(client, Claim("x1"))));
        Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(Claim("full"), CancellationToken.None)).Status);
        Assert.Contains("coding runs use 1 place and reviews use 0 places", (string?)(await TaskAsync(http, "LP-X-2"))["waitingReason"]);

        await AdvertiseHostAsync(http, client, RunnerId, CurrentCodingRoutes(), ["ok"], placesInUse: 1, placeLimit: 3);
        Assert.Equal("LP-X-2", KeyOf(await client.ClaimAsync(Claim("x2"), CancellationToken.None)));
    }

    [Fact]
    public async Task One_sign_in_carries_one_codex_card_and_the_host_gets_the_next_claude_card()
    {
        SeedCodexTask("LP-X-1", 1);
        SeedCodexTask("LP-X-2", 2);
        SeedTask(TaskStates.Ready, "LP-C-3", 3);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseSignInsAsync(http, client, RunnerId, "ok");

        // The legacy registration has no central limit capability. Its single free place still admits a card.
        var view = await http.GetFromJsonAsync<CodexRunsPerSignInResponse>(CodexRunsPerSignInEndpoints.Path);
        Assert.Equal("not-updated", Assert.Single(view!.Hosts).State);

        // Both claims read the same capability report, which calls the entry free.
        Assert.Equal("LP-X-1", KeyOf(await ClaimWithSuccessfulPreflightAsync(client, Claim("x1"))));
        Assert.Equal("LP-C-3", KeyOf(await client.ClaimAsync(Claim("c3"), CancellationToken.None)));
        Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(Claim("none"), CancellationToken.None)).Status);

        var waiting = await TaskAsync(http, "LP-X-2");
        Assert.Equal(TaskStates.Ready, (string?)waiting["state"]);
        Assert.Equal(AllInUse, (string?)waiting["waitingReason"]);
        Assert.Equal("sign-in-wait", (string?)waiting["pickupHold"]!["mechanism"]);

        // A newer report that shows the running card does not count it twice.
        await AdvertiseSignInsAsync(http, client, RunnerId, "busy", "ok");
        Assert.Equal("LP-X-2", KeyOf(await client.ClaimAsync(Claim("x2"), CancellationToken.None)));
    }

    [Fact]
    public async Task A_second_host_with_a_free_sign_in_gets_the_waiting_card()
    {
        SeedCodexTask("LP-X-1", 1);
        SeedCodexTask("LP-X-2", 2);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseSignInsAsync(http, client, RunnerId, "ok");
        using var otherHttp = factory.CreateClient();
        using var other = new RClient(otherHttp, SecondRunner);
        await RegisterSecondHostAsync(otherHttp, other);
        await AdvertiseSignInsAsync(otherHttp, other, SecondRunner, "ok");

        Assert.Equal("LP-X-1", KeyOf(await ClaimWithSuccessfulPreflightAsync(client, Claim("x1"))));
        Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(Claim("busy-host"), CancellationToken.None)).Status);
        Assert.Equal("All places for Codex sign-ins on test-host are in use. On test-host, coding runs use 1 place and reviews use 0 places. second-host has a free place for Codex and can take the card.",
            (string?)(await TaskAsync(http, "LP-X-2"))["waitingReason"]);

        var second = await ClaimWithSuccessfulPreflightAsync(other, Claim("free-host", SecondRunner) with
        {
            RunnerName = "second", Hostname = "second-host",
        });
        Assert.Equal("LP-X-2", KeyOf(second));
    }

    [Fact]
    public async Task A_runner_that_reports_no_sign_ins_claims_as_before()
    {
        SeedCodexTask("LP-X-1", 1);
        SeedCodexTask("LP-X-2", 2);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseSignInsAsync(http, client, RunnerId);

        Assert.Equal("LP-X-1", KeyOf(await ClaimWithSuccessfulPreflightAsync(client, Claim("x1"))));
        Assert.Equal("LP-X-2", KeyOf(await client.ClaimAsync(Claim("x2"), CancellationToken.None)));
    }

    [Fact]
    public async Task A_codex_review_and_a_run_of_another_identity_use_the_sign_ins_of_their_host()
    {
        SeedCodexTask("LP-X-1", 1);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseSignInsAsync(http, client, RunnerId, "ok", "ok");
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        // A lease from before the pool was recorded: the card in Progress names its CLI.
        SeedCodexTask("LP-OLD", 5, TaskStates.Progress);
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        Assert.True(authority.AcquireRun($"{_watchPath}::LP-OLD", "repo", null, "other-identity", "TEST-HOST", 600, "old").Accepted);
        ClaimCodexReview(authority, "LP-REVIEWED", "test-host");

        Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(Claim("full"), CancellationToken.None)).Status);
        Assert.Contains("coding runs use 1 place and reviews use 1 place", (string?)(await TaskAsync(http, "LP-X-1"))["waitingReason"]);

        await AdvertiseSignInsAsync(http, client, RunnerId, "ok", "ok", "ok");
        Assert.Equal("LP-X-1", KeyOf(await ClaimWithSuccessfulPreflightAsync(client, Claim("third"))));
    }

    [Fact]
    public async Task A_host_without_a_valid_sign_in_names_the_missing_sign_in()
    {
        SeedCodexTask("LP-X-1", 1);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseSignInsAsync(http, client, RunnerId, "signed-out");

        Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(Claim("signed-out"), CancellationToken.None)).Status);
        Assert.Equal("No Codex sign-in on test-host is valid. Sign in to Codex on that host.",
            (string?)(await TaskAsync(http, "LP-X-1"))["waitingReason"]);
    }

    [Fact]
    public async Task A_waiting_run_is_shown_on_the_card_and_its_expiry_returns_the_card_unchanged()
    {
        SeedCodexTask("LP-X-1", 1);
        SeedCodexTask("LP-X-2", 2);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseSignInsAsync(http, client, RunnerId, "ok");
        var ready = Path.Combine(_watchPath, TaskStates.Ready, "LP-X-1");
        ContinuationBaseStore.Save(ready, new ContinuationBaseRecord(
            "refs/heads/salvage/one", new string('a', 40), "worker-lost", "run_earlier", _hostClock!.GetUtcNow().UtcDateTime));
        SessionContinuationLedgerStore.SaveFreshReason(ready, "session-lost");
        var budget = JsonNode.Parse("""{"attempts":2,"reason":"clone failed","fingerprint":"abc"}""");
        var before = PatchCard(ready, card =>
        {
            card["remoteClaimFailure"] = budget!.DeepClone();
            card["enteredLaneAt"] = "2026-12-20T08:00:00.0000000Z";
        });
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();

        var claimed = await ClaimWithSuccessfulPreflightAsync(client, Claim("x1"));
        Assert.Equal("LP-X-1", KeyOf(claimed));
        Assert.Equal("refs/heads/salvage/one", claimed.ContinuationBaseRef);
        var etag = await BoardTagAsync(http);

        var since = new DateTime(2026, 12, 27, 8, 15, 0, DateTimeKind.Utc);
        await RenewAsync(http, claimed, new Wire.RunCapacityWaitDto(Wire.RunCapacityWaitReasons.CodexSignInBusy, since));
        Assert.NotEqual(etag, await BoardTagAsync(http));
        var status = (await BoardCardAsync(http, "LP-X-1"))["liveStatus"]!;
        Assert.Null(status["activeStep"]);
        Assert.Equal("capacity-wait", (string?)status["queue"]!["state"]);
        Assert.Equal("codex-sign-in-busy", (string?)status["queue"]!["reasonCode"]);
        Assert.Equal(since, (DateTime)status["queue"]!["since"]!);
        Assert.Contains("coding runs use 0 places and reviews use 0 places", (string?)status["queue"]!["reason"]);

        // The next heartbeat without a wait ends it.
        await RenewAsync(http, claimed, null);
        Assert.Null((await BoardCardAsync(http, "LP-X-1"))["liveStatus"]?["queue"]);

        // The runner repeats a release whose answer it did not receive.
        for (var delivery = 0; delivery < 2; delivery++)
            (await http.PostAsJsonAsync("/api/runner/lease/release", new Wire.RunLeaseReleaseRequest(
                claimed.Lease!.TaskKey, claimed.Lease.LeaseId, claimed.Lease.FencingToken, RunnerId, claimed.Lease.AttemptId,
                claimed.Lease.AuthorityEpoch, "release-x1", Wire.RunCapacityWaitReasons.Expired,
                Detail: "No free provider sign-in after 10 minutes: codex-sign-in-busy"))).EnsureSuccessStatusCode();

        var card = ReadCard("LP-X-1");
        Assert.Equal(TaskStates.Ready, (string?)card["state"]);
        Assert.Equal((DateTime)before["enteredLaneAt"]!, (DateTime)card["enteredLaneAt"]!);
        Assert.Equal((int)before["order"]!, (int)card["order"]!);
        Assert.True(JsonNode.DeepEquals(budget, card["remoteClaimFailure"]), card.ToJsonString());

        // The sign-in is free again and the card still stands before LP-X-2,
        // with the start inputs its first claim had consumed.
        var again = await client.ClaimAsync(Claim("x1-again"), CancellationToken.None);
        Assert.Equal("LP-X-1", KeyOf(again));
        Assert.Equal("refs/heads/salvage/one", again.ContinuationBaseRef);
        Assert.Equal("session-lost", again.FreshRunReason);
    }

    /// <summary>AGT-5633: the route set on a waiting card counts, also after a session of another provider.</summary>
    [Fact]
    public async Task A_card_moved_from_codex_to_claude_starts_fresh_on_claude_while_all_sign_ins_are_busy()
    {
        SeedCodexTask("LP-X-1", 1);
        SeedCodexTask("LP-MOVED", 2);
        SeedCodexSession("LP-MOVED");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseSignInsAsync(http, client, RunnerId, "ok");
        Assert.Equal("LP-X-1", KeyOf(await ClaimWithSuccessfulPreflightAsync(client, Claim("x1"))));
        Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(Claim("held"), CancellationToken.None)).Status);
        Assert.Equal(AllInUse, (string?)(await TaskAsync(http, "LP-MOVED"))["waitingReason"]);

        using var response = await http.PutAsJsonAsync($"/api/tasks/LP-MOVED/route?project={ProjectName}", new
        {
            cliType = CliTypes.Claude, model = ModelIds.ClaudeSonnet5, thinkingLevel = "high", pinMode = "preference",
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());

        var moved = await client.ClaimAsync(Claim("moved"), CancellationToken.None);
        // An empty claim names no refusal; the card does.
        if (KeyOf(moved) != "LP-MOVED")
            Assert.Fail($"The moved card was not claimed: {moved}; card: {(await TaskAsync(http, "LP-MOVED")).ToJsonString()}");
        Assert.Equal((CliTypes.Claude, ModelIds.ClaudeSonnet5), (moved.RunSpec!.CliType, moved.RunSpec.Model));
        Assert.Equal("route-provider-changed", moved.FreshRunReason);
    }

    [Fact]
    public async Task A_card_without_a_route_change_continues_on_the_provider_of_its_session()
    {
        // The card names Claude, so only the continued session can bring Codex.
        SeedTask(TaskStates.Ready, "LP-KEPT", 1);
        SeedCodexSession("LP-KEPT");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseSignInsAsync(http, client, RunnerId, "ok");

        var kept = await ClaimWithSuccessfulPreflightAsync(client, Claim("kept"));
        Assert.Equal("LP-KEPT", KeyOf(kept));
        Assert.Equal((CliTypes.Codex, ModelIds.Gpt6Sol), (kept.RunSpec!.CliType, kept.RunSpec.Model));
        var run = LatestRun("LP-KEPT");
        Assert.Contains("codex / " + ModelIds.Gpt6Sol + " / medium", run.RouteChange);
        Assert.Contains("Used the previous session route.", run.RouteChange);
        Assert.Equal("fixture-session", kept.PreviousSession?.CapturedSessionId);
        Assert.Null(kept.FreshRunReason);
    }

    private void SeedCodexSession(string key) => SessionContinuationLedgerStore.Append(
        Path.Combine(_watchPath, TaskStates.Ready, key),
        new Contract.SessionContinuationLedgerEntry("run_earlier", key, CliTypes.Codex, "repo", "/worktree", "branch",
            null, null, null, null, "fixture-session", "fresh-run", null, false, 0, null, null, null, null, null,
            new DateTime(2026, 12, 28, 3, 0, 0, DateTimeKind.Utc), Model: ModelIds.Gpt6Sol, ThinkingLevel: "medium"));

    private static string? KeyOf(RClaimResponse claim) => claim.TaskKey?.Split("::")[^1];

    private async Task PrepareSignInHostAsync(RClient client, HttpClient http, WebApplicationFactory<Program> factory)
    {
        _hostClock = factory.Services.GetRequiredService<TimeProvider>();
        await RegisterCodingRunnerAsync(client, http, platformClass: "platform:linux", hostCeiling: 8);
        await AssignAsync(http, "class:linux");
        await SetMaxParallelismAsync(http, 8);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");
    }

    /// <summary>One Codex sign-in entry per signal; no signal is a runner that does not report its sign-ins.</summary>
    private Task AdvertiseSignInsAsync(HttpClient http, RClient client, string runnerId, params string[] signals)
        => AdvertiseHostAsync(http, client, runnerId,
        [
            .. CurrentCodingRoutes(),
            new(Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Codex, ModelIds.Gpt6Sol), "model-acceptance", "ready"),
            new(Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Claude, ModelIds.ClaudeSonnet5), "model-acceptance", "ready"),
        ], signals);

    private Task AdvertiseRoundHostAsync(HttpClient http, RClient client, string signal)
        => AdvertiseHostAsync(http, client, RunnerId, CurrentCodingRoutes(), [signal]);

    private static Contract.AdvertisedCapabilityDto[] CurrentCodingRoutes() =>
        [
            new(Contract.CapabilityProtocol.CliExecution(CliTypes.Claude), "cli-execution", "ready",
                Version: Contract.ClaudeCliRelease.MinimumVersionForModel(ModelIds.ClaudeOpus56)),
            new(Contract.CapabilityProtocol.CliExecution(CliTypes.Codex), "cli-execution", "ready",
                Version: Contract.CodexCliRelease.Gpt62MinimumVersion),
            new(Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Claude, ModelIds.ClaudeOpus56), "model-acceptance", "ready"),
            new(Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Codex, ModelIds.Gpt62Sol), "model-acceptance", "ready"),
        ];

    private async Task AdvertiseHostAsync(HttpClient http, RClient client, string runnerId,
        Contract.AdvertisedCapabilityDto[] capabilities, string[] signals, int? placesInUse = null, int? placeLimit = null)
    {
        var now = _hostClock!.GetUtcNow().UtcDateTime;
        string[] keys =
        [
            Contract.CapabilityProtocol.CodingExecutor,
            Contract.CapabilityProtocol.CliExecution(CliTypes.Claude),
            Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Claude),
            Contract.CapabilityProtocol.CliExecution(CliTypes.Codex),
            Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Codex),
            "platform:linux",
        ];
        (await http.PutAsJsonAsync($"/api/v1/runners/{runnerId}/capabilities", new Contract.CapabilityAdvertisementRequest(
            runnerId, client.RunnerInstanceId, Contract.CapabilityProtocol.CurrentSchemaVersion,
            now, 180, now.Ticks,
            capabilities.UnionBy(keys.Select(key => new Contract.AdvertisedCapabilityDto(key, "executor", "ready")),
                    capability => capability.Key)
                .Concat(signals.Select((signal, index) => new Contract.AdvertisedCapabilityDto(
                    $"codex-sign-in:{index + 1}", "codex-sign-in", "ready", Identity: $"{index + 1}", Signal: signal,
                    CredentialHealth: signal == "signed-out" ? "invalid" : "valid",
                    PlacesInUse: placesInUse, PlaceLimit: placeLimit))).ToArray())))
            .EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_failed_sandbox_check_still_allows_Codex_research_without_web_access()
    {
        SeedCodexTask("LP-NO-WEB", 1);
        PatchCard(Path.Combine(_watchPath, TaskStates.Ready, "LP-NO-WEB"), card => card["mode"] = TaskModes.Research);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseSignInsAsync(http, client, RunnerId, "ok");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, Claim("offline") with
        {
            EnforcesWebAccess = true, CodexResultsWrite = new(false, "Sandbox unavailable."),
        });
        Assert.Equal("LP-NO-WEB", KeyOf(claim));
        Assert.Equal(Contract.RunWebAccess.NoWeb, claim.RunSpec!.WebAccess);
    }

    [Fact]
    public async Task Codex_web_research_requires_a_write_check_and_retries_a_namespace_failure_on_another_host()
    {
        SeedCodexTask("LP-WEB-1", 1);
        PatchCard(Path.Combine(_watchPath, TaskStates.Ready, "LP-WEB-1"), card =>
        {
            card["mode"] = TaskModes.Research;
            card["allowWebAccess"] = true;
        });
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseSignInsAsync(http, client, RunnerId, "ok");
        var request = Claim("missing") with { EnforcesWebAccess = true };
        Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(request, CancellationToken.None)).Status);
        const string error = "bwrap: No permissions to create a new namespace.";
        var denied = request with { IdempotencyKey = "failed", CodexResultsWrite = new(false, error) };
        var refusal = await client.ClaimAsync(denied, CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, refusal.Status);
        Assert.Contains("test-host", refusal.Message);
        Assert.Contains(error, refusal.Message);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "LP-WEB-1")));
        var waiting = (string?)(await TaskAsync(http, "LP-WEB-1"))["waitingReason"];
        Assert.Contains("Allow the sandbox", waiting);
        Assert.Contains("without web access", waiting);

        var admitted = request with { IdempotencyKey = "passed", CodexResultsWrite = new(true, "File written.") };
        var claim = await ClaimWithSuccessfulPreflightAsync(client, admitted);
        Assert.Equal("LP-WEB-1", KeyOf(claim));
        Assert.Equal(Contract.RunWebAccess.ReadOnly, claim.RunSpec!.WebAccess);
        Assert.Equal(CliTypes.Codex, claim.RunSpec.CliType);
        var lease = claim.Lease!;
        var decision = Contract.ExecutionOutcomeAdapter.Classify(new Contract.ExecutionRawFacts(
            lease.AttemptId!, Contract.ExecutionAttemptKind.Coding, ExitCode: 0, EffectiveCliType: CliTypes.Codex,
            FinalAssistantOutput: "[[TASK_BLOCKED:results-directory-write-failure]]", CodexSandboxFailure: error));
        var requestEnd = new Wire.RemoteRunCompletionRequest(lease.TaskKey, lease.LeaseId, lease.FencingToken,
            RunnerId, "EnvironmentFailure", error, Source: ProjectName, AttemptId: lease.AttemptId,
            AuthorityEpoch: lease.AuthorityEpoch, IdempotencyKey: "sandbox-failed", OutcomeDecision: decision);
        Assert.Equal(TaskStates.Ready, (await client.CompleteRunAsync(requestEnd, CancellationToken.None))!.TargetState);
        Assert.Equal(TaskStates.Ready, (await client.CompleteRunAsync(requestEnd, CancellationToken.None))!.TargetState);
        Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(denied with { IdempotencyKey = "again" }, CancellationToken.None)).Status);

        using var secondHttp = factory.CreateClient();
        using var second = new RClient(secondHttp, SecondRunner);
        await RegisterSecondHostAsync(secondHttp, second);
        await AdvertiseHostAsync(secondHttp, second, SecondRunner,
            [new(Contract.CapabilityProtocol.CodexResultsWrite, "coding", "ready")], ["ok"]);
        var alternate = await client.ClaimAsync(denied with { IdempotencyKey = "alternate" }, CancellationToken.None);
        Assert.Contains("second-host", alternate.Message);
        Assert.DoesNotContain("without web access", alternate.Message);
        var retry = await ClaimWithSuccessfulPreflightAsync(second, Claim("retry", SecondRunner) with
        {
            RunnerName = "second", Hostname = "second-host", EnforcesWebAccess = true,
            CodexResultsWrite = new(true, "File written."),
        });
        Assert.Equal("LP-WEB-1", KeyOf(retry));
        Assert.NotEqual(lease.AttemptId, retry.Lease!.AttemptId);
    }

    private static async Task RegisterSecondHostAsync(HttpClient secondHttp, RClient second)
    {
        await second.RegisterAsync("second", "service", CancellationToken.None);
        (await secondHttp.PutAsJsonAsync($"/api/v1/runners/{SecondRunner}", new Contract.RegisterRunnerRequest(
            "second", "second-host", second.RunnerInstanceId, "1.0.0", Contract.TaskServerProtocol.Current,
            [Contract.ReviewCapabilities.CodingExecutor]))).EnsureSuccessStatusCode();
    }

    private void SeedCodexTask(string key, int order, string state = TaskStates.Ready)
    {
        SeedTask(state, key, order);
        PatchCard(Path.Combine(_watchPath, state, key), card =>
        {
            card["cliType"] = CliTypes.Codex;
            card["agent"] = CliTypes.Codex;
        });
    }

    private static JsonNode PatchCard(string folder, Action<JsonNode> change)
    {
        var path = Path.Combine(folder, "task.json");
        var card = JsonNode.Parse(File.ReadAllText(path))!;
        change(card);
        File.WriteAllText(path, card.ToJsonString());
        return JsonNode.Parse(card.ToJsonString())!;
    }

    private JsonNode ReadCard(string key) => JsonNode.Parse(File.ReadAllText(
        Directory.GetFiles(_watchPath, "task.json", SearchOption.AllDirectories)
            .Single(path => Path.GetFileName(Path.GetDirectoryName(path)) == key)))!;

    private static async Task<JsonNode> TaskAsync(HttpClient http, string key)
        => JsonNode.Parse(await http.GetStringAsync($"/api/tasks/{key}?project={ProjectName}"))!["info"]!;

    private static async Task<string?> BoardTagAsync(HttpClient http)
    {
        using var response = await http.GetAsync("/api/tasks/grouped");
        response.EnsureSuccessStatusCode();
        return response.Headers.ETag?.Tag;
    }

    private static async Task<JsonNode> BoardCardAsync(HttpClient http, string key)
        => JsonNode.Parse(await http.GetStringAsync("/api/tasks/grouped"))!["progress"]!.AsArray()
            .Single(card => (string?)card!["id"] == key)!;

    private static async Task RenewAsync(HttpClient http, RClaimResponse claim, Wire.RunCapacityWaitDto? wait,
        string? startedPromptSha256 = null)
    {
        var lease = claim.Lease!;
        var response = await http.PostAsJsonAsync("/api/runner/lease/renew", new Wire.RunLeaseHeartbeatRequest(
            lease.TaskKey, lease.LeaseId, lease.FencingToken, RunnerId, 120, lease.AttemptId, lease.AuthorityEpoch,
            Guid.NewGuid().ToString("N"), StartedPromptSha256: startedPromptSha256, CapacityWait: wait));
        var renewed = await response.Content.ReadFromJsonAsync<Wire.RunLeaseResponse>();
        Assert.True(renewed!.Granted, renewed.Message);
    }

    [Theory]
    [InlineData(7, 0, true)]
    [InlineData(6, 1, false)]
    [InlineData(1, 6, false)]
    public async Task Only_current_codex_aspects_reserve_places_for_reviews(int reviews, int aspects, bool admitted)
    {
        SeedCodexTask("LP-X-1", 1);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseHostAsync(http, client, RunnerId, CurrentCodingRoutes(), ["ok"], placesInUse: 0, placeLimit: 6);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        for (var index = 0; index < reviews; index++)
        {
            var claim = ClaimCodexReview(authority, $"LP-REVIEW-{index}", "test-host");
            var review = claim.ReviewAttempt!;
            var write = new AttemptWriteReference(review.AttemptId, review.LastFence, review.AuthorityEpoch, "heartbeat");
            Assert.True(authority.RenewReview(write, "review-identity", 600, aspects).Accepted);
        }

        var result = admitted
            ? await ClaimWithSuccessfulPreflightAsync(client, Claim("during-review"))
            : await client.ClaimAsync(Claim("during-review"), CancellationToken.None);
        if (admitted) Assert.Equal("LP-X-1", KeyOf(result));
        else
        {
            Assert.Equal(RClaimStatus.Empty, result.Status);
            Assert.Contains("coding runs use 0 places and reviews use 6", (string?)(await TaskAsync(http, "LP-X-1"))["waitingReason"]);
        }
    }

    [Fact]
    public async Task Ready_and_busy_cards_count_only_coding_runs_that_have_finished_waiting()
    {
        SeedCodexTask("LP-X-1", 1);
        SeedCodexTask("LP-X-2", 2);
        SeedCodexTask("LP-X-3", 3);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseHostAsync(http, client, RunnerId, CurrentCodingRoutes(), ["ok"], placesInUse: 0, placeLimit: 6);
        var first = await ClaimWithSuccessfulPreflightAsync(client, Claim("x1"));
        var second = await client.ClaimAsync(Claim("x2"), CancellationToken.None);
        Assert.Equal("LP-X-2", KeyOf(second));
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var review = ClaimCodexReview(authority, "LP-REVIEW-0", "test-host").ReviewAttempt!;
        var start = new AttemptWriteReference(review.AttemptId, review.LastFence, review.AuthorityEpoch, "aspects");
        Assert.True(authority.RenewReview(start, "review-identity", 600, 2).Accepted);
        for (var index = 1; index < 5; index++)
            ClaimCodexReview(authority, $"LP-REVIEW-{index}", "test-host");

        var wait = new Wire.RunCapacityWaitDto(Wire.RunCapacityWaitReasons.CodexSignInBusy, _hostClock!.GetUtcNow().UtcDateTime);
        await RenewAsync(http, first, wait);
        await RenewAsync(http, second, wait);
        await CheckCountsAsync("full", "coding runs use 0 places and reviews use 6 places");

        var write = new AttemptWriteReference(review.AttemptId, review.LastFence, review.AuthorityEpoch, "build");
        Assert.True(authority.RenewReview(write, "review-identity", 600, 0).Accepted);
        await RenewAsync(http, second, null);
        // The waiting run still reserves the sixth place ahead of the Ready card.
        await CheckCountsAsync("resumed", "coding runs use 1 place and reviews use 4 places");

        async Task CheckCountsAsync(string claimId, string expected)
        {
            Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(Claim(claimId), CancellationToken.None)).Status);
            Assert.Contains(expected, (string?)(await TaskAsync(http, "LP-X-3"))["waitingReason"]);
            var status = (await BoardCardAsync(http, "LP-X-1"))["liveStatus"]!;
            Assert.Contains(expected, (string?)status["queue"]!["reason"]);
        }
    }

    [Theory]
    [InlineData(6, 0)]
    [InlineData(4, 2)]
    [InlineData(4, 0)]
    public async Task Both_card_views_exclude_a_waiting_review_from_occupied_places(int coding, int running)
    {
        SeedCodexTask("LP-BUSY", 1);
        SeedCodexTask("LP-WAIT", 2);
        SeedCodexTask("LP-READY", 3);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseHostAsync(http, client, RunnerId, CurrentCodingRoutes(), ["ok"], placesInUse: 0, placeLimit: 6);
        var busy = await ClaimWithSuccessfulPreflightAsync(client, Claim("busy"));
        Assert.Equal("LP-BUSY", KeyOf(busy));
        var waiting = await client.ClaimAsync(Claim("waiting"), CancellationToken.None);
        Assert.Equal("LP-WAIT", KeyOf(waiting));
        var wait = new Wire.RunCapacityWaitDto(Wire.RunCapacityWaitReasons.CodexSignInBusy, _hostClock!.GetUtcNow().UtcDateTime);
        await RenewAsync(http, waiting, wait);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        for (var index = 1; index < coding; index++)
            Assert.True(authority.AcquireRun($"LP-RUN-{index}", "repo", null, $"worker-{index}", "test-host",
                600, $"run-{index}", signInPool: CliTypes.Codex).Accepted);
        var review = ClaimCodexReview(authority, "LP-REVIEW", "test-host").ReviewAttempt!;
        var lease = review.Lease!;
        var report = new Contract.ReviewLeaseRenewRequest(lease.ExecutorId, lease.ClientId!, lease.LeaseId,
            review.LastFence, "waiting", AuthorityEpoch: review.AuthorityEpoch, CodexSteps: running + 1, CodexWaitingSteps: 1);
        // With four runs and no running aspects, both waiters reserve the last two places.
        await CheckViewsAsync(report, $"coding runs use {coding} places and reviews use {running} places");

        await RenewAsync(http, busy, wait);
        var admitted = report with { IdempotencyKey = "admitted", CodexWaitingSteps = 0 };
        var reviews = running == 0 ? "1 place" : $"{running + 1} places";
        await CheckViewsAsync(admitted, $"coding runs use {coding - 1} places and reviews use {reviews}");

        async Task CheckViewsAsync(Contract.ReviewLeaseRenewRequest heartbeat, string expected)
        {
            var response = new Review.RenewReviewLeaseHandler(authority).Handle(new DefaultHttpContext(),
                review.AttemptId, heartbeat);
            Assert.IsType<Contract.ReviewLeaseDto>(Assert.IsAssignableFrom<IValueHttpResult>(response).Value);
            var claim = await client.ClaimAsync(Claim("ready-" + heartbeat.IdempotencyKey), CancellationToken.None);
            Assert.Equal(RClaimStatus.Empty, claim.Status);
            var ready = (string?)(await TaskAsync(http, "LP-READY"))["waitingReason"];
            var progress = (string?)(await BoardCardAsync(http, "LP-WAIT"))["liveStatus"]!["queue"]!["reason"];
            Assert.Contains(expected, ready);
            Assert.Contains(expected, progress);
        }
    }

    private static AttemptWriteResult ClaimCodexReview(AttemptAuthorityService authority, string key, string host)
    {
        const string sha = "5481548154815481548154815481548154815481";
        var run = authority.AcquireRun(key, "repo", null, "elsewhere", "elsewhere", 600, "run-" + key).RunAttempt!;
        Assert.True(authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle-" + key),
            Outcome = "done",
            ResultSha = sha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(run.RepositoryId, run.AttemptId, new string('b', 40), sha,
                "refs/heads/agent-studio/results/" + run.AttemptId, null, new string('a', 64)),
        }).Accepted);
        var review = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            key, run.RepositoryId, sha, run.AttemptId, "requirements", "policy", [], "review-" + key,
            Plan: new Contract.ReviewPlanDto([new Contract.ReviewCommandDto("build", "build", "dotnet", ["build"]),
                new Contract.ReviewCommandDto("semantic", "correctness", "codex", [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect, Prompt: "Review.", CliType: CliTypes.Codex)],
                ["correctness"])));
        Assert.True(review.Accepted, review.Message);
        var claimed = authority.ClaimReview(review.AttemptId, "review-identity", host, 600, "claim-" + key);
        Assert.True(claimed.Accepted, claimed.Message);
        return claimed;
    }
}
