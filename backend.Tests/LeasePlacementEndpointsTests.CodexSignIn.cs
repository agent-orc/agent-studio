extern alias Runner;

using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AgentStudio.Runner;
using AgentStudio.RunnerProtocol;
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
    private const string AllInUse = "All Codex sign-ins on the connected hosts are in use.";

    /// <summary>The clock of the server under test, so a report is fresh when the claim reads it.</summary>
    private TimeProvider? _hostClock;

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
        await other.RegisterAsync("second", "service", CancellationToken.None);
        (await otherHttp.PutAsJsonAsync($"/api/v1/runners/{SecondRunner}", new Contract.RegisterRunnerRequest(
            "second", "second-host", other.RunnerInstanceId, "1.0.0", Contract.TaskServerProtocol.Current,
            [Contract.ReviewCapabilities.CodingExecutor]))).EnsureSuccessStatusCode();
        await AdvertiseSignInsAsync(otherHttp, other, SecondRunner, "ok");

        Assert.Equal("LP-X-1", KeyOf(await ClaimWithSuccessfulPreflightAsync(client, Claim("x1"))));
        Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(Claim("busy-host"), CancellationToken.None)).Status);
        Assert.Equal("All Codex sign-ins on test-host are in use. second-host has a free Codex sign-in and can take the card.",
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
        Assert.Equal(AllInUse, (string?)(await TaskAsync(http, "LP-X-1"))["waitingReason"]);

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
    public static IEnumerable<object[]> DiagRuns => Enumerable.Range(0, 1).Select(i => new object[] { i });
    [Theory, MemberData(nameof(DiagRuns))]
    public async Task A_card_moved_from_codex_to_claude_starts_fresh_on_claude_while_all_sign_ins_are_busy(int diagRun)
    {
        _ = diagRun;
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
        File.AppendAllText(Environment.GetEnvironmentVariable("AGT_DIAG")!, $"real {KeyOf(moved)} {moved.Status} {moved.Message}\n");
        if (KeyOf(moved) is null) Assert.Fail($"DIAG {System.Text.Json.JsonSerializer.Serialize(moved)} {await TaskAsync(http, "LP-MOVED")}");
        Assert.Equal("LP-MOVED", KeyOf(moved));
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
    private async Task AdvertiseSignInsAsync(HttpClient http, RClient client, string runnerId, params string[] signals)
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
            keys.Select(key => new Contract.AdvertisedCapabilityDto(key, "executor", "ready"))
                .Concat(signals.Select((signal, index) => new Contract.AdvertisedCapabilityDto(
                    $"codex-sign-in:{index + 1}", "codex-sign-in", "ready", Identity: $"{index + 1}", Signal: signal,
                    CredentialHealth: signal == "signed-out" ? "invalid" : "valid"))).ToArray())))
            .EnsureSuccessStatusCode();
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

    private static async Task RenewAsync(HttpClient http, RClaimResponse claim, Wire.RunCapacityWaitDto? wait)
    {
        var lease = claim.Lease!;
        var response = await http.PostAsJsonAsync("/api/runner/lease/renew", new Wire.RunLeaseHeartbeatRequest(
            lease.TaskKey, lease.LeaseId, lease.FencingToken, RunnerId, 120, lease.AttemptId, lease.AuthorityEpoch,
            Guid.NewGuid().ToString("N"), CapacityWait: wait));
        var renewed = await response.Content.ReadFromJsonAsync<Wire.RunLeaseResponse>();
        Assert.True(renewed!.Granted, renewed.Message);
    }

    private static void ClaimCodexReview(AttemptAuthorityService authority, string key, string host)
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
            Plan: new Contract.ReviewPlanDto([new Contract.ReviewCommandDto("semantic", "correctness", "codex", [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect, Prompt: "Review.", CliType: CliTypes.Codex)],
                ["correctness"])));
        Assert.True(review.Accepted, review.Message);
        var claimed = authority.ClaimReview(review.AttemptId, "review-identity", host, 600, "claim-" + key);
        Assert.True(claimed.Accepted, claimed.Message);
    }
}
