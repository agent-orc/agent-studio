extern alias Runner;

using System.Net.Http.Json;
using AgentStudio.Cli;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;
using RClaim = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimRequest;
using RClaimStatus = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus;
using ROptions = Runner::AgentRunner.RunnerOptions;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-2751: cross-CLI quota-aware admission, exercised end-to-end through the
/// remote execution paths that sit outside the shared local one-shot boundary:
/// the remote-claim candidate loop
/// (<c>/api/runner/claim</c>) and the review-attempt claim
/// (<c>/api/v1/runners/{runnerId}/review-claims</c>). Both paths must:
/// (a) route a quota-exhausted card to the other equivalence-catalogue family
/// where a pair is published by <see cref="ModelEquivalenceCatalog"/>, with no
/// <c>cli-model-routing.json</c> profile configured, (b) persist a durable
/// <c>quota-fallback.json</c> marker for the owning task, and (c) leave the
/// frozen source-of-truth (the task's own configured cli/model for a claim,
/// the immutable ReviewAttempt's persisted plan for a review claim) untouched.
/// </summary>
public sealed class QuotaFallbackCrossPathTests : IDisposable
{
    [Theory]
    [InlineData("indeterminate", true, false)]
    [InlineData("healthy", false, false)]
    [InlineData("busy", true, false)]
    [InlineData("indeterminate", true, true)]
    public async Task Restarting_host_waits_for_codex_and_a_verified_host_claims_the_original_preference(
        string health, bool modelReady, bool secondHost)
    {
        const string key = "AGT-CODEX-STARTUP";
        SeedTask(TaskStates.Ready, key, "Codex preference", "Run on the planned route.",
            cliType: CliTypes.Codex, model: ModelIds.Gpt62Sol, thinkingLevel: "medium");
        SeedExhaustedQuota(CliTypes.Codex, 26, TimeSpan.FromHours(3));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, advertiseStandardCodex: modelReady, codexHealth: health);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/startup.git");
        var registry = factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        var request = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner",
            IdempotencyKey: "startup", CapabilityInstanceId: registry.CurrentInstanceId(RunnerId));
        var first = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, first.Status);
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(key, _watchPath)!;
        Assert.Equal(TaskStates.Ready, card.State);
        Assert.Contains("checking its sign-ins", RemoteDispatchRejectionStore.Read(card.FolderPath)?.Reason);
        Assert.Null(QuotaWaitMarker.TryRead(card.FolderPath));

        var next = secondHost ? "second-runner" : RunnerId;
        using var nextClient = new RClient(http, next);
        await RegisterCodingRunnerAsync(nextClient, http, advertiseStandardCodex: true, codexHealth: "healthy",
            runnerId: next);
        var claim = await ClaimWithSuccessfulPreflightAsync(nextClient, request with
        {
            RunnerId = next, CapabilityInstanceId = registry.CurrentInstanceId(next), IdempotencyKey = "verified",
        });
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal(ModelIds.Gpt62Sol, claim.RunSpec?.Model);
    }

    [Theory]
    [InlineData("unavailable", 0)]
    [InlineData("indeterminate", 10)]
    public async Task Host_fallback_names_the_refusal_or_elapsed_probe_and_is_not_an_active_quota_switch(
        string authentication, int elapsedMinutes)
    {
        const string key = "AGT-CODEX-TIMEOUT";
        SeedTask(TaskStates.Ready, key, "Codex preference", "Run on the planned route.",
            cliType: CliTypes.Codex, model: ModelIds.Gpt62Sol, thinkingLevel: "medium");
        SeedExhaustedQuota(CliTypes.Codex, 26, TimeSpan.FromHours(3));
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 1, 13, 35, TimeSpan.Zero));
        using var factory = BuildFactory(services => services.AddSingleton<TimeProvider>(clock));
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, advertiseStandardCodex: true,
            observedAt: clock.GetUtcNow().UtcDateTime, codexHealth: authentication);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/timeout.git");
        var registry = factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        var instance = registry.CurrentInstanceId(RunnerId);
        if (elapsedMinutes > 0)
        {
            clock.Advance(TimeSpan.FromSeconds(599));
            Assert.Equal(Contract.ModelAcceptanceAdmission.Pending,
                registry.ModelAdmission(RunnerId, instance, CliTypes.Codex, ModelIds.Gpt62Sol));
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner",
            IdempotencyKey: "startup-fallback", CapabilityInstanceId: instance), clock.GetUtcNow().UtcDateTime);
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal(ModelIds.ClaudeSonnet5, claim.RunSpec?.Model);
        var folder = Path.Combine(_watchPath, TaskStates.Progress, key);
        var events = factory.Services.GetRequiredService<TimelineLog>().ReadAll(folder);
        var activated = Assert.Single(events, item => item.Kind == TimelineEventKinds.QuotaFallbackActivated);
        Assert.Equal(Contract.SelectionRules.HostCapability, activated.Details!["reason"]);
        if (elapsedMinutes > 0) Assert.Contains("10 minutes", activated.Summary);
        var fallback = QuotaFallbackMarker.TryRead(folder)?.ModelFallback;
        Assert.Equal(Contract.SelectionRules.HostCapability, fallback?.Reason);
        Assert.Null(fallback?.UsedPct);
        var ledger = factory.Services.GetRequiredService<ModelSelectionLedger>();
        Assert.Contains(ledger.Query(project: ProjectName).Events, entry => entry.Kind == "switched"
            && entry.Rule == Contract.SelectionRules.HostCapability && entry.ReturnToPrimaryAt is null);
        Assert.DoesNotContain(ledger.Active(), entry => entry.Kind == "switched");
    }

    [Theory]
    [InlineData(false, CliTypes.Claude, ModelIds.ClaudeSonnet5)]
    [InlineData(true, CliTypes.Claude, ModelIds.ClaudeSonnet5)]
    public async Task Monolith_claim_switches_capacity_model_on_one_host(
        bool siblingAlsoAtCapacity, string expectedCli, string expectedModel)
    {
        const string taskKey = "AGT-CAPACITY-CLAIM";
        SeedTask(TaskStates.Ready, taskKey, "Capacity claim", "Do the configured thing.",
            cliType: CliTypes.Codex, model: ModelIds.Gpt62Sol, thinkingLevel: "medium");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, advertiseStandardCodex: true);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/capacity-claim.git");
        var health = factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        health.MarkModelCapacity(RunnerId, CliTypes.Codex, ModelIds.Gpt62Sol);
        if (siblingAlsoAtCapacity)
            health.MarkModelCapacity(RunnerId, CliTypes.Codex, ModelIds.Gpt56Sol);

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner",
            IdempotencyKey: $"capacity-{siblingAlsoAtCapacity}"));

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal(expectedCli, claim.RunSpec?.CliType);
        Assert.Equal(expectedModel, claim.RunSpec?.Model);
        var switchReceipt = factory.Services.GetRequiredService<ModelSelectionLedger>()
            .Query(project: ProjectName).Events.First(entry =>
                entry.Kind == "switched" && entry.To?.Model == expectedModel
                && entry.From?.Model == ModelIds.Gpt62Sol);
        Assert.Equal(claim.TaskKey, switchReceipt.TaskKey);
        Assert.Equal(ModelIds.Gpt62Sol, switchReceipt.From?.Model);
        Assert.False(string.IsNullOrWhiteSpace(switchReceipt.Reason));
        Assert.Equal(ModelIds.Gpt62Sol,
            factory.Services.GetRequiredService<TaskScannerService>()
                .FindJob(taskKey, _watchPath)?.Model);
    }

    [Fact]
    public async Task Unauthorized_codex_on_claim_host_switches_only_that_host_to_claude()
    {
        const string taskKey = "AGT-UNAUTHORIZED-CLAIM";
        SeedTask(TaskStates.Ready, taskKey, "Unauthorized provider claim", "Do the configured thing.",
            cliType: CliTypes.Codex, model: ModelIds.Gpt62Sol, thinkingLevel: "medium");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, advertiseStandardCodex: true);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/unauthorized-claim.git");
        var health = factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        var instance = health.CurrentInstanceId(RunnerId)!;
        health.ReportCapabilityFailure(RunnerId, new Contract.CapabilityFailureRequest(
            RunnerId, instance, Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Codex),
            "ProviderUnauthorized", "Codex returned 401", DateTime.UnixEpoch,
            "unauthorized-codex-claim"));
        Assert.True(health.IsProviderUnauthorized(RunnerId, CliTypes.Codex));
        Assert.False(health.IsProviderUnauthorized(RunnerId, CliTypes.Claude));

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner",
            IdempotencyKey: "unauthorized-claim"));

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal(CliTypes.Claude, claim.RunSpec?.CliType);
        Assert.Equal(ModelIds.ClaudeSonnet5, claim.RunSpec?.Model);
    }

    [Theory]
    [InlineData("2.1.332", "preference", ModelIds.ClaudeOpus56, ModelIds.ClaudeOpus55)]
    [InlineData("2.1.332", "preference", ModelIds.ClaudeSonnet56, ModelIds.ClaudeSonnet55)]
    [InlineData("2.1.354", "preference", ModelIds.ClaudeOpus56, ModelIds.ClaudeOpus56)]
    [InlineData("2.1.332", "hard", ModelIds.ClaudeOpus56, null)]
    public async Task Remote_claim_runs_a_claude_56_route_on_55_on_a_host_below_claude_code_21354(
        string claudeVersion, string pinMode, string model, string? expectedModel)
    {
        const string taskKey = "AGT-CLAUDE-56-CLAIM";
        SeedTask(TaskStates.Ready, taskKey, "Claude 5.6 default route", "Do the configured thing.",
            cliType: CliTypes.Claude, model: model, thinkingLevel: "high", pinMode: pinMode);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, claudeVersion: claudeVersion);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/claude-56-claim.git");

        var request = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner",
            IdempotencyKey: $"claude-56-{claudeVersion}-{pinMode}-{model}");
        if (expectedModel is null)
        {
            var refused = await client.ClaimAsync(request, CancellationToken.None);
            Assert.NotEqual(RClaimStatus.Claimed, refused.Status);
            var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(taskKey, _watchPath);
            Assert.Equal(TaskStates.Ready, card?.State);
            return;
        }

        var claim = await ClaimWithSuccessfulPreflightAsync(client, request);

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal(CliTypes.Claude, claim.RunSpec?.CliType);
        Assert.Equal(expectedModel, claim.RunSpec?.Model);
        Assert.Equal("high", claim.RunSpec?.ThinkingLevel);
        Assert.Equal(model, factory.Services.GetRequiredService<TaskScannerService>().FindJob(taskKey, _watchPath)?.Model);
        if (expectedModel != model)
        {
            var receipt = factory.Services.GetRequiredService<ModelSelectionLedger>()
                .Query(project: ProjectName).Events.First(entry => entry.To?.Model == expectedModel);
            Assert.Equal(model, receipt.From?.Model);
            Assert.Equal(Contract.SelectionRules.HostCapability, receipt.Rule);
        }
    }

    // AGT-5515: a refused card gets another route and the next claim of the same host takes it.
    [Theory]
    [InlineData("route", "preference", CliTypes.Codex, ModelIds.Gpt6Sol)]
    [InlineData("model", "preference", CliTypes.Claude, ModelIds.ClaudeOpus5)]
    [InlineData("cli-type", "preference", CliTypes.Codex, ModelIds.Gpt62Sol)]
    // The planner turns the same refusal of a hard pin into a wait of the provider.
    [InlineData("model", "hard", CliTypes.Claude, ModelIds.ClaudeOpus5)]
    public async Task Route_change_clears_the_model_refusal_and_the_next_claim_takes_the_card(
        string endpoint, string pinMode, string expectedCli, string expectedModel)
    {
        const string taskKey = "AGT-REFUSED-ROUTE";
        SeedTask(TaskStates.Ready, taskKey, "Refused route", "Do the configured thing.",
            cliType: CliTypes.Claude, model: ModelIds.ClaudeHaiku55, thinkingLevel: "low", pinMode: pinMode);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, advertiseStandardCodex: true);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/refused-route.git");
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();

        var refused = await client.ClaimAsync(new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner",
            IdempotencyKey: "refused-route"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, refused.Status);
        var refusal = scanner.FindJob(taskKey, _watchPath)!.RemoteDispatchRejection;
        if (pinMode == "hard")
            Assert.Equal((RemoteDispatchRejection.QuotaAdmissionCode, CliTypes.Claude), (refusal?.Code, refusal?.QuotaCliType));
        else
            Assert.Equal(("host-model-unavailable", Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Claude, ModelIds.ClaudeHaiku55)),
                (refusal?.Code, refusal?.Capability));

        object body = endpoint switch
        {
            "model" => new { model = expectedModel },
            "cli-type" => new { cliType = expectedCli },
            _ => new { cliType = expectedCli, model = expectedModel, thinkingLevel = "medium" },
        };
        using var changed = await http.PutAsJsonAsync($"/api/tasks/{taskKey}/{endpoint}", body);
        changed.EnsureSuccessStatusCode();
        Assert.Null(scanner.FindJob(taskKey, _watchPath)!.RemoteDispatchRejection);
        Assert.Null(RemoteDispatchRejectionStore.Read(Path.Combine(_watchPath, TaskStates.Ready, taskKey)));

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", IdempotencyKey: $"rerouted-{endpoint}"));
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal(expectedCli, claim.RunSpec?.CliType);
        Assert.Equal(expectedModel, claim.RunSpec?.Model);
    }

    private const string ProjectName = "quota-fallback-cross-path";
    private const string RunnerId = "quota-fallback-runner";

    private readonly string _workspace;
    private readonly string _watchPath;
    private string? _quotaMode = DemoQuotaSnapshots.EmptyFixtureMode;

    public QuotaFallbackCrossPathTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "atp-quota-fallback-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
        SeedOrchestratorSessions();
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>
    /// Seeds a cached quota snapshot showing <paramref name="cliType"/> over its
    /// configured cap, written to disk BEFORE the host is ever started so that
    /// <c>QuotaService</c>'s constructor-time hydration (the only place it reads
    /// the cache from disk) picks it up. <c>WebApplicationFactory</c> builds the
    /// DI container lazily (on the first client/service resolution), so writing
    /// the file in the test body before <c>BuildFactory().CreateClient()</c> is
    /// enough - no special test hook is required.
    /// </summary>
    private void SeedExhaustedQuota(string cliType, double usedPct, TimeSpan resetIn)
    {
        // These cases need QuotaService to hydrate the test workspace's cache.
        _quotaMode = null;
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _workspace })
            .Build();
        var store = new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance);
        var now = DateTime.UtcNow;
        store.Write([
            new QuotaSnapshot
            {
                CliType = cliType,
                FetchedAt = now,
                Windows =
                [
                    new QuotaWindow
                    {
                        Label = "5-hour",
                        UsedPct = usedPct,
                        ResetAt = now.Add(resetIn),
                    },
                ],
            },
        ]);
    }

    // ── Test A: remote-claim (/api/runner/claim) picks the equivalence fallback ──
    [Theory]
    [InlineData(CliTypes.Claude, ModelIds.ClaudeSonnet5, "high", CliTypes.Codex, ModelIds.Gpt62Sol, "medium")]
    public async Task Remote_claim_routes_a_quota_exhausted_card_to_the_equivalent_family(
        string configuredCli,
        string configuredModel,
        string configuredThinking,
        string expectedCli,
        string expectedModel,
        string expectedThinking)
    {
        var taskKey = $"AGT-QUOTA-CLAIM-{configuredCli.ToUpperInvariant()}";
        SeedTask(
            TaskStates.Ready, taskKey, "Card queued during quota incident", "Do the configured thing.",
            cliType: configuredCli, model: configuredModel, thinkingLevel: configuredThinking);

        // The configured family is at 98% of its 5-hour window (cap default
        // 95%), reset a few hours out. No cli-model-routing.json profile is
        // written: the catalogue alone must derive the equal-strength route.
        SeedExhaustedQuota(configuredCli, 98, TimeSpan.FromHours(3));

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);

        // The runner advertises BOTH codex and claude capability/provider-auth
        // (RegisterCodingRunnerAsync's default). Capability admission runs
        // against the RESOLVED (post-quota) cli, so a runner that only ever
        // spoke codex for this card can still claim it once quota routes it to
        // claude - but this fixture keeps both ready to avoid conflating the
        // capability check with the quota-routing behavior under test.
        await RegisterCodingRunnerAsync(client, http, advertiseStandardCodex: true);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(
            http,
            $"https://github.com/example/quota-claim-fallback-{configuredCli}.git");
        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        Assert.Equal(CardRouteWriteStatus.Applied, mutations.SetJobRoute(taskKey, configuredCli,
            configuredModel, configuredThinking, "preference", _watchPath).Status);

        var claimRequest = new RClaim(
            RunnerId,
            ProjectName,
            "host",
            1,
            "remote-runner",
            IdempotencyKey: $"quota-fallback-{configuredCli}");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, claimRequest);

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.False(string.IsNullOrWhiteSpace(claim.TaskKey));
        Assert.NotNull(claim.RunSpec);
        Assert.Equal(expectedCli, claim.RunSpec!.CliType);
        Assert.Equal(expectedModel, claim.RunSpec.Model);
        Assert.Equal(expectedThinking, claim.RunSpec.ThinkingLevel);
        var runs = await http.GetFromJsonAsync<AgentStudio.Runner.RunTimeline>(
            $"/api/tasks/{taskKey}/runs?project={ProjectName}");
        var run = Assert.Single(runs!.Runs);
        Assert.Contains($"{expectedCli} / {expectedModel} / {expectedThinking}", run.RouteChange);
        Assert.Contains("quota", run.RouteChange, StringComparison.OrdinalIgnoreCase);

        // An idempotent re-delivery is the same launch, so it must replay the
        // already-resolved spec rather than rebuilding the capped card route.
        var replay = await client.ClaimAsync(claimRequest, CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, replay.Status);
        Assert.Equal(expectedCli, replay.RunSpec?.CliType);
        Assert.Equal(expectedModel, replay.RunSpec?.Model);
        Assert.Equal(expectedThinking, replay.RunSpec?.ThinkingLevel);

        // The move keeps the card's on-disk folder name (its "id"), while the
        // wire TaskKey the claim returns is the project's own assigned key
        // ("QFC-1"-style) - a separate, auto-backfilled field. Locate the
        // moved folder by the id this fixture seeded the card under.
        var claimedFolder = Path.Combine(_watchPath, TaskStates.Progress, taskKey);
        Assert.True(Directory.Exists(claimedFolder), "claimed card did not move to 2-progress");

        var timeline = factory.Services.GetRequiredService<TimelineLog>().ReadAll(claimedFolder);
        var fallbackEvent = Assert.Single(
            timeline, e => e.Kind == TimelineEventKinds.QuotaFallbackActivated);
        Assert.Equal(TimelineActors.System, fallbackEvent.Actor);
        Assert.Equal(expectedCli, fallbackEvent.Details!["fallbackCli"]);
        Assert.Equal(expectedModel, fallbackEvent.Details["fallbackModel"]);
        Assert.Equal(configuredCli, fallbackEvent.Details["primaryCli"]);

        var marker = QuotaFallbackMarker.TryRead(claimedFolder);
        Assert.NotNull(marker);
        Assert.Equal(expectedCli, marker!.CliType);
        Assert.Equal(expectedModel, marker.Model);
        Assert.Equal(expectedThinking, marker.ThinkingLevel);
        Assert.Equal("quota-cap", marker.ModelFallback?.Reason);
        Assert.Equal("5-hour", marker.ModelFallback?.Window);
        Assert.Contains("TokenEconomy", marker.ModelFallback?.CatalogueVersion);
        var ledgerPage = await http.GetFromJsonAsync<ModelSelectionEventPage>(
            $"/api/model-selection/events?provider={expectedCli}&project={ProjectName}&consumer=coding&rule=quota-cap&from={configuredModel}&to={expectedModel}");
        var selection = Assert.Single(ledgerPage!.Events);
        Assert.Equal(selection.Id, fallbackEvent.Details["selectionEventId"]);
    }

    [Fact]
    public async Task Remote_claim_waits_when_migrated_codex_preference_has_no_published_quota_equivalent()
    {
        const string taskKey = "AGT-QUOTA-CLAIM-CODEX";
        SeedTask(TaskStates.Ready, taskKey, "Card queued during quota incident", "Do the configured thing.",
            cliType: CliTypes.Codex, model: ModelIds.Gpt6Sol, thinkingLevel: "xhigh");
        SeedExhaustedQuota(CliTypes.Codex, 98, TimeSpan.FromHours(3));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, advertiseStandardCodex: true);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/quota-claim-fallback-codex.git");

        var claim = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner",
            IdempotencyKey: "quota-migrated-codex"), CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.Null(claim.RunSpec);
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(taskKey, _watchPath);
        Assert.NotNull(card);
        Assert.Equal(TaskStates.Ready, card.State);
        Assert.Equal(ModelIds.Gpt6Sol, card.Model);
        var rejection = RemoteDispatchRejectionStore.Read(card.FolderPath);
        Assert.NotNull(rejection);
        Assert.Equal("quota-admission", rejection.Code);
        Assert.Contains("no usable equivalent", rejection.Reason);
        Assert.Null(QuotaFallbackMarker.TryRead(card.FolderPath));
    }

    [Fact]
    public async Task Remote_claim_reports_missing_quota_evidence_when_the_host_accepts_the_model()
    {
        await AssertMissingQuotaClaim(advertiseModel: true);
    }

    [Fact]
    public async Task Remote_claim_reports_a_missing_model_capability_even_when_quota_evidence_is_missing()
    {
        await AssertMissingQuotaClaim(advertiseModel: false);
    }

    [Fact]
    public async Task Remote_claim_skips_a_card_without_a_model_when_the_host_provider_is_not_ready()
    {
        const string taskKey = "AGT-NO-MODEL";
        SeedTask(TaskStates.Ready, taskKey, "Claude card without a model", "Do the configured thing.",
            cliType: CliTypes.Claude);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, claudeAuthentication: "unavailable");
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/no-model.git");

        var claim = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", IdempotencyKey: "no-model",
            CapabilityInstanceId: factory.Services.GetRequiredService<V1ReviewExecutorRegistry>()
                .CurrentInstanceId(RunnerId)), CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.Contains("unavailable", claim.Message, StringComparison.OrdinalIgnoreCase);
        var rejection = RemoteDispatchRejectionStore.Read(Path.Combine(_watchPath, TaskStates.Ready, taskKey));
        Assert.Equal(Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Claude), rejection?.Capability);
    }

    private async Task AssertMissingQuotaClaim(bool advertiseModel)
    {
        const string taskKey = "AGT-MISSING-QUOTA-EVIDENCE";
        SeedTask(TaskStates.Ready, taskKey, "Codex card without quota evidence", "Do the configured thing.",
            cliType: CliTypes.Codex, model: ModelIds.Gpt62Sol, thinkingLevel: "high");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 7, 39, 50, TimeSpan.Zero));
        var quotaConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace,
            ["Security:Profile"] = "networked",
        }).Build();
        using var factory = BuildFactory(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(new QuotaService(NullLogger<QuotaService>.Instance, [], quotaConfig,
                new QuotaCacheStore(quotaConfig, NullLogger<QuotaCacheStore>.Instance), clock: clock));
        });
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, advertiseStandardCodex: advertiseModel,
            observedAt: clock.GetUtcNow().UtcDateTime);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/quota-evidence.git");
        var registry = factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        var instance = registry.CurrentInstanceId(RunnerId);
        if (!advertiseModel)
        {
            var pending = await client.ClaimAsync(new RClaim(
                RunnerId, ProjectName, "host", 1, "remote-runner",
                IdempotencyKey: "pending-model", CapabilityInstanceId: instance), CancellationToken.None);
            Assert.Equal(RClaimStatus.Empty, pending.Status);
            Assert.Contains("still checking its sign-ins and model access", pending.Message);
            Assert.Contains(ModelIds.Gpt62Sol, pending.Message);
        }

        clock.Advance(Contract.ModelAcceptanceAdmissionPolicy.UnknownGrace);
        Assert.Equal(advertiseModel ? Contract.ModelAcceptanceAdmission.Accepted : Contract.ModelAcceptanceAdmission.Refused,
            registry.ModelAdmission(RunnerId, instance, CliTypes.Codex, ModelIds.Gpt62Sol));

        var claim = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner",
            IdempotencyKey: "quota-evidence", CapabilityInstanceId: instance), CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.Null(claim.RunSpec);
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(taskKey, _watchPath);
        Assert.NotNull(card);
        Assert.Equal(TaskStates.Ready, card.State);
        Assert.Null(QuotaWaitMarker.TryRead(card.FolderPath));
        var rejection = RemoteDispatchRejectionStore.Read(card.FolderPath);
        Assert.NotNull(rejection);
        var held = factory.Services.GetRequiredService<PickupHoldSweep>().Sweep()
            .Single(item => item.JobId == taskKey);
        if (advertiseModel)
        {
            Assert.Equal("quota-evidence-missing", rejection.Code);
            Assert.StartsWith("Recovery required: There is no Codex quota reading yet.", rejection.Reason);
            Assert.Null(rejection.Capability);
            Assert.Equal(PickupHoldMechanisms.DispatchRejection, held.Hold.Mechanism);
            Assert.DoesNotContain(held.Hold.Resolutions, resolution =>
                resolution.Kind == PickupHoldResolutionKinds.RestoreRunnerCapability);

            var now = clock.GetUtcNow().UtcDateTime;
            factory.Services.GetRequiredService<QuotaService>().IngestHostReading(new Contract.HostQuotaReadingDto(
                CliTypes.Codex, new string('a', 64), RunnerId, now, "codex 0.150", "Plus",
                [new Contract.HostQuotaWindowDto("Weekly", 11, now.AddDays(7), null)], null));
            var recovered = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
                RunnerId, ProjectName, "host", 1, "remote-runner",
                IdempotencyKey: "quota-evidence-restored", CapabilityInstanceId: instance), checkedAt: now);
            Assert.Equal(RClaimStatus.Claimed, recovered.Status);
            Assert.Equal(ModelIds.Gpt62Sol, recovered.RunSpec?.Model);
            Assert.Null(RemoteDispatchRejectionStore.Read(Path.Combine(_watchPath, TaskStates.Progress, taskKey)));
        }
        else
        {
            var key = Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Codex, ModelIds.Gpt62Sol);
            Assert.Equal("host-capability-missing", rejection.Code);
            Assert.Equal(key, rejection.Capability);
            Assert.Contains("10 minutes", rejection.Reason);
            Assert.Equal(rejection.Reason, claim.Message);
            Assert.Equal(PickupHoldMechanisms.HostCapabilityMissing, held.Hold.Mechanism);
        }
    }

    // AGT-4692: three Codex cards at the head of Ready answer Wait on quota
    // admission; the claim must continue to the Claude card behind them, and
    // the waiting cards keep their queue position for the next claim.
    [Fact]
    public async Task Remote_claim_skips_quota_waiting_codex_cards_and_claims_the_claude_card_behind_them()
    {
        for (var index = 1; index <= 3; index++)
            SeedTask(TaskStates.Ready, $"AGT-QUOTA-WAIT-{index}", $"Codex card {index}", "Do the configured thing.",
                cliType: CliTypes.Codex, model: ModelIds.Gpt6Sol, thinkingLevel: "xhigh", order: index);
        SeedTask(TaskStates.Ready, "AGT-QUOTA-WAIT-CLAUDE", "Claude card", "Do the configured thing.",
            cliType: CliTypes.Claude, model: ModelIds.ClaudeOpus5, thinkingLevel: "low", order: 4);
        SeedExhaustedQuota(CliTypes.Codex, 98, TimeSpan.FromHours(3));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, advertiseStandardCodex: true);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/quota-wait-scan.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 3, "remote-runner", IdempotencyKey: "quota-wait-scan"));

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal(CliTypes.Claude, claim.RunSpec?.CliType);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "AGT-QUOTA-WAIT-CLAUDE")));
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        for (var index = 1; index <= 3; index++)
        {
            var waiting = scanner.FindJob($"AGT-QUOTA-WAIT-{index}", _watchPath);
            Assert.NotNull(waiting);
            Assert.Equal(TaskStates.Ready, waiting.State);
            Assert.Equal(index, waiting.Order);
            var rejection = RemoteDispatchRejectionStore.Read(waiting.FolderPath);
            Assert.Equal(RemoteDispatchRejection.QuotaAdmissionCode, rejection?.Code);
            Assert.Equal(CliTypes.Codex, rejection?.QuotaCliType);
            Assert.StartsWith("quota-wait codex", rejection!.Cause);
        }
        var held = factory.Services.GetRequiredService<PickupHoldSweep>().Sweep()
            .Single(card => card.JobId == "AGT-QUOTA-WAIT-1");
        Assert.Equal(PickupHoldMechanisms.QuotaWait, held.Hold.Mechanism);
        Assert.StartsWith("Waiting for Codex quota", held.Hold.Reason);
    }

    // AGT-4692: once Codex admission opens, the waiting cards are claimed in
    // their original queue order, the first of them first.
    [Fact]
    public async Task Remote_claim_takes_the_first_waiting_codex_card_once_codex_admission_opens()
    {
        for (var index = 1; index <= 3; index++)
            SeedTask(TaskStates.Ready, $"AGT-QUOTA-OPEN-{index}", $"Codex card {index}", "Do the configured thing.",
                cliType: CliTypes.Codex, model: ModelIds.Gpt6Sol, thinkingLevel: "xhigh", order: index);
        SeedExhaustedQuota(CliTypes.Codex, 98, TimeSpan.FromHours(3));
        using (var waitingFactory = BuildFactory())
        {
            using var http = waitingFactory.CreateClient();
            using var client = new RClient(http, RunnerId);
            await RegisterCodingRunnerAsync(client, http, advertiseStandardCodex: true);
            await AssignRemoteAsync(http);
            await AddRepositoryUrlAsync(http, "https://github.com/example/quota-wait-open.git");
            var waiting = await client.ClaimAsync(new RClaim(
                RunnerId, ProjectName, "host", 3, "remote-runner", IdempotencyKey: "quota-wait-closed"), CancellationToken.None);
            Assert.Equal(RClaimStatus.Empty, waiting.Status);
        }

        SeedExhaustedQuota(CliTypes.Codex, 5, TimeSpan.FromHours(3));
        using var openFactory = BuildFactory();
        using var openHttp = openFactory.CreateClient();
        using var openClient = new RClient(openHttp, RunnerId);
        await RegisterCodingRunnerAsync(openClient, openHttp, advertiseStandardCodex: true);
        var claim = await ClaimWithSuccessfulPreflightAsync(openClient, new RClaim(
            RunnerId, ProjectName, "host", 3, "remote-runner", IdempotencyKey: "quota-wait-open"));

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal(CliTypes.Codex, claim.RunSpec?.CliType);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "AGT-QUOTA-OPEN-1")));
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "AGT-QUOTA-OPEN-2")));
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "AGT-QUOTA-OPEN-3")));
    }

    // ── Test B: review-claim (/api/v1/runners/{id}/review-claims) re-resolves ──
    [Theory]
    // D4 keeps review fallbacks in the same capability class. The review route
    // retains medium thinking when Sonnet supports it, per the Dossier's
    // equivalence rule; the coding claim above still uses the catalogue's high.
    [InlineData(CliTypes.Codex, ModelIds.Gpt62Sol, "medium", CliTypes.Claude, ModelIds.ClaudeSonnet5, "high")]
    [InlineData(CliTypes.Claude, ModelIds.ClaudeSonnet5, "high", CliTypes.Codex, ModelIds.Gpt62Sol, "medium")]
    [InlineData(CliTypes.Codex, ModelIds.Gpt62Sol, "medium", CliTypes.Claude, ModelIds.ClaudeSonnet5, "high", true)]
    public async Task Review_claim_re_resolves_a_pinned_aspect_without_mutating_the_frozen_plan(
        string configuredCli,
        string configuredModel,
        string configuredThinking,
        string expectedCli,
        string expectedModel,
        string expectedThinking,
        bool timelineUnavailable = false)
    {
        var taskKey = $"AGT-QUOTA-REVIEW-{configuredCli.ToUpperInvariant()}";
        const string reviewRunnerId = "quota-fallback-review-runner";
        var repositoryUrl = "https://example.invalid/quota-fallback-review.git";
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(repositoryUrl)!;
        const string resultSha = "abcabcabcabcabcabcabcabcabcabcabcabcabca";

        SeedTask(
            TaskStates.AutoReview, taskKey, "Review with a codex-pinned aspect",
            "Prompt body for the aspect under review.");

        SeedExhaustedQuota(configuredCli, 98, TimeSpan.FromHours(2));

        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var factory = BuildFactory(services => services.AddSingleton(sp => new AttemptAuthorityService(
            sp.GetRequiredService<IConfiguration>(), NullLogger<AttemptAuthorityService>.Instance,
            () => clock.GetUtcNow().UtcDateTime)));
        using var http = factory.CreateClient();

        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var run = authority.AcquireRun(
            taskKey, repositoryId, null, RunnerId, "coding-host", 120,
            "quota-review-seed-run").RunAttempt!;
        var settled = authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "quota-review-seed-complete"),
            Outcome = "done",
            ResultSha = resultSha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(
                repositoryId,
                run.AttemptId,
                resultSha,
                resultSha,
                "refs/heads/main",
                null,
                new string('a', 64),
                RepositoryUrl: repositoryUrl),
        });
        Assert.True(settled.Accepted);

        // The immutable ReviewAttempt is minted with an agent-aspect command
        // already pinned to codex - the "already-open attempt" incident shape:
        // the plan was frozen before codex hit its cap.
        var aspects = new[] { "requirement-fit", "code-quality", "documentation-impact", "tests-and-evidence", "code-review-grade" };
        var frozenPlan = Contract.ReviewLibraryStepPolicy.Seal(new Contract.ReviewPlanDto(
            Commands: aspects.Select(aspect => new Contract.ReviewCommandDto(
                aspect == "code-review-grade" ? "post-code-review-grade" : "aspect-" + aspect,
                aspect, configuredCli, Array.Empty<string>(), ExecutionKind: Contract.ReviewCommandKinds.AgentAspect,
                CliType: configuredCli, Model: configuredModel, ThinkingLevel: configuredThinking)).ToArray(),
            RequiredAspects: aspects, LibraryVersion: 1), resultSha);
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, repositoryId, resultSha, run.AttemptId, "requirements", "policy",
            [], "quota-review-attempt-create",
            RepositoryUrl: repositoryUrl, ResultRef: "refs/heads/main", Plan: frozenPlan));
        Assert.True(created.Accepted);
        var attemptId = created.ReviewAttempt!.AttemptId;

        var options = new ROptions
        {
            ServerUrl = "http://in-process",
            RunnerId = reviewRunnerId,
            RunnerName = reviewRunnerId,
            Hostname = "review-host",
            BackendName = "remote-review",
            Role = "review",
            WorkDir = Path.Combine(_workspace, "coding-work-not-used"),
            ReviewWorkDir = Path.Combine(_workspace, "review-work"),
            StateDir = Path.Combine(_workspace, "review-state"),
            BaseBranch = "main",
            ClaudeCliBin = "unused",
            CodexCliBin = "codex",
            TtlSeconds = 120,
            HeartbeatSeconds = 1,
            RunTimeoutSeconds = 30,
            HostMaxParallelism = 1,
            PollSeconds = 1,
        };
        var instanceId = "review-host:quota-fallback";
        using var client = new RClient(
            http, reviewRunnerId, usesDurableTaskServer: true, options: options, runnerInstanceId: instanceId);
        await client.EnsureCompatibleAsync(CancellationToken.None);
        await client.RegisterAsync("quota fallback review host", "review-executor", CancellationToken.None);
        var observedAt = DateTime.UtcNow;
        var reviewCapabilities = await http.PutAsJsonAsync(
            $"/api/v1/runners/{reviewRunnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(
                reviewRunnerId, instanceId, Contract.CapabilityProtocol.CurrentSchemaVersion,
                observedAt, 180, observedAt.Ticks,
                [new Contract.AdvertisedCapabilityDto(
                    Contract.CapabilityProtocol.ModelAcceptance(expectedCli, expectedModel),
                    "model-acceptance", "unknown"),
                 new(Contract.CapabilityProtocol.ModelAcceptance(configuredCli, configuredModel), "model-acceptance", "ready"),
                 new(Contract.CapabilityProtocol.CliExecution("claude"), "cli-execution", "ready"),
                 new(Contract.CapabilityProtocol.ProviderAuthentication("claude"), "provider-auth", "ready"),
                 new(Contract.CapabilityProtocol.CliExecution("codex"), "cli-execution", "ready"),
                 new(Contract.CapabilityProtocol.ProviderAuthentication("codex"), "provider-auth", "ready"),
                 new(Contract.ReviewCapabilities.CodexCheckoutRead, "review", "ready")]));
        reviewCapabilities.EnsureSuccessStatusCode();

        var taskFolder = Path.Combine(_watchPath, TaskStates.AutoReview, taskKey);
        var timelinePath = TaskPaths.TimelineLog(taskFolder);
        if (timelineUnavailable)
            Directory.CreateDirectory(timelinePath);

        var unverified = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, instanceId, 120, AvailableSlots: 1),
            CancellationToken.None);
        var pending = authority.GetReview(attemptId)!;
        Assert.Equal(AttemptLifecycleState.Pending, pending.State);
        Assert.Null(pending.Lease);
        if (timelineUnavailable)
            Directory.Delete(timelinePath);
        else
            Assert.Single(factory.Services.GetRequiredService<TimelineLog>().ReadAll(taskFolder),
                entry => entry.Kind == TimelineEventKinds.ReviewClaimDeferred && entry.RunId == attemptId);

        var expectedKey = Contract.CapabilityProtocol.ModelAcceptance(expectedCli, expectedModel);
        Assert.Equal("empty", unverified.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.HostCapabilityMissing, unverified.Reason);
        Assert.Contains(expectedKey, unverified.MissingCapabilities!);
        Assert.Contains(expectedKey, unverified.Message, StringComparison.Ordinal);
        Assert.Contains(reviewRunnerId, unverified.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("quota reset", unverified.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(attemptId, Assert.Single(unverified.UnclaimableAttempts!).AttemptId);
        var queue = factory.Services.GetRequiredService<AutoReviewQueueStagnationWatchdog>().Refresh();
        Assert.Contains(expectedKey, queue.UnclaimableReason, StringComparison.Ordinal);

        reviewCapabilities = await http.PutAsJsonAsync(
            $"/api/v1/runners/{reviewRunnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(
                reviewRunnerId, instanceId, Contract.CapabilityProtocol.CurrentSchemaVersion,
                observedAt.AddSeconds(1), 180, observedAt.Ticks + 1,
                [new Contract.AdvertisedCapabilityDto(expectedKey, "model-acceptance", "ready"),
                 new(Contract.CapabilityProtocol.ModelAcceptance(configuredCli, configuredModel), "model-acceptance", "ready"),
                 new(Contract.CapabilityProtocol.CliExecution("claude"), "cli-execution", "ready"),
                 new(Contract.CapabilityProtocol.ProviderAuthentication("claude"), "provider-auth", "ready"),
                 new(Contract.CapabilityProtocol.CliExecution("codex"), "cli-execution", "ready"),
                 new(Contract.CapabilityProtocol.ProviderAuthentication("codex"), "provider-auth", "ready"),
                 new(Contract.ReviewCapabilities.CodexCheckoutRead, "review", "ready")]));
        reviewCapabilities.EnsureSuccessStatusCode();

        clock.Advance(TimeSpan.FromMinutes(1));
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, instanceId, 120, AvailableSlots: 1),
            CancellationToken.None);

        Assert.Equal("claimed", claim.Status);
        Assert.Null(factory.Services.GetRequiredService<ReviewClaimUnclaimableLog>().Latest(attemptId));
        Assert.NotNull(claim.Subject);
        Assert.Equal(5, claim.Subject!.Plan.Commands.Count);
        Assert.True(Contract.ReviewLibraryStepPolicy.ValidPlan(claim.Subject.Plan, resultSha));
        Assert.All(claim.Subject.Plan.Commands, command =>
        {
            Assert.Equal(expectedCli, command.CliType);
            Assert.Equal(expectedModel, command.Model);
            Assert.NotNull(command.ModelSelection?.LedgerId);
        });
        var returnedAspect = claim.Subject.Plan.Commands[0];
        Assert.Equal(expectedCli, returnedAspect.CliType);
        Assert.Equal(expectedModel, returnedAspect.Model);
        Assert.Equal(expectedThinking, returnedAspect.ThinkingLevel);
        Assert.Equal(expectedCli, returnedAspect.FileName);

        // The durable, persisted ReviewAttempt plan is untouched: a second,
        // independent read of the frozen source-of-truth still shows codex.
        var storedAfterClaim = authority.GetReview(attemptId)!;
        var storedAspect = storedAfterClaim.Subject.Plan!.Commands[0];
        Assert.All(storedAfterClaim.Subject.Plan.Commands, command => Assert.Null(command.ModelSelection));
        Assert.Equal(configuredCli, storedAspect.CliType);
        Assert.Equal(configuredModel, storedAspect.Model);
        Assert.Equal(configuredThinking, storedAspect.ThinkingLevel);

        var marker = QuotaFallbackMarker.TryRead(taskFolder);
        Assert.NotNull(marker);
        Assert.Equal(expectedCli, marker!.CliType);
        Assert.Equal(expectedModel, marker.Model);
        Assert.Equal(expectedThinking, marker.ThinkingLevel);
        Assert.Equal("quota-cap", marker.ModelFallback?.Reason);
        Assert.Equal("5-hour", marker.ModelFallback?.Window);
        Assert.Contains("TokenEconomy", marker.ModelFallback?.CatalogueVersion);
    }

    // ── MS-5: the remote coding claim asks the selection service ──
    [Fact]
    public async Task Remote_claim_asks_the_model_selection_service()
    {
        const string taskKey = "AGT-QUOTA-CLAIM-SPY";
        SeedTask(
            TaskStates.Ready, taskKey, "Card for the selection spy", "Do the configured thing.",
            cliType: CliTypes.Claude, model: ModelIds.ClaudeOpus5, thinkingLevel: "high");
        SpyModelSelectionService? spy = null;

        using var factory = BuildFactory(services => services.AddSingleton<IModelSelectionService>(sp =>
            spy = new SpyModelSelectionService(sp.GetRequiredService<ModelSelectionService>())));
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/quota-claim-spy.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", IdempotencyKey: "quota-claim-spy"));

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.NotNull(spy);
        var call = Assert.Single(spy!.Calls.Where(item => item.ExecutionPath == "remote-coding-claim").Take(1));
        Assert.Equal(Contract.SelectionConsumers.Coding, call.Request.Consumer);
        Assert.Equal(ProjectName, call.Request.Project);
        Assert.Equal(new Contract.SelectionPins(CliTypes.Claude, ModelIds.ClaudeOpus5, "high"), call.Request.Pins);
        Assert.NotNull(call.Request.Host);
        Assert.NotNull(call.HostAdmission);
        Assert.NotNull(call.CorrectnessFloor);
    }

    // ── helpers, mirroring RemoteRunnerEndToEndTests' conventions ───────────────

    private static async Task<AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimResponse> ClaimWithSuccessfulPreflightAsync(
        RClient client,
        RClaim request,
        DateTime? checkedAt = null)
    {
        var offered = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, offered.Status);
        Assert.False(string.IsNullOrWhiteSpace(offered.ProjectId));
        Assert.False(string.IsNullOrWhiteSpace(offered.RepositoryUrl));
        Assert.False(string.IsNullOrWhiteSpace(offered.RegistrationFingerprint));

        return await client.ClaimAsync(request with
        {
            ProjectPreflight = new AgentStudio.TaskServer.Contracts.RunnerWire.RunnerProjectPreflightReport(
                offered.ProjectId!, offered.RegistrationFingerprint!, true,
                "clone/fetch URLs match registration; write probe succeeded",
                checkedAt ?? DateTime.UtcNow, offered.RepositoryUrl!, offered.RepositoryUrl!),
        }, CancellationToken.None);
    }

    private static async Task<string> RegisterCodingRunnerAsync(
        RClient client, HttpClient http, bool advertiseStandardCodex = false, DateTime? observedAt = null,
        string? claudeVersion = null, string claudeAuthentication = "ready", string? codexHealth = null,
        string runnerId = RunnerId)
    {
        var observationTime = observedAt ?? DateTime.UtcNow;
        var clientId = await client.RegisterAsync(ProjectName, "service", CancellationToken.None);
        var instanceId = $"{Environment.MachineName}:{Environment.ProcessId}";
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{runnerId}",
            new Contract.RegisterRunnerRequest(
                ProjectName, runnerId, instanceId, "1.0.0", Contract.TaskServerProtocol.Current,
                [Contract.ReviewCapabilities.CodingExecutor]));
        registration.EnsureSuccessStatusCode();

        var capabilities = new List<Contract.AdvertisedCapabilityDto>
        {
            new(Contract.CapabilityProtocol.CodingExecutor, "executor"),
            new(Contract.CapabilityProtocol.GitFetch, "source"),
            new(Contract.CapabilityProtocol.GitPush, "source"),
            new(Contract.CapabilityProtocol.RepositoryAccess, "source"),
            new(Contract.CapabilityProtocol.Disk, "foundation"),
            new(Contract.CapabilityProtocol.TaskServerConnectivity, "foundation"),
        };
        foreach (var cliType in new[] { CliTypes.Claude, CliTypes.Codex })
        {
            capabilities.Add(new Contract.AdvertisedCapabilityDto(
                Contract.CapabilityProtocol.CliExecution(cliType), "cli-execution", "ready",
                Version: cliType == CliTypes.Claude ? claudeVersion : null));
            capabilities.Add(new Contract.AdvertisedCapabilityDto(
                Contract.CapabilityProtocol.ProviderAuthentication(cliType), "provider-auth",
                cliType == CliTypes.Claude ? claudeAuthentication : codexHealth == "unavailable" ? "unavailable" : "ready",
                Signal: cliType == CliTypes.Codex && codexHealth == "busy" ? "busy" : null,
                HealthOutcome: cliType == CliTypes.Codex && codexHealth is not ("unavailable" or "busy") ? codexHealth : "healthy",
                ServiceAvailability: "unknown", CredentialHealth: "unknown"));
        }
        foreach (var (provider, model) in new[]
                 {
                     (CliTypes.Claude, ModelIds.ClaudeOpus5),
                     (CliTypes.Claude, ModelIds.ClaudeSonnet5),
                     (CliTypes.Codex, ModelIds.Gpt6Sol),
                     (CliTypes.Codex, ModelIds.Gpt56Sol),
                 })
            capabilities.Add(new Contract.AdvertisedCapabilityDto(
                Contract.CapabilityProtocol.ModelAcceptance(provider, model),
                "model-acceptance", "ready"));
        // A runner advertises each version-gated Claude model its CLI offers as ready
        // and each one it does not offer as unavailable (RunnerCapabilityProbe).
        if (claudeVersion is not null)
            foreach (var model in Contract.ClaudeCliRelease.VersionGatedModels)
                capabilities.Add(new Contract.AdvertisedCapabilityDto(
                    Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Claude, model), "model-acceptance",
                    Contract.ClaudeCliRelease.Offers(model, claudeVersion) ? "ready" : "unavailable"));
        if (advertiseStandardCodex)
            capabilities.Add(new Contract.AdvertisedCapabilityDto(
                Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Codex, ModelIds.Gpt62Sol),
                "model-acceptance", "ready"));
        var advertised = await http.PutAsJsonAsync(
            $"/api/v1/runners/{runnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(
                runnerId, instanceId, Contract.CapabilityProtocol.CurrentSchemaVersion,
                observationTime, 900, observationTime.Ticks, capabilities,
                CredentialHealthVersion: codexHealth is null or "busy" ? null : 2));
        advertised.EnsureSuccessStatusCode();
        return clientId;
    }

    private static async Task AssignRemoteAsync(HttpClient http)
    {
        var assignment = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = true });
        assignment.EnsureSuccessStatusCode();
    }

    private static async Task AddRepositoryUrlAsync(
        HttpClient http, string repositoryUrl, string projectId = "PROJ-001")
    {
        var response = await http.PostAsJsonAsync(
            $"/api/projects/{projectId}/urls", new { label = "repo", url = repositoryUrl });
        response.EnsureSuccessStatusCode();
    }

    private void SeedTask(
        string state, string key, string title, string promptBody,
        string? cliType = null, string? model = null, string? thinkingLevel = null, int order = 1,
        string pinMode = "preference")
    {
        var dir = Path.Combine(_watchPath, state, key);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "task.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            id = key,
            title,
            state,
            order,
            agent = cliType ?? "claude",
            kind = TaskKinds.Task,
            cliType,
            model,
            thinkingLevel,
            pinMode,
        }));
        File.WriteAllText(Path.Combine(dir, "prompt.md"), promptBody);
        File.WriteAllText(Path.Combine(dir, "status.md"), "Result: pending.");
    }

    private void SeedOrchestratorSessions()
    {
        var projectSession = Path.Combine(
            _watchPath, ".orchestrator", "orchestrator-session.json");
        var globalSession = Path.Combine(
            _workspace, ".runtime", "global-orchestrator-session.json");
        Directory.CreateDirectory(Path.GetDirectoryName(projectSession)!);
        Directory.CreateDirectory(Path.GetDirectoryName(globalSession)!);
        const string session = "{\"sessionId\":\"quota-test-session\",\"model\":\"test\"}";
        File.WriteAllText(projectSession, session);
        File.WriteAllText(globalSession, session);
    }

    private WebApplicationFactory<Program> BuildFactory(Action<IServiceCollection>? services = null) =>
        new WebApplicationFactory<Program>()
            .WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Test");
                b.WithoutAutomaticCheckout();
                if (services is not null) b.ConfigureTestServices(services);
                b.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _workspace,
                        [DemoQuotaSnapshots.ModeKey] = _quotaMode,
                        ["WatchPaths:0:Name"] = ProjectName,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _watchPath,
                        ["WatchPaths:0:RepositoryPath"] = _watchPath,
                        ["ReviewDecisionOrchestrator:Enabled"] = "false",
                    });
                });
            });
}
