extern alias Runner;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;
using RClaim = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimRequest;
using RClient = Runner::AgentRunner.TaskServerClient;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4781: the central claim load threshold on the runner record, the poll
/// and advertisement answers that carry it to the daemon, the
/// <c>/api/operator/hosts</c> read behind <c>studio-op hosts</c>, and the
/// operator re-probe of one capability. Replays kori-coding on 6 December
/// 2026: gate closed at 4.51 load per core under the bootstrap 9.0, and Claude
/// Opus acceptance lost.
/// </summary>
public sealed class OperatorHostsEndpointTests : IDisposable
{
    private const string RunnerId = "kori-coding";
    private const string Opus = "model-acceptance:claude:claude-opus-5-5";
    private const string Sonnet = "model-acceptance:claude:claude-sonnet-5-5";
    private static readonly string ClaudeAuth = Contract.CapabilityProtocol.ProviderAuthentication("claude");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "atp-operator-hosts-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task Threshold_is_set_on_the_runner_record_and_reaches_the_daemon_on_poll_and_advertisement()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        Assert.Equal(RunnerId, await client.RegisterAsync(RunnerId, "service", CancellationToken.None));
        await RegisterAsync(http, client);

        Assert.Equal(HttpStatusCode.BadRequest, (await SetAsync(http, new { claimMaxLoadPerCore = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SetAsync(http, new { claimMaxLoadPerCore = 101 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await SetAsync(http, new { claimMaxLoadPerCore = 2.0, clearClaimMaxLoadPerCore = true })).StatusCode);

        var before = await http.GetFromJsonAsync<JsonElement>($"/api/clients/{RunnerId}/runner-capacity");
        var set = await SetAsync(http, new { claimMaxLoadPerCore = 2.0 });
        set.EnsureSuccessStatusCode();
        var summary = await set.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2.0, summary.GetProperty("runnerClaimMaxLoadPerCore").GetDouble());
        // A threshold-only write leaves the capacity targets and their revision alone.
        var after = await http.GetFromJsonAsync<JsonElement>($"/api/clients/{RunnerId}/runner-capacity");
        Assert.Equal(before.GetProperty("updatedAt").ToString(), after.GetProperty("updatedAt").ToString());
        Assert.Equal(2.0, after.GetProperty("claimMaxLoadPerCore").GetDouble());
        var listed = (await http.GetFromJsonAsync<JsonElement[]>("/api/clients"))!
            .Single(row => row.GetProperty("id").GetString() == RunnerId);
        Assert.Equal(2.0, listed.GetProperty("runnerClaimMaxLoadPerCore").GetDouble());

        var snapshot = await AdvertiseAsync(factory, http, client);
        Assert.Equal(2.0, snapshot.ClaimLoadThreshold?.MaxLoadPerCore);

        // The coding poll answer carries it too, granted or not, and the runner client adopts it.
        await client.ClaimAsync(new RClaim(RunnerId, RunnerId, "kori", Environment.ProcessId, "remote-runner",
            AvailableSlots: 0, IdempotencyKey: "load-gate:poll-1"), CancellationToken.None);
        Assert.Equal(2.0, client.ClaimMaxLoadPerCore);
        Assert.Equal(Contract.ClaimLoadThresholds.Central, client.ClaimMaxLoadPerCoreSource);

        (await SetAsync(http, new { clearClaimMaxLoadPerCore = true })).EnsureSuccessStatusCode();
        snapshot = await AdvertiseAsync(factory, http, client);
        Assert.NotNull(snapshot.ClaimLoadThreshold);
        Assert.Null(snapshot.ClaimLoadThreshold!.MaxLoadPerCore);
        await client.ClaimAsync(new RClaim(RunnerId, RunnerId, "kori", Environment.ProcessId, "remote-runner",
            AvailableSlots: 0, IdempotencyKey: "load-gate:poll-2"), CancellationToken.None);
        Assert.Equal(Contract.ClaimLoadThresholds.Bootstrap, client.ClaimMaxLoadPerCoreSource);
    }

    [Fact]
    public async Task Hosts_read_lists_kind_heartbeat_gate_threshold_and_acceptance_per_runner()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync(RunnerId, "service", CancellationToken.None);
        await RegisterAsync(http, client);
        (await SetAsync(http, new { claimMaxLoadPerCore = 2.0 })).EnsureSuccessStatusCode();
        await AdvertiseAsync(factory, http, client);

        var hosts = await http.GetFromJsonAsync<JsonElement>("/api/operator/hosts");
        var kori = hosts.GetProperty("runners").EnumerateArray().Single(row => row.GetProperty("runnerId").GetString() == RunnerId);
        Assert.Equal("coding", kori.GetProperty("kind").GetString());
        Assert.Equal("kori", kori.GetProperty("hostId").GetString());
        Assert.Equal(1, kori.GetProperty("activeSlots").GetInt32());
        Assert.Equal(2.0, kori.GetProperty("centralClaimMaxLoadPerCore").GetDouble());
        var gate = kori.GetProperty("loadGate");
        Assert.Equal("closed", gate.GetProperty("state").GetString());
        Assert.Equal(4.51, gate.GetProperty("loadPerCore").GetDouble());
        Assert.Equal(9.0, gate.GetProperty("threshold").GetDouble());
        Assert.Equal("bootstrap", gate.GetProperty("thresholdSource").GetString());
        var acceptance = kori.GetProperty("acceptance").EnumerateArray().ToArray();
        Assert.Equal(["claude-opus-5-5", "claude-sonnet-5-5"], acceptance.Select(row => row.GetProperty("model").GetString()));
        Assert.All(acceptance, row => Assert.Equal("claude", row.GetProperty("cli").GetString()));
        Assert.Equal("unavailable", acceptance[0].GetProperty("status").GetString());
        Assert.Equal("ready", acceptance[1].GetProperty("status").GetString());
        Assert.Equal(new DateTime(2026, 12, 6, 23, 40, 0, DateTimeKind.Utc),
            acceptance[1].GetProperty("probedAt").GetDateTime().ToUniversalTime());
    }

    [Fact]
    public async Task Hosts_read_names_the_throttled_worker_of_an_open_gate()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync(RunnerId, "service", CancellationToken.None);
        await RegisterAsync(http, client);
        await AdvertiseAsync(factory, http, client, new Contract.ClaimLoadGateDto("open", 0.6, 9.0, 0, null, 1)
        {
            Reason = Contract.ClaimGateReasons.WorkerThrottled,
            ThrottledWorker = "agent-runner.service/worker-heavy",
        });

        var hosts = await http.GetFromJsonAsync<JsonElement>("/api/operator/hosts");
        var gate = hosts.GetProperty("runners").EnumerateArray()
            .Single(row => row.GetProperty("runnerId").GetString() == RunnerId).GetProperty("loadGate");

        Assert.Equal("open", gate.GetProperty("state").GetString());
        Assert.Equal("worker-throttled", gate.GetProperty("reason").GetString());
        Assert.Equal("agent-runner.service/worker-heavy", gate.GetProperty("throttledWorker").GetString());
    }

    [Fact]
    public async Task Reprobe_queues_one_capability_of_a_runner_identity()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync(RunnerId, "service", CancellationToken.None);
        await RegisterAsync(http, client);
        await AdvertiseAsync(factory, http, client);

        var queued = await http.PostAsJsonAsync($"/api/clients/{RunnerId}/capabilities/reprobe", new { capability = ClaudeAuth });
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        // The registry's rule: a registered key or one claims withhold, as on the management route.
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync(
            $"/api/clients/{RunnerId}/capabilities/reprobe", new { capability = "provider-auth:gemini" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync(
            $"/api/clients/{RunnerId}/capabilities/reprobe", new { capability = "two words" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync(
            "/api/clients/nobody/capabilities/reprobe", new { capability = Opus })).StatusCode);
    }

    private static Task<HttpResponseMessage> SetAsync(HttpClient http, object body)
        => http.PutAsJsonAsync($"/api/clients/{RunnerId}/runner-capacity", body);

    private static async Task RegisterAsync(HttpClient http, RClient client)
    {
        var registration = await http.PutAsJsonAsync($"/api/v1/runners/{RunnerId}",
            new Contract.RegisterRunnerRequest(RunnerId, "kori", client.RunnerInstanceId, "1.0.0",
                Contract.TaskServerProtocol.Current, [Contract.ReviewCapabilities.CodingExecutor, ClaudeAuth]));
        registration.EnsureSuccessStatusCode();
    }

    private static async Task<Contract.RunnerCapabilitySnapshotDto> AdvertiseAsync(
        WebApplicationFactory<Program> factory, HttpClient http, RClient client, Contract.ClaimLoadGateDto? gate = null)
    {
        // The registry judges freshness on the host's clock.
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var probed = new DateTime(2026, 12, 6, 23, 40, 0, DateTimeKind.Utc);
        var telemetry = new Contract.HostTelemetrySnapshotDto(now, 90, 18.04, 17, 16, 8_000_000_000, 16_000_000_000,
            0, 0, 0, 0, 4, 1, ClaimLoadGate: gate ?? new Contract.ClaimLoadGateDto("closed", 4.51, 9.0, 130,
                now.AddMinutes(-2), 1, Contract.ClaimLoadThresholds.Bootstrap));
        var response = await http.PutAsJsonAsync($"/api/v1/runners/{RunnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(RunnerId, client.RunnerInstanceId,
                Contract.CapabilityProtocol.CurrentSchemaVersion, now, 180, now.Ticks,
                [
                    new(Contract.CapabilityProtocol.CodingExecutor, "executor"),
                    new(Opus, "model-acceptance", "unavailable", Identity: "claude/claude-opus-5-5",
                        Detail: "host-capability-missing", CredentialObservedAt: probed),
                    new(Sonnet, "model-acceptance", "ready", Identity: "claude/claude-sonnet-5-5",
                        CredentialObservedAt: probed),
                ],
                telemetry));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Contract.RunnerCapabilitySnapshotDto>(Json))!;
    }

    private WebApplicationFactory<Program> BuildFactory() =>
        new TestHostFactory()
            .WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Test");
                b.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
                b.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _workspace,
                    ["ReviewDecisionOrchestrator:Enabled"] = "false",
                }));
            });
}
