using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

using AgentStudio.Clients;
using AgentStudio.Operator;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;
using Wire = AgentStudio.TaskServer.Contracts.RunnerWire;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5431: on 27 December 2026 kori-docker received 8 reviews and 6 coding
/// runs within two minutes over four runner identities and had no free memory
/// left ten minutes later.
/// </summary>
public sealed class HostStartMemoryClaimTests : IDisposable
{
    private const string ProjectName = "kori-project";
    private const string RepositoryUrl = "https://example.invalid/agent-studio.git";
    private const string Kori = "kori-docker";
    private const string OtherHost = "runner-01";
    private const long GiB = 1024L * 1024 * 1024;
    private const string ResultSha = "5431543154315431543154315431543154315431";

    private static readonly string[] Coding = ["kori-coding-1", "kori-coding-2"];
    private static readonly string[] Review = ["kori-review-1", "kori-review-2"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly string _workspace = Path.Combine(
        Path.GetTempPath(), "atp-host-start-memory-" + Guid.NewGuid().ToString("N"));
    private readonly string _watchPath;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 27, 4, 3, 0, TimeSpan.Zero));
    private long _generation;

    public HostStartMemoryClaimTests()
    {
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    [Fact]
    public async Task Four_identities_of_one_machine_receive_only_the_runs_its_memory_carries()
    {
        var reviews = SeedCards("AGT-R", TaskStates.AutoReview, 8);
        SeedCards("AGT-C", TaskStates.Ready, 6);
        using var factory = BuildFactory();
        using var http = Client(factory);
        SeedReviews(factory.Services, reviews);
        await RegisterMachineAsync(http, 40);
        factory.Services.GetRequiredService<ClientIdentityStore>().Register(new RegisterClientRequest
        {
            DisplayName = Kori,
            Kind = "service",
        });
        var preflight = await PrepareCodingAsync(http);

        // The burst of 27 December: 14 waiting runs, all claimed at once.
        var burst = await Task.WhenAll(Enumerable.Range(0, 14).Select(index => index < 8
            ? ReviewClaimAsync(http, Review[index % 2])
            : CodingClaimAsync(http, Coding[index % 2], preflight)));

        Assert.True(burst.Count(answer => answer.Claimed) == 5, string.Join("\n", burst.Select(answer => answer.ToString())));
        Assert.All(burst.Where(answer => !answer.Claimed), answer => Assert.Equal("host-start-memory", answer.Reason));

        // Both kinds of claim read the same machine.
        var coding = await CodingClaimAsync(http, Coding[0], preflight);
        var review = await ReviewClaimAsync(http, Review[0]);
        Assert.Equal("host-start-memory", coding.Reason);
        Assert.Equal("host-start-memory", review.Reason);
        Assert.StartsWith("kori-docker: 5 runs started in the last 10 minutes reserve 30.0 GiB; 10.0 of 47.0 GiB remain",
            coding.Detail);
        Assert.Equal(coding.Detail, review.Detail);

        // studio-op why reads these two projections.
        var ready = factory.Services.GetRequiredService<CodingCapacityService>().Read(Now)!.Fleet.Cards;
        Assert.Contains(ready.SelectMany(card => card.Blocks),
            block => block.Class == "admission" && block.Reason == $"host-start-memory: {coding.Detail}");
        Assert.Contains(factory.Services.GetRequiredService<AutoReviewQueueStagnationWatchdog>().Refresh(Now).LastEmptyReviewClaims,
            answer => answer.Reason == "host-start-memory" && answer.Detail == review.Detail);

        // After the settle time the reading itself shows the five running runs.
        _time.Advance(TimeSpan.FromMinutes(6));
        RenewAll(factory.Services.GetRequiredService<AttemptAuthorityService>());
        _time.Advance(TimeSpan.FromMinutes(5));
        await RegisterMachineAsync(http, 26);
        var later = new List<Answer>();
        for (var index = 0; index < 9; index++)
            later.Add(index % 2 == 0
                ? await ReviewClaimAsync(http, Review[index / 2 % 2])
                : await CodingClaimAsync(http, Coding[index / 2 % 2], preflight));
        Assert.True(later.Count(answer => answer.Claimed) == 3, string.Join("\n", later.Select(answer => answer.ToString())));
        Assert.All(later.Where(answer => !answer.Claimed), answer => Assert.Equal("host-start-memory", answer.Reason));
    }

    [Fact]
    public async Task Second_machine_receives_work_independently_and_a_restart_keeps_the_answer()
    {
        var reviews = SeedCards("AGT-R", TaskStates.AutoReview, 7);
        string refusal;
        using (var factory = BuildFactory())
        {
            using var http = Client(factory);
            SeedReviews(factory.Services, reviews);
            await RegisterMachineAsync(http, 40);
            for (var index = 0; index < 5; index++)
                Assert.True((await ReviewClaimAsync(http, Review[index % 2])).Claimed);
            var refused = await ReviewClaimAsync(http, Review[0]);
            Assert.Equal("host-start-memory", refused.Reason);
            refusal = refused.Detail!;

            await RegisterAsync(http, "runner-01-review", OtherHost, ReviewCapabilities, 40);
            var other = await ReviewClaimAsync(http, "runner-01-review");
            Assert.True(other.Claimed, other.ToString());
        }

        // No runner has registered with the new process yet.
        using var restarted = BuildFactory();
        var verdict = restarted.Services.GetRequiredService<HostStartAdmission>().Decide(Review[0], Kori);
        Assert.False(verdict.Admitted);
        Assert.Equal(refusal, verdict.Detail);
    }

    [Fact]
    public async Task Run_that_ended_after_two_minutes_no_longer_reserves_memory()
    {
        SeedCards("AGT-R", TaskStates.AutoReview, 1);
        using var factory = BuildFactory();
        using var http = Client(factory);
        await RegisterMachineAsync(http, 40);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var admission = factory.Services.GetRequiredService<HostStartAdmission>();
        var runs = Enumerable.Range(0, 5).Select(index => StartRun(authority, $"RUN-{index}", Coding[index % 2], Kori)).ToArray();
        Assert.False(admission.Decide(Review[0], Kori).Admitted);

        _time.Advance(TimeSpan.FromMinutes(2));
        Settle(authority, runs[0]);

        Assert.True(admission.Decide(Review[0], Kori).Admitted);
    }

    private sealed record Answer(string Runner, bool Claimed, string? Reason, string? Detail);

    private static async Task<Answer> ReviewClaimAsync(HttpClient http, string runner)
    {
        using var response = await http.PostAsJsonAsync($"/api/v1/runners/{runner}/review-claims",
            new Contract.ReviewClaimRequest(runner, runner + ":1") { RequestedTtlSeconds = 600 });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var claim = (await response.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
        return new(runner, claim.Status == "claimed", claim.Reason, claim.Message);
    }

    private static async Task<Answer> CodingClaimAsync(HttpClient http, string runner, Wire.RunnerProjectPreflightReport? preflight)
    {
        var claim = await PostCodingClaimAsync(http, runner, preflight);
        return new(runner, claim.Status == Wire.RunnerClaimStatus.Claimed, claim.AdmissionReason ?? claim.Status.ToString(), claim.Message);
    }

    private static async Task<Wire.RunnerClaimResponse> PostCodingClaimAsync(
        HttpClient http, string runner, Wire.RunnerProjectPreflightReport? preflight)
    {
        using var response = await http.PostAsJsonAsync("/api/runner/claim",
            new Wire.RunnerClaimRequest(runner, Kori, Kori, 1, "remote-runner", RequestedTtlSeconds: 600)
            {
                CapabilityInstanceId = runner + ":1",
                ProjectPreflight = preflight,
            }, Json);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<Wire.RunnerClaimResponse>(Json))!;
    }

    /// <summary>Assigns the project to the machine and returns the preflight report of its first claim offer.</summary>
    private async Task<Wire.RunnerProjectPreflightReport> PrepareCodingAsync(HttpClient http)
    {
        (await http.PutAsJsonAsync($"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = Kori, remoteExecutionEnabled = true })).EnsureSuccessStatusCode();
        (await http.PostAsJsonAsync("/api/projects/PROJ-001/urls",
            new { label = "repo", url = RepositoryUrl })).EnsureSuccessStatusCode();
        var offer = await PostCodingClaimAsync(http, Coding[0], null);
        Assert.True(offer.Status == Wire.RunnerClaimStatus.PreflightRequired, $"{offer.Status}: {offer.Message}");
        return new(offer.ProjectId!, offer.RegistrationFingerprint!, true, "ready", Now,
            offer.RepositoryUrl!, offer.RepositoryUrl!);
    }

    private async Task RegisterMachineAsync(HttpClient http, long availableGiB)
    {
        foreach (var runner in Coding)
            await RegisterAsync(http, runner, Kori, CodingCapabilities, availableGiB);
        foreach (var runner in Review)
            await RegisterAsync(http, runner, Kori, ReviewCapabilities, availableGiB);
    }

    private static readonly string[] CodingCapabilities =
    [
        Contract.CapabilityProtocol.CodingExecutor,
        Contract.CapabilityProtocol.CliExecution(CliTypes.Claude),
        Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Claude),
    ];

    private static readonly string[] ReviewCapabilities =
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

    private async Task RegisterAsync(HttpClient http, string runner, string host, string[] capabilities, long availableGiB)
    {
        var instance = runner + ":1";
        var coding = capabilities == CodingCapabilities;
        (await http.PutAsJsonAsync($"/api/v1/runners/{runner}",
            new Contract.RegisterRunnerRequest(host, host, instance, "1.0.0", Contract.TaskServerProtocol.Current,
                coding ? [Contract.ReviewCapabilities.CodingExecutor] : capabilities,
                BootstrapMaxParallelism: 8))).EnsureSuccessStatusCode();
        (await http.PutAsJsonAsync($"/api/v1/runners/{runner}/capabilities", new Contract.CapabilityAdvertisementRequest(
            runner, instance, Contract.CapabilityProtocol.CurrentSchemaVersion, Now, 300, ++_generation,
            coding ? capabilities.Select(key => new Contract.AdvertisedCapabilityDto(key, "executor", "ready",
                    Version: key == Contract.CapabilityProtocol.CliExecution(CliTypes.Claude)
                        ? Contract.ClaudeCliRelease.MinimumVersionForModel(ModelIds.ClaudeOpus56) : null))
                .Append(new Contract.AdvertisedCapabilityDto(
                    Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Claude, ModelIds.ClaudeOpus56),
                    "model-acceptance", "ready")).ToArray()
                : [new(Contract.ReviewCapabilities.CodexCheckoutRead, "review", "ready")],
            Telemetry: new Contract.HostTelemetrySnapshotDto(Now, 10, 2, 2, 2, (47 - availableGiB) * GiB, 47 * GiB,
                null, null, null, null, 28, 0, MemoryAvailableBytes: availableGiB * GiB)))).EnsureSuccessStatusCode();
    }

    private string[] SeedCards(string prefix, string state, int count)
        => Enumerable.Range(1, count).Select(index =>
        {
            var key = $"{prefix}-{index}";
            var folder = Path.Combine(_watchPath, state, key);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = key, ["key"] = key, ["title"] = key, ["state"] = state, ["order"] = index,
                ["agent"] = "claude", ["kind"] = TaskKinds.Task, ["enteredLaneAt"] = Now,
            }));
            File.WriteAllText(Path.Combine(folder, "prompt.md"), "Prompt.");
            File.WriteAllText(Path.Combine(folder, "status.md"), "Result: pending.");
            return key;
        }).ToArray();

    private static RunAttemptDto StartRun(AttemptAuthorityService authority, string key, string runner, string host)
        => authority.AcquireRun(key, Contract.RepositoryIdentityContract.FromUrl(RepositoryUrl)!, null,
            runner, host, 600, "seed-run-" + key).RunAttempt!;

    private static void Settle(AttemptAuthorityService authority, RunAttemptDto run)
        => Assert.True(authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle-" + run.AttemptId),
            Outcome = "done",
            ResultSha = ResultSha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(
                run.RepositoryId, run.AttemptId, "4136f00d4136f00d4136f00d4136f00d4136f00d", ResultSha,
                "refs/heads/agent-studio/results/" + run.AttemptId, null, new string('a', 64), RepositoryUrl: RepositoryUrl),
        }).Accepted);

    /// <summary>A lease lives ten minutes at most, so running work renews it.</summary>
    private static void RenewAll(AttemptAuthorityService authority)
    {
        foreach (var lease in authority.ReadExecutionLeases().Attempts)
        {
            var renewed = lease.Kind == "review"
                ? authority.ListActiveReviewAttempts().Where(review => review.AttemptId == lease.AttemptId)
                    .Select(review => authority.RenewReview(new AttemptWriteReference(review.AttemptId, review.LastFence,
                        review.AuthorityEpoch, "renew-" + review.AttemptId), lease.ExecutorId, 600)).Single()
                : authority.GetRun(lease.AttemptId) is { } run
                    ? authority.RenewRun(new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch,
                        "renew-" + run.AttemptId), lease.ExecutorId, 600) : null;
            Assert.True(renewed?.Accepted, renewed?.Message);
        }
    }

    /// <summary>Queues one review per card; the coded run ended on a machine outside this test.</summary>
    private static void SeedReviews(IServiceProvider services, IEnumerable<string> keys)
    {
        var authority = services.GetRequiredService<AttemptAuthorityService>();
        foreach (var key in keys)
        {
            var run = StartRun(authority, key, "elsewhere-coding", "elsewhere");
            Settle(authority, run);
            Assert.True(authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
                key, run.RepositoryId, ResultSha, run.AttemptId, "requirements", "policy", [],
                "seed-review-" + key, RepositoryUrl: RepositoryUrl)).Accepted);
        }
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return http;
    }

    private WebApplicationFactory<Program> BuildFactory() =>
        new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.WithoutAutomaticCheckout();
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _workspace,
                        [AgentStudio.Cli.DemoQuotaSnapshots.ModeKey] = AgentStudio.Cli.DemoQuotaSnapshots.EmptyFixtureMode,
                        ["Security:Profile"] = "local",
                        ["AllowedHosts"] = "*",
                        ["WatchPaths:0:Name"] = ProjectName,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _watchPath,
                        ["WatchPaths:0:RepositoryPath"] = _watchPath,
                        ["ReviewDecisionOrchestrator:Enabled"] = "false",
                        ["Runner:ReviewInfrastructureRetry:Enabled"] = "false",
                    }));
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.AddSingleton<TimeProvider>(_time);
                    services.RemoveAll<AttemptAuthorityService>();
                    services.AddSingleton(provider => new AttemptAuthorityService(
                        provider.GetRequiredService<IConfiguration>(),
                        provider.GetRequiredService<ILogger<AttemptAuthorityService>>(),
                        () => _time.GetUtcNow().UtcDateTime,
                        provider.GetRequiredService<IAtomicJsonFileWriter>()));
                    services.RemoveAll<RunLeaseService>();
                    services.AddSingleton(provider => new RunLeaseService(
                        provider.GetRequiredService<ILogger<RunLeaseService>>(),
                        provider.GetRequiredService<AttemptAuthorityService>(),
                        () => _time.GetUtcNow().UtcDateTime));
                });
            });
}
