extern alias Runner;

using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

using RClient = Runner::AgentRunner.TaskServerClient;
using RHeartbeat = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseHeartbeatRequest;
using RRelease = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseReleaseRequest;
using RClaim = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimRequest;
using RClaimResponse = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimResponse;
using RClaimStatus = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus;
using RRemoteComplete = AgentStudio.TaskServer.Contracts.RunnerWire.RemoteRunCompletionRequest;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5478: a host on which several cards fail in the environment preparation
/// is paused. Replays 2026-12-27, when one host failed four cards in 25 minutes
/// and two of them ended with a person.
/// </summary>
public sealed partial class RemoteRunnerEndToEndTests
{
    private const string BrokenHost = "host-a";
    private const string HealthyHost = "host-b";
    private static readonly string[] PauseCards = ["AGT-1", "AGT-2", "AGT-3", "AGT-4"];

    /// <summary>The three routes on which a runner reports that a preparation failed.</summary>
    public enum FailureRoute { Release, RepositoryRelease, Completion }

    [Theory]
    [InlineData(FailureRoute.Release)]
    [InlineData(FailureRoute.RepositoryRelease)]
    [InlineData(FailureRoute.Completion)]
    public async Task Three_failed_cards_pause_the_host_and_another_host_takes_them(FailureRoute route)
    {
        using var pause = await PauseFixture.StartAsync(this);
        var claims = new List<RClaimResponse>();
        for (var index = 0; index < 3; index++) claims.Add(await pause.ClaimAsync(BrokenHost));
        Assert.Equal(PauseCards[..3], claims.Select(claim => claim.TaskKey));
        foreach (var claim in claims) await pause.FailAsync(claim, route);

        // Every card is back in its place with a full budget.
        Assert.All(PauseCards, key =>
        {
            var folder = Path.Combine(_watchPath, TaskStates.Ready, key);
            Assert.True(Directory.Exists(folder));
            Assert.Null(RemoteClaimFailureBudget.Read(folder));
        });

        pause.Clock.Advance(TimeSpan.FromMinutes(9.9));
        await pause.RefreshAsync();
        var refused = await pause.Client.ClaimAsync(pause.Request(BrokenHost), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, refused.Status);
        Assert.Equal(HostPreparationPauses.AdmissionReason, refused.AdmissionReason);
        Assert.Contains("3 different cards failed in the environment preparation on host-a", refused.Message);

        Assert.Equal(PauseCards[0], (await pause.ClaimAsync(HealthyHost)).TaskKey);
        Assert.Equal(PauseCards[1], (await pause.ClaimAsync(HealthyHost)).TaskKey);
        Assert.Equal(PauseCards[2], (await pause.ClaimAsync(HealthyHost)).TaskKey);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_watchPath, TaskStates.Escalated)));
        var began = Assert.Single(pause.Activity());
        Assert.Equal(OrchestratorLogTopics.HostPauseBegan, began.Topic);
        Assert.Contains("AGT-1, AGT-2, AGT-3", began.Reasoning);
    }

    [Fact]
    public async Task One_card_that_fails_three_times_escalates_and_returns_only_when_the_host_turns_out_broken()
    {
        using var pause = await PauseFixture.StartAsync(this);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var claim = await pause.ClaimAsync(BrokenHost);
            Assert.Equal(PauseCards[0], claim.TaskKey);
            await pause.FailAsync(claim);
        }
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, PauseCards[0])));
        Assert.Empty(pause.Activity());

        // The host takes its next cards one by one, as it did in the incident.
        for (var attempt = 0; attempt < 3; attempt++) await pause.FailAsync(await pause.ClaimAsync(BrokenHost));
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, PauseCards[1])));
        await pause.FailAsync(await pause.ClaimAsync(BrokenHost));

        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_watchPath, TaskStates.Escalated)));
        Assert.Single(pause.Activity());
        foreach (var key in PauseCards)
            Assert.Equal(key, (await pause.ClaimAsync(HealthyHost)).TaskKey);
    }

    [Fact]
    public async Task After_the_pause_one_card_doubles_it_or_ends_it_and_a_restart_changes_nothing()
    {
        var pause = await PauseFixture.StartAsync(this);
        try
        {
            await pause.PauseHostAsync();
            var began = pause.Clock.GetUtcNow().UtcDateTime;
            pause = await pause.RestartAsync();
            Assert.Equal(began.AddMinutes(10), (await pause.ShownAsync()).GetProperty("endsAt").GetDateTime());

            foreach (var minutes in new[] { 10, 20, 40, 60, 60 })
            {
                Assert.Equal(minutes, (await pause.ShownAsync()).GetProperty("durationMinutes").GetInt32());
                pause.Clock.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
                await pause.RefreshAsync();
                await pause.AssertRefusedAsync();
                pause.Clock.Advance(TimeSpan.FromSeconds(1));
                Assert.Equal("awaits-card", (await pause.ShownAsync()).GetProperty("state").GetString());

                var test = await pause.ClaimAsync(BrokenHost);
                pause = await pause.RestartAsync();
                Assert.Equal("tests-card", (await pause.ShownAsync()).GetProperty("state").GetString());
                await pause.AssertRefusedAsync();
                await pause.FailAsync(test);
                Assert.Null(RemoteClaimFailureBudget.Read(Path.Combine(_watchPath, TaskStates.Ready, test.TaskKey!)));
            }

            pause.Clock.Advance(TimeSpan.FromMinutes(60));
            await pause.RefreshAsync();
            var good = await pause.ClaimAsync(BrokenHost);
            await pause.AssertRefusedAsync();
            await pause.PreparedAsync(good);
            Assert.Equal(JsonValueKind.Null, (await pause.ShownAsync()).ValueKind);
            Assert.Equal(RClaimStatus.Claimed, (await pause.ClaimAsync(BrokenHost)).Status);
            // One entry for each pause that began and one for the end.
            Assert.Equal(6, pause.Activity().Count(entry => entry.Topic == OrchestratorLogTopics.HostPauseBegan));
            Assert.Single(pause.Activity(), entry => entry.Topic == OrchestratorLogTopics.HostPauseEnded);

            // The agent process of the same run does not start after all.
            await pause.FailAsync(good, FailureRoute.Completion);
            Assert.Equal(60, (await pause.ShownAsync()).GetProperty("durationMinutes").GetInt32());
        }
        finally { pause.Dispose(); }
    }

    [Fact]
    public async Task A_prepared_card_in_between_keeps_the_host_open()
    {
        using var pause = await PauseFixture.StartAsync(this);
        var claims = new List<RClaimResponse>();
        for (var index = 0; index < 4; index++) claims.Add(await pause.ClaimAsync(BrokenHost));
        await pause.FailAsync(claims[0]);
        await pause.FailAsync(claims[1]);
        await pause.PreparedAsync(claims[2]);
        await pause.FailAsync(claims[3]);
        Assert.Equal(JsonValueKind.Null, (await pause.ShownAsync()).ValueKind);
        Assert.Equal(1, RemoteClaimFailureBudget.Read(Path.Combine(_watchPath, TaskStates.Ready, PauseCards[3]))!.Attempts);
    }

    [Fact]
    public async Task The_resume_action_ends_the_pause_and_the_host_reads_show_it()
    {
        using var pause = await PauseFixture.StartAsync(this);
        await pause.PauseHostAsync();

        var shown = await pause.ShownAsync();
        Assert.Equal("paused", shown.GetProperty("state").GetString());
        Assert.Equal(PauseCards[..3], shown.GetProperty("cards").EnumerateArray().Select(card => card.GetProperty("taskKey").GetString()));
        var hosts = await pause.Http.GetFromJsonAsync<JsonElement>("/api/operator/hosts");
        Assert.Equal(shown.ToString(), hosts.GetProperty("runners").EnumerateArray()
            .Single(row => row.GetProperty("runnerId").GetString() == RunnerId).GetProperty("codingPause").ToString());
        var status = await pause.Http.GetFromJsonAsync<JsonElement>($"/api/clients/{pause.Client.ClientId}/drain-status");
        Assert.Equal(shown.ToString(), status.GetProperty("codingPause").ToString());
        Assert.False(status.GetProperty("draining").GetBoolean());

        (await pause.Http.PostAsync($"/api/clients/{pause.Client.ClientId}/resume", null)).EnsureSuccessStatusCode();
        Assert.Equal(JsonValueKind.Null, (await pause.ShownAsync()).ValueKind);
        // The failures before the resume are used up: one more does not pause the host again.
        await pause.FailAsync(await pause.ClaimAsync(BrokenHost));
        Assert.Equal(RClaimStatus.Claimed, (await pause.ClaimAsync(BrokenHost)).Status);
        Assert.Contains("resumed the host", pause.Activity().Single(entry => entry.Topic == OrchestratorLogTopics.HostPauseEnded).Reasoning);
    }

    private sealed class PauseFixture : IDisposable
    {
        private readonly RemoteRunnerEndToEndTests _test;
        private readonly WebApplicationFactory<Program> _factory;
        private int _delivery;

        public FakeTimeProvider Clock { get; }
        public HttpClient Http { get; }
        public RClient Client { get; }

        private PauseFixture(RemoteRunnerEndToEndTests test, FakeTimeProvider clock)
        {
            (_test, Clock) = (test, clock);
            // Without a CLI the short model calls for four cards would open the provider circuit.
            _factory = test.BuildFactory(clock: clock, summaryOneShot: new StubSummaryOneShot());
            Http = _factory.CreateClient();
            Client = new RClient(Http, RunnerId);
        }

        public static async Task<PauseFixture> StartAsync(RemoteRunnerEndToEndTests test)
        {
            for (var index = 0; index < PauseCards.Length; index++)
                test.SeedTask(TaskStates.Ready, PauseCards[index], "Card " + index, "Prompt.",
                    order: index + 1, publicKey: PauseCards[index]);
            var fixture = new PauseFixture(test, new FakeTimeProvider(new DateTimeOffset(2026, 12, 27, 11, 5, 0, TimeSpan.Zero)));
            await RegisterCodingRunnerAsync(fixture.Client, fixture.Http, advertisedAt: fixture.Clock.GetUtcNow().UtcDateTime);
            await AssignRemoteAsync(fixture.Http);
            await AddRepositoryUrlAsync(fixture.Http, "https://github.com/example/host-pause.git");
            return fixture;
        }

        public async Task<PauseFixture> RestartAsync()
        {
            Dispose();
            var next = new PauseFixture(_test, Clock) { _delivery = _delivery + 100 };
            await RegisterCodingRunnerAsync(next.Client, next.Http, advertisedAt: Clock.GetUtcNow().UtcDateTime);
            return next;
        }

        public RClaim Request(string host) => new(RunnerId, ProjectName, host, 1, "remote-runner") { BootstrapMaxParallelism = 20 };

        public Task RefreshAsync() => AdvertiseCodingCapabilitiesAsync(Http,
            new Dictionary<string, string> { ["claude"] = "ready", ["codex"] = "ready" },
            advertisedAt: Clock.GetUtcNow().UtcDateTime);

        public async Task<RClaimResponse> ClaimAsync(string host)
        {
            var claim = await Client.ClaimAsync(Request(host), CancellationToken.None);
            if (claim.Status == RClaimStatus.PreflightRequired)
                claim = await Client.ClaimAsync(WithPreflight(Request(host), claim), CancellationToken.None);
            Assert.True(claim.Status == RClaimStatus.Claimed, $"{claim.Status}: {claim.Message}");
            return claim;
        }

        public async Task AssertRefusedAsync()
        {
            var claim = await Client.ClaimAsync(Request(BrokenHost), CancellationToken.None);
            Assert.Equal((RClaimStatus.Empty, HostPreparationPauses.AdmissionReason), (claim.Status, claim.AdmissionReason));
        }

        public async Task PauseHostAsync()
        {
            var claims = new List<RClaimResponse>();
            for (var index = 0; index < 3; index++) claims.Add(await ClaimAsync(BrokenHost));
            foreach (var claim in claims) await FailAsync(claim);
        }

        public async Task PreparedAsync(RClaimResponse claim)
        {
            var lease = claim.Lease!;
            Assert.True((await Client.RenewLeaseAsync(new RHeartbeat(claim.TaskKey!, lease.LeaseId, lease.FencingToken, RunnerId,
                120, lease.AttemptId, lease.AuthorityEpoch, $"worker-launch:{lease.AttemptId}",
                CodingBaseCommit: "4136f00d4136f00d4136f00d4136f00d4136f00d"), CancellationToken.None)).Granted);
        }

        /// <summary>Fails one run and delivers the report twice, as a runner with a lost answer does.</summary>
        public async Task FailAsync(RClaimResponse claim, FailureRoute route = FailureRoute.Release)
        {
            var lease = claim.Lease!;
            var key = $"host-pause:{++_delivery}";
            var reason = $"fatal: Unable to create '/srv/worktrees/{claim.TaskKey}/index.lock': File exists.";
            if (route == FailureRoute.RepositoryRelease) reason = "Repository preparation failed: " + reason;
            for (var delivery = 0; delivery < 2; delivery++)
                if (route == FailureRoute.Completion)
                    Assert.Equal(TaskStates.Ready, (await Client.CompleteRunAsync(new RRemoteComplete(claim.TaskKey!,
                        lease.LeaseId, lease.FencingToken, RunnerId, "EnvironmentFailure", Reason: reason, Source: ProjectName,
                        AttemptId: lease.AttemptId, AuthorityEpoch: lease.AuthorityEpoch, IdempotencyKey: key),
                        CancellationToken.None))!.TargetState);
                else
                    Assert.Equal("Released", (await Client.ReleaseLeaseAsync(new RRelease(claim.TaskKey!, lease.LeaseId,
                        lease.FencingToken, RunnerId, lease.AttemptId, lease.AuthorityEpoch, key,
                        Outcome: "runner-environment-preparation-failed", Detail: reason), CancellationToken.None)).Outcome);
        }

        /// <summary>The pause as the execution hosts page reads it; a JSON null when there is none.</summary>
        public async Task<JsonElement> ShownAsync()
            => (await Http.GetFromJsonAsync<JsonElement[]>("/api/clients"))!
                .Single(row => row.GetProperty("id").GetString() == Client.ClientId).GetProperty("codingPause");

        public IReadOnlyList<OrchestratorLogEntry> Activity()
            => _factory.Services.GetRequiredService<OrchestratorLog>().Read(_test._watchPath)
                .Where(entry => entry.Topic is OrchestratorLogTopics.HostPauseBegan or OrchestratorLogTopics.HostPauseEnded).ToList();

        public void Dispose()
        {
            Client.Dispose();
            Http.Dispose();
            _factory.Dispose();
        }
    }
}
