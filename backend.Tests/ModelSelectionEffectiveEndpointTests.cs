using AgentStudio.Infrastructure.Persistence;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ModelSelectionEffectiveEndpointTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "model-effective-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task One_shot_route_is_writable_and_previews_the_resolved_summary()
    {
        Directory.CreateDirectory(_root);
        var clock = new MutableClock(new DateTime(2030, 11, 4, 12, 0, 0, DateTimeKind.Utc));
        var now = clock.GetUtcNow().UtcDateTime;
        var settings = new Dictionary<string, string?> { ["TaskRepository"] = _root, ["Security:Profile"] = "local" };
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance).Write([
            new QuotaSnapshot { CliType = CliTypes.Claude, FetchedAt = now,
                Windows = [new() { Label = "Weekly", UsedPct = 10, ResetAt = now.AddDays(1) }] },
        ]);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Test").ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(settings))
                .ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock))));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        const string endpoint = "/api/model-selection/policy/consumers/";
        var before = await client.GetFromJsonAsync<ModelSelectionPolicy>("/api/model-selection/policy");
        using var unknown = await client.PutAsJsonAsync(endpoint + "one-shot", new { route = "token-economyy" });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using var ordered = await client.PutAsJsonAsync(endpoint + "one-shot",
            new { route = "token-economy", fallbacks = new[] { new { cli = "codex", model = "chosen-model" } } });
        Assert.Equal(HttpStatusCode.BadRequest, ordered.StatusCode);
        var route = new { route = "token-economy" };
        using var invalid = await client.PutAsJsonAsync(endpoint + "coding", route);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var ambiguous = await client.PutAsJsonAsync(endpoint + "one-shot",
            new { route = "token-economy", primary = new { cli = "claude", model = ModelIds.ClaudeSonnet5 } });
        Assert.Equal(HttpStatusCode.BadRequest, ambiguous.StatusCode);
        var after = await client.GetFromJsonAsync<ModelSelectionPolicy>("/api/model-selection/policy");
        Assert.Equal(before!.Revision, after!.Revision);
        using var pin = await client.PutAsJsonAsync(endpoint + "one-shot",
            new { primary = new { cli = "claude", model = ModelIds.ClaudeSonnet5, thinking = "high" } });
        pin.EnsureSuccessStatusCode();
        var pinned = await client.GetFromJsonAsync<JsonElement>("/api/model-selection/effective");
        var summary = Assert.Single(pinned.GetProperty("routes").EnumerateArray(),
            row => row.GetProperty("stepId").GetString() == PipelineCatalogue.SummaryAssessmentStepId);
        Assert.Equal(ModelIds.ClaudeSonnet5, summary.GetProperty("effective").GetProperty("model").GetString());
        Assert.Equal("high", summary.GetProperty("effective").GetProperty("thinkingLevel").GetString());
        using var saved = await client.PutAsJsonAsync(endpoint + "one-shot", route);
        saved.EnsureSuccessStatusCode();
        var policy = await saved.Content.ReadFromJsonAsync<ModelSelectionPolicy>();
        Assert.Equal("token-economy", policy!.Consumers["one-shot"].Route);
        using var preview = JsonDocument.Parse(await client.GetStringAsync("/api/model-selection/effective"));
        var rows = preview.RootElement.GetProperty("routes").EnumerateArray();
        var dial = TokenEconomy.EffortDial.Default;
        var pick = dial.Pick(dial.DefaultPosition, "summary", TokenEconomy.DialCli.Claude);
        foreach (var consumer in new[] { "one-shot", "one-shot:tags", "one-shot:auto-tag" })
        {
            var row = Assert.Single(rows, row => row.GetProperty("consumer").GetString() == consumer
                && (consumer != "one-shot" || row.GetProperty("stepId").ValueKind == JsonValueKind.Null));
            Assert.Equal(pick.Rung.ModelId, row.GetProperty("configured").GetProperty("model").GetString());
            var effective = row.GetProperty("effective");
            Assert.Equal(pick.Rung.ModelId, effective.GetProperty("model").GetString());
            Assert.Equal(pick.Rung.Effort.ToString().ToLowerInvariant(), effective.GetProperty("thinkingLevel").GetString());
        }
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    public void A_failed_policy_write_leaves_the_migration_retryable(int failingWrite, int committedReceipts)
    {
        Directory.CreateDirectory(_root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
        var projects = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var audit = new ControlPlaneAuditLog(_root);
        var ledger = new LoggingModelSelectionLedger(NullLogger<LoggingModelSelectionLedger>.Instance, config);
        var legacy = new ModelSelectionPolicy { Revision = 14 };
        legacy.Consumers.Remove(SelectionConsumers.TeamMember);
        legacy.Consumers["one-shot"] = new(new(CliTypes.Claude, ModelIds.ClaudeHaiku45));
        File.WriteAllText(Path.Combine(_root, "model-selection-policy.json"),
            JsonSerializer.Serialize(legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var store = new ModelSelectionPolicyStore(config, projects, ledger, new FailOnWrite(failingWrite), audit);
        Assert.Throws<IOException>(() => store.Get());
        Assert.Equal(committedReceipts, audit.HeadSequence);
        Assert.Equal(committedReceipts, new ModelSelectionLedger(config).Query(consumer: "one-shot").Events.Count);
        var retried = store.Get();
        Assert.Equal(15, retried.Revision);
        Assert.Equal("token-economy", retried.Consumers["one-shot"].Route);
        Assert.Equal(1, audit.HeadSequence);
        Assert.Single(new ModelSelectionLedger(config).Query(consumer: "one-shot").Events);
        Assert.Equal(15, new ModelSelectionPolicyStore(config, projects, ledger, audit: audit).Get().Revision);
    }

    [Fact]
    public void One_shot_migration_survives_reload_and_preserves_a_later_owner_pin()
    {
        Directory.CreateDirectory(_root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
        var projects = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var audit = new ControlPlaneAuditLog(_root);
        ModelSelectionPolicyStore Open() => new(config, projects,
            new LoggingModelSelectionLedger(NullLogger<LoggingModelSelectionLedger>.Instance, config), audit: audit);
        var legacy = new ModelSelectionPolicy { Revision = 8 };
        var old = new ConsumerPolicyRoute(CliTypes.Claude, ModelIds.ClaudeHaiku45, "low");
        legacy.Consumers["one-shot"] = new(old, CostGuardFactor: 3);
        File.WriteAllText(Path.Combine(_root, "model-selection-policy.json"),
            JsonSerializer.Serialize(legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        // The policy has committed when this first ledger append fails. The next reader must
        // finish the receipt without bumping the revision or duplicating the operator entry.
        var interrupted = new ModelSelectionPolicyStore(config, projects, new FailingSelectionLedger(), audit: audit);
        Assert.Throws<IOException>(() => interrupted.Get());
        var migrated = Open().Get();
        Assert.Equal(9, migrated.Revision);
        Assert.Null(migrated.Consumers["one-shot"].Primary);
        Assert.Equal("token-economy", migrated.Consumers["one-shot"].Route);
        Assert.Equal(3, migrated.Consumers["one-shot"].CostGuardFactor);
        Assert.Equal(9, Open().Get().Revision);
        var change = Assert.Single(audit.ReadNewest(entry => entry.Stream == ControlPlaneAuditStreams.Operator, 10));
        Assert.Equal("one-shot-policy-migrated", change.Operation);
        Assert.Equal(9, change.Details!.Value.GetProperty("Revision").GetInt64());
        var receipt = Assert.Single(new ModelSelectionLedger(config).Query(consumer: "one-shot").Events);
        Assert.Equal("policy-migrated", receipt.Kind);
        Assert.Equal(ModelIds.ClaudeHaiku45, receipt.From!.Model);
        Open().SetConsumer("one-shot", new(old));
        var pinned = Open().Get();
        Assert.Equal(old, pinned.Consumers["one-shot"].Primary);
        Assert.Equal(10, pinned.Revision);
    }

    [Fact]
    public void A_policy_with_the_earlier_consumer_key_is_read_and_rewritten_with_the_team_member_key()
    {
        Directory.CreateDirectory(_root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
        }).Build();
        var projects = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        ModelSelectionPolicyStore Open() => new(config, projects,
            new LoggingModelSelectionLedger(NullLogger<LoggingModelSelectionLedger>.Instance, config));
        var path = Path.Combine(_root, "model-selection-policy.json");
        Open().Get();
        var current = File.ReadAllText(path);
        Assert.Contains("\"team-member\"", current);
        File.WriteAllText(path, current
            .Replace("\"team-member\"", "\"persona\"", StringComparison.Ordinal)
            .Replace("\"Balanced\"", "\"Light\"", StringComparison.Ordinal));

        Assert.Equal("Light", Open().Get().Consumers[SelectionConsumers.TeamMember].Category);

        Open().SetConsumer(SelectionConsumers.TeamMember, new(Category: "Light"));
        var rewritten = File.ReadAllText(path);
        Assert.Contains("\"team-member\"", rewritten);
        Assert.DoesNotContain("\"persona\"", rewritten);
        Assert.Equal("Light", Open().Get().Consumers[SelectionConsumers.TeamMember].Category);
    }

    [Fact]
    public async Task Existing_installation_can_configure_teamMember_without_rewriting_an_explicit_project_route()
    {
        Directory.CreateDirectory(_root);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var settings = new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["Security:Profile"] = "local",
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var projects = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        projects.SetPipelineStep("demo", PipelineTypes.Task, "aspect-code-quality", new()
        {
            CliType = CliTypes.Claude, Model = ModelIds.ClaudeOpus5, ThinkingLevel = "high", PinMode = "hard",
        });
        var legacy = new ModelSelectionPolicy { Migration = new(1, 2, 3, true) };
        legacy.Consumers.Remove(SelectionConsumers.TeamMember);
        var oldOneShot = new ConsumerPolicyRoute(CliTypes.Claude, ModelIds.ClaudeHaiku55, "medium");
        legacy.Consumers["one-shot"] = new(oldOneShot);
        var path = Path.Combine(_root, "model-selection-policy.json");
        File.WriteAllText(path, JsonSerializer.Serialize(legacy, json));

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Test").ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(settings)));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        const string endpoint = "/api/model-selection/policy";
        var seeded = await client.GetFromJsonAsync<ModelSelectionPolicy>(endpoint);
        Assert.Equal("Balanced", seeded!.Consumers[SelectionConsumers.TeamMember].Category);
        Assert.Null(seeded.Consumers[SelectionConsumers.TeamMember].Primary);
        Assert.Equal(legacy.Migration, seeded.Migration);
        Assert.Equal(oldOneShot, seeded.Consumers["one-shot"].Primary);
        Assert.Contains("\"team-member\"", File.ReadAllText(path));
        Assert.DoesNotContain("\"persona\"", File.ReadAllText(path));

        using var invalid = await client.PutAsJsonAsync(endpoint + "/consumers/team-member", new { category = "balanced" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        const string configured = "Light";
        using var save = await client.PutAsJsonAsync(endpoint + "/consumers/team-member", new { category = configured });
        save.EnsureSuccessStatusCode();
        var reloaded = new ModelSelectionPolicyStore(config, projects,
            new LoggingModelSelectionLedger(NullLogger<LoggingModelSelectionLedger>.Instance, config)).Get();
        Assert.Equal(configured, reloaded.Consumers[SelectionConsumers.TeamMember].Category);
        using var routing = JsonDocument.Parse(await client.GetStringAsync("/api/model-selection"));
        Assert.Equal(Enum.GetNames<TokenEconomy.CapabilityTier>(),
            routing.RootElement.GetProperty("teamMemberCategories").EnumerateArray().Select(value => value.GetString()));
        var teamMember = Assert.Single(routing.RootElement.GetProperty("routes").EnumerateArray(),
            row => row.GetProperty("consumer").GetString() == SelectionConsumers.TeamMember);
        Assert.Equal(configured, teamMember.GetProperty("teamMemberRouting").GetProperty("category").GetString());
        Assert.Equal(JsonValueKind.Null, teamMember.GetProperty("effective").ValueKind);
        var step = PipelineTypeSettings.ForType(projects.Get("demo"), PipelineTypes.Task)!.PipelineSteps!["aspect-code-quality"];
        Assert.Equal(ModelIds.ClaudeOpus5, step.Model);
        Assert.Equal("high", step.ThinkingLevel);
        Assert.Equal("hard", step.PinMode);
    }

    [Theory]
    [InlineData("Balanced", true, 10, "gpt-6.2-sol")]
    [InlineData("Frontier", true, 10, "gpt-6.2-astra")]
    [InlineData("Frontier", false, 10, "claude-opus-5-5")]
    [InlineData("Frontier", true, 100, "claude-opus-5-5")]
    public void TeamMember_selection_uses_release_then_price_and_skips_unavailable_candidates(
        string category, bool astraAccepted, int codexUsed, string expected)
    {
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
        var pricing = TokenTestServices.Pricing();
        var service = new ModelSelectionService(
            new QuotaService(NullLogger<QuotaService>.Instance, [], config,
                new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance)),
            new CliQuotaCapsService(NullLogger<CliQuotaCapsService>.Instance, config),
            new CliQuotaFallbackService(config, NullLogger<CliQuotaFallbackService>.Instance, new ModelEquivalenceCatalog(pricing)),
            new CliQuotaWaitPolicyService(NullLogger<CliQuotaWaitPolicyService>.Instance, config),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config),
            timeProvider: new MutableClock(now), pricing: pricing);
        var decision = service.Select(new(new SelectionRequest { Consumer = SelectionConsumers.TeamMember },
            "test-team-member", Preview: true, TeamMemberCategory: category,
            HostAccepts: (_, model) => model is "gpt-6.2-sol" or "claude-opus-5-5"
                || astraAccepted && model == "gpt-6.2-astra",
            SnapshotOverride: cli => new QuotaSnapshot { CliType = cli!, FetchedAt = now,
                Windows = [new() { Label = "Weekly", UsedPct = cli == CliTypes.Codex ? codexUsed : 10,
                    ResetAt = now.AddDays(1) }] }));

        Assert.True(decision.Result.ShouldLaunch, decision.Result.Reason);
        Assert.Equal(expected, decision.Result.Route.Model);
        Assert.Equal("medium", decision.Result.Route.ThinkingLevel);
        Assert.Equal(category, decision.TeamMemberRouting!.Category);
        Assert.NotNull(decision.TeamMemberRouting.ReleaseDate);
        Assert.True(decision.TeamMemberRouting.PricePerMillion > 0);
    }

    [Fact]
    public async Task Pace_write_validates_audits_and_changes_the_next_claim_plan()
    {
        const string path = "/api/model-selection/policy/pace";
        var clock = new MutableClock(new DateTime(2030, 11, 4, 12, 0, 0, DateTimeKind.Utc));
        var now = clock.GetUtcNow().UtcDateTime;
        var serviceCredential = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var settings = new Dictionary<string, string?> { ["TaskRepository"] = _root,
            ["TaskServer:QuotaAdmissionBearerToken"] = serviceCredential,
            ["Security:Profile"] = "networked", ["AllowedHosts"] = "studio.test", ["PublicDemo:Enabled"] = "false" };
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        Directory.CreateDirectory(_root);
        var account = new SelectionAccountBinding("codex", ProviderAccountDigest.Create("codex", "pace-fixture"), "pace-account");
        new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance).Write([
            new QuotaSnapshot { CliType = "codex", SubscriptionKey = account.SubscriptionKey, FetchedAt = now,
                Windows = [new() { Label = "Weekly", UsedPct = 65, ResetAt = now.AddDays(3) }] },
        ]);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Test").ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(settings))
                .ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock))));
        var options = new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false };
        using var client = factory.CreateClient(options);
        using var runner = factory.CreateClient(options);
        using var authority = factory.CreateClient(options);
        authority.DefaultRequestHeaders.Authorization = new("Bearer", ModelRouteAuthorityCredential.Derive(serviceCredential));
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        security.Bootstrap(new BootstrapRequest("owner", "correct horse battery staple!", null));
        var login = security.Login("owner", "correct horse battery staple!", "pace|test");
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={login.SessionToken}");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", login.CsrfToken);
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        runner.DefaultRequestHeaders.Authorization = new("Bearer", security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("pace-host", [RunnerScopes.Events], null, null)).Code).Secret);

        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        var claim = new ModelRouteAdmissionRequest(new SelectionRequest { Consumer = SelectionConsumers.Coding,
            Pins = new("codex", "gpt-6.2-sol", "high"), IsExplicitPin = true,
            AccountBindings = [account] }, [new("codex", "gpt-6.2-sol", "high")], []);
        async Task<SelectionResult> Plan()
        {
            using var response = await authority.PostAsJsonAsync(ModelRouteAuthorityPaths.Plan, claim);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<SelectionResult>(json))!;
        }

        var original = claim;
        claim = claim with { HostProbes = new(true, ["codex"], []) };
        var checking = await Plan();
        Assert.Equal(SelectionOutcome.Wait, checking.Outcome);
        Assert.Equal(SelectionRules.HostCapability, checking.Rule);
        Assert.Contains("checking its sign-ins", checking.Reason);
        claim = original;
        Assert.Equal(SelectionOutcome.Wait, (await Plan()).Outcome);
        foreach (var (target, mode, time) in new[] { ("other/Weekly", "steady", ""), ("codex/typo", "steady", ""),
                     ("codex/Weekly", "unknown", ""), ("codex/Weekly", "useBy", "tomorrow"), ("codex/Weekly", "useBy", "2030-11-05") })
        {
            var invalid = await client.PutAsJsonAsync($"{path}/{target}", new { mode, useBy = time.Length == 0 ? null : time });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var denied = await runner.PutAsJsonAsync(path + "/codex/Weekly", new { mode = "unpaced" });
        Assert.Contains(denied.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        var set = await client.PutAsJsonAsync(path + "/codex/weekly", new { mode = "useBy", useBy = now.AddHours(12) });
        set.EnsureSuccessStatusCode();
        var rows = await client.GetFromJsonAsync<QuotaPaceEndpoints.WindowStatus[]>(path);
        var row = Assert.Single(rows!, r => r.CliType == "codex" && r.WindowLabel.Equals("Weekly", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(now.AddHours(12), row.Pace.UseBy?.UtcDateTime);
        var selected = await Plan();
        Assert.Equal(SelectionOutcome.Primary, selected.Outcome);
        Assert.Equal(account, selected.AccountQuota?.Binding);
        var receipt = factory.Services.GetRequiredService<ModelSelectionLedger>().Query(eventId: selected.LedgerId).Events.First();
        Assert.Equal(selected.AccountQuota, receipt.AccountQuota);
        Assert.Equal("useBy", receipt.Quota?.WindowPaces?["Weekly"].Mode);
        var audit = Assert.Single(factory.Services.GetRequiredService<ControlPlaneAuditLog>()
            .ReadNewest(e => e.Stream == ControlPlaneAuditStreams.Operator && e.Operation == "quota-pace-set", 10));
        var recorded = audit.Details!.Value.Deserialize<WindowPaceSetting>();
        Assert.True(recorded!.Matches("codex", "Weekly"));
        Assert.Equal(row.Pace, recorded.Pace);
        (await client.PutAsJsonAsync(path + "/codex/Weekly", new { mode = "steady" })).EnsureSuccessStatusCode();
        Assert.Equal(SelectionOutcome.Wait, (await Plan()).Outcome);
    }

    [Fact]
    public async Task Distribution_mode_read_names_the_mode_and_whether_the_session_may_switch_it()
    {
        // AGT-5248: the Distribution view shows the switch to a settings writer and the mode read-only to others.
        const string path = CliEndpoints.QuotaDistributionModePath;
        var settings = new Dictionary<string, string?> { ["TaskRepository"] = _root,
            ["Security:Profile"] = "networked", ["AllowedHosts"] = "studio.test", ["PublicDemo:Enabled"] = "false" };
        Directory.CreateDirectory(_root);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Test").ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(settings)));
        var options = new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false };
        using var owner = factory.CreateClient(options);
        using var viewer = factory.CreateClient(options);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var bootstrap = security.Bootstrap(new BootstrapRequest("owner", "correct horse battery staple!", null));
        var login = security.Login("owner", "correct horse battery staple!", "distribution|test");
        owner.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={login.SessionToken}");
        owner.DefaultRequestHeaders.Add("X-CSRF-Token", login.CsrfToken);
        owner.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        viewer.DefaultRequestHeaders.Authorization = new("Bearer", security.CreateApiToken(new CreateApiTokenRequest("viewer",
            StudioRoles.Viewer, ["*"]), bootstrap.User.Id).Secret);

        var initial = await owner.GetFromJsonAsync<QuotaDistributionModeResponse>(path);
        Assert.Equal(new QuotaDistributionModeResponse("off", true), initial);
        (await owner.PutAsJsonAsync(path, new { mode = "shadow" })).EnsureSuccessStatusCode();
        Assert.Equal(new QuotaDistributionModeResponse("shadow", true), await owner.GetFromJsonAsync<QuotaDistributionModeResponse>(path));

        Assert.Equal(new QuotaDistributionModeResponse("shadow", false), await viewer.GetFromJsonAsync<QuotaDistributionModeResponse>(path));
        using var denied = await viewer.PutAsJsonAsync(path, new { mode = "rules" });
        Assert.Contains(denied.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
    }

    [Fact]
    public async Task Installation_drill_uses_fake_quotas_and_leaves_no_selection_receipts()
    {
        Directory.CreateDirectory(_root);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Test").ConfigureAppConfiguration((_, settings) =>
                settings.AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root })));
        var policy = factory.Services.GetRequiredService<ModelSelectionPolicyStore>();
        Assert.Equal(10, policy.Get().ShortStepReservePoints);
        var ledger = factory.Services.GetRequiredService<ModelSelectionLedger>();
        var before = ledger.Query().Events.Count;
        using var client = factory.CreateClient();
        var report = await client.GetFromJsonAsync<RoutingDrillReport>("/api/model-selection/drill",
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
        Assert.True(report!.DryRun);
        Assert.True(report.Passed, string.Join("\n", report.Cases.Where(item => !item.Passed).Select(item => item.Selection.Reason)));
        Assert.NotEmpty(report.MissingEquivalence);
        if (Environment.GetEnvironmentVariable("JOB_RESULTS_DIR") is { Length: > 0 } results)
            File.WriteAllText(Path.Combine(results, "routing-drill--test-installation.json"),
                JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        Assert.Equal(before, ledger.Query().Events.Count);
    }

    [Theory]
    [InlineData("quota-fallback", 98, false, "switched", "quota-cap")]
    [InlineData("quota-wait", 98, true, "waiting", "pin")]
    [InlineData("host-rejection", 20, false, "refused", "host-capability")]
    public async Task SelectionServiceDecisionsAppearInEventsApi(
        string scenario, double used, bool hardPin, string kind, string rule)
    {
        var root = Path.Combine(_root, scenario);
        Directory.CreateDirectory(root);
        var clock = new MutableClock(new DateTime(2030, 11, 4, 12, 0, 0, DateTimeKind.Utc));
        var now = clock.GetUtcNow().UtcDateTime;
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = root }).Build();
        new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance).Write([
            new QuotaSnapshot { CliType = "claude", FetchedAt = now,
                Windows = [new QuotaWindow { Label = "Weekly", UsedPct = used,
                    ResetAt = now.AddDays(3) }] },
            new QuotaSnapshot { CliType = "codex", FetchedAt = now,
                Windows = [new QuotaWindow { Label = "Weekly", UsedPct = 10,
                    ResetAt = now.AddDays(3) }] },
        ]);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Test").ConfigureAppConfiguration((_, settings) =>
                settings.AddInMemoryCollection(new Dictionary<string, string?>
                    { ["TaskRepository"] = root, ["PublicDemo:Enabled"] = "false" }))
                .ConfigureTestServices(services => services.Replace(
                    ServiceDescriptor.Singleton<TimeProvider>(clock))));
        factory.Services.GetRequiredService<CliQuotaFallbackService>().Set(new CliModelRouteProfile
        {
            CliType = "claude", PrimaryModel = "claude-sonnet-5", FallbackCliType = "codex",
            FallbackModel = "gpt-6.2-sol", FallbackThinkingLevel = "high",
        });
        var request = new SelectionRequest
        {
            Consumer = SelectionConsumers.Coding, Project = "demo", TaskKey = "DEMO-1",
            IsExplicitPin = true,
            Pins = new SelectionPins("claude", "claude-sonnet-5", "high",
                hardPin ? SelectionPinMode.Hard : SelectionPinMode.Preference),
            Host = new SelectionHost("host-a"),
        };
        var decision = factory.Services.GetRequiredService<ModelSelectionService>().Select(
            new ModelSelectionCall(request, "remote-coding-claim",
                HostAccepts: scenario == "host-rejection" ? (_, _) => false : null));
        Assert.NotNull(decision.Result.LedgerId);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var events = await client.GetFromJsonAsync<JsonElement>(
            $"/api/model-selection/events?provider=claude&project=demo&consumer=coding&rule={rule}&from=claude-sonnet-5");
        var entry = Assert.Single(events.GetProperty("events").EnumerateArray());
        Assert.Equal(decision.Result.LedgerId, entry.GetProperty("id").GetString());
        Assert.Equal(kind, entry.GetProperty("kind").GetString());
        Assert.Equal("claude", entry.GetProperty("from").GetProperty("cliType").GetString());
        Assert.Equal("high", entry.GetProperty("from").GetProperty("thinkingLevel").GetString());
        if (kind == "switched")
        {
            Assert.Equal("codex", entry.GetProperty("to").GetProperty("cliType").GetString());
            Assert.Equal("gpt-6.2-sol", entry.GetProperty("to").GetProperty("model").GetString());
            Assert.Equal("medium", entry.GetProperty("to").GetProperty("thinkingLevel").GetString());
        }
        Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("reason").GetString()));
    }

    [Fact]
    public void Local_starts_wait_for_their_own_probe_and_quota_retries_keep_the_first_switch_time()
    {
        Directory.CreateDirectory(_root);
        var now = new DateTime(2030, 11, 4, 12, 0, 0, DateTimeKind.Utc);
        var clock = new MutableClock(now);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Test").ConfigureAppConfiguration((_, settings) =>
                settings.AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root }))
                .ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock))));
        var services = factory.Services;
        var runner = services.GetRequiredService<RunnerIdentity>();
        var registry = services.GetRequiredService<Review.V1ReviewExecutorRegistry>();
        registry.Register(runner.RunnerId, new RegisterRunnerRequest("local", "host", "instance", "test",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
        var provider = CapabilityProtocol.ProviderAuthentication("codex");
        var model = CapabilityProtocol.ModelAcceptance("codex", ModelIds.Gpt62Sol);
        void Report(long generation, string signal)
        {
            registry.AdvertiseCapabilities(runner.RunnerId, new CapabilityAdvertisementRequest(
                runner.RunnerId, "instance", CapabilityProtocol.CurrentSchemaVersion, clock.GetUtcNow().UtcDateTime,
                900, generation, [
                    new(CapabilityProtocol.CliExecution("codex"), "cli"),
                    new(provider, "provider-auth", Signal: signal),
                    new(model, "model-acceptance"),
                    new(CapabilityProtocol.CliExecution("claude"), "cli"),
                    new(CapabilityProtocol.ProviderAuthentication("claude"), "provider-auth"),
                    new(CapabilityProtocol.ModelAcceptance("claude", ModelIds.ClaudeSonnet5), "model-acceptance"),
                ]));
        }
        var request = new SelectionRequest { Consumer = SelectionConsumers.Coding, Project = "test", TaskKey = "TEST-1",
            IsExplicitPin = true, Pins = new SelectionPins(CliTypes.Codex, ModelIds.Gpt62Sol, "medium") };
        var service = services.GetRequiredService<IModelSelectionService>();
        var ledger = services.GetRequiredService<IModelSelectionLedger>();
        ModelSelectionDecision Start(double used) => service.Select(new ModelSelectionCall(request,
            CodingSelectionCalls.ExecutionPath, SnapshotOverride: cli => new QuotaSnapshot
            {
                CliType = cli!, FetchedAt = clock.GetUtcNow().UtcDateTime,
                Windows = [new QuotaWindow { Label = "Weekly", UsedPct = cli == CliTypes.Codex ? used : 10,
                    ResetAt = now.AddDays(3) }],
            }));

        Report(1, "indeterminate");
        Assert.Equal(SelectionOutcome.Wait, Start(26).Result.Outcome);
        Report(2, "ok");
        Assert.Equal(SelectionOutcome.Primary, Start(26).Result.Outcome);
        Report(3, "credential_invalid");
        var refused = Start(26).Result;
        Assert.Equal(SelectionOutcome.Fallback, refused.Outcome);
        Assert.Equal(SelectionRules.HostCapability, refused.Rule);
        Assert.Null(ledger.GetActive(request));
        Report(4, "ok");
        Assert.Equal(SelectionOutcome.Primary, Start(26).Result.Outcome);
        var switched = Start(98);
        Assert.Equal(SelectionRules.QuotaCap, switched.Result.Rule);
        Assert.Equal(SelectionOutcome.Fallback, switched.Result.Outcome);
        for (var i = 0; i < 2; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(10));
            Report(5 + i, "ok");
            var held = Start(26);
            Assert.Equal(SelectionOutcome.Fallback, held.Result.Outcome);
            Assert.Equal(now, ledger.GetActive(request)?.At);
        }
        clock.Advance(TimeSpan.FromMinutes(10));
        Report(7, "ok");
        Assert.Equal(SelectionOutcome.Primary, Start(26).Result.Outcome);
        Assert.Null(ledger.GetActive(request));
    }

    [Fact]
    public void LedgerWriteFailureDoesNotChangeQuotaFallbackDecision()
    {
        Directory.CreateDirectory(_root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
        var now = new DateTime(2030, 11, 4, 12, 0, 0, DateTimeKind.Utc);
        var clock = new MutableClock(now);
        var cache = new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance);
        cache.Write([
            new QuotaSnapshot { CliType = CliTypes.Claude, FetchedAt = now,
                Windows = [new QuotaWindow { Label = "Weekly", UsedPct = 98, ResetAt = now.AddDays(3) }] },
            new QuotaSnapshot { CliType = CliTypes.Codex, FetchedAt = now,
                Windows = [new QuotaWindow { Label = "Weekly", UsedPct = 10, ResetAt = now.AddDays(3) }] },
        ]);
        var quota = new QuotaService(NullLogger<QuotaService>.Instance, [], config, cache);
        var caps = new CliQuotaCapsService(NullLogger<CliQuotaCapsService>.Instance, config);
        var fallback = new CliQuotaFallbackService(config, NullLogger<CliQuotaFallbackService>.Instance, new ModelEquivalenceCatalog(TokenTestServices.Pricing()));
        fallback.Set(new CliModelRouteProfile
        {
            CliType = CliTypes.Claude, PrimaryModel = ModelIds.ClaudeSonnet5,
            FallbackCliType = CliTypes.Codex, FallbackModel = ModelIds.Gpt62Sol,
            FallbackThinkingLevel = "high",
        });
        var wait = new CliQuotaWaitPolicyService(NullLogger<CliQuotaWaitPolicyService>.Instance, config);
        var projects = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var service = new ModelSelectionService(quota, caps, fallback, wait, projects,
            timeProvider: clock, ledger: new FailingSelectionLedger());

        var decision = service.Select(new ModelSelectionCall(new SelectionRequest
        {
            Consumer = SelectionConsumers.Coding,
            Pins = new SelectionPins(CliTypes.Claude, ModelIds.ClaudeSonnet5, "high"),
        }, "remote-coding-claim"));

        Assert.Equal(QuotaAdmissionOutcome.LaunchFallback, decision.Admission.Outcome);
        Assert.Equal(CliTypes.Codex, decision.Admission.CliType);
        Assert.Equal(ModelIds.Gpt62Sol, decision.Admission.Model);
        Assert.Null(decision.Result.LedgerId);
    }

    [Fact]
    public async Task CostGuardWaitUsesTheSameDurableEventsRoute()
    {
        Directory.CreateDirectory(_root);
        var clock = new MutableClock(new DateTime(2030, 11, 4, 12, 0, 0, DateTimeKind.Utc));
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Test").ConfigureAppConfiguration((_, settings) =>
                settings.AddInMemoryCollection(new Dictionary<string, string?>
                    { ["TaskRepository"] = _root, ["PublicDemo:Enabled"] = "false" }))
                .ConfigureTestServices(services => services.Replace(
                    ServiceDescriptor.Singleton<TimeProvider>(clock))));
        var request = new SelectionRequest
        {
            Consumer = SelectionConsumers.Coding, Project = "demo", TaskKey = "DEMO-2",
            Pins = new SelectionPins("claude", "claude-opus-5", "high"),
        };
        var route = new SelectionRoute("claude", "claude-opus-5", "high");
        var decision = new SelectionResult
        {
            Outcome = SelectionOutcome.Wait, Route = route, Primary = route,
            Rule = SelectionRules.CostGuard, Reason = "waiting: fallback price exceeds the cost guard",
        };
        var entry = SelectionLedgerEntry.For(request, decision, "remote-coding-claim",
            ModelSelectionEventId.New(), clock.GetUtcNow().UtcDateTime)!;
        factory.Services.GetRequiredService<IModelSelectionLedger>().Record(entry);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var events = await client.GetFromJsonAsync<JsonElement>(
            "/api/model-selection/events?project=demo&rule=cost-guard&from=claude-opus-5");
        var saved = Assert.Single(events.GetProperty("events").EnumerateArray());
        Assert.Equal(entry.Id, saved.GetProperty("id").GetString());
        Assert.Equal("waiting", saved.GetProperty("kind").GetString());
        Assert.Equal("high", saved.GetProperty("from").GetProperty("thinkingLevel").GetString());
    }

    [Fact]
    public async Task SelectionEventsRouteFiltersNewestFirst()
    {
        Directory.CreateDirectory(_root);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Test")
                .ConfigureAppConfiguration((_, settings) => settings.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["TaskRepository"] = _root, ["PublicDemo:Enabled"] = "false" })));
        var ledger = factory.Services.GetRequiredService<ModelSelectionLedger>();
        var first = new ModelSelectionEvent
        {
            Id = ModelSelectionLedger.NewId(), Kind = "switched", Consumer = "remote-claim",
            Project = "demo", Rule = "quota-cap", Reason = "Weekly cap",
            From = new("claude", "opus-5", "high"), To = new("codex", "gpt-6-sol", "high"),
        };
        Assert.True(ledger.Append(first));
        Assert.True(ledger.Append(first with { Id = ModelSelectionLedger.NewId(), At = first.At.AddSeconds(1), Consumer = "one-shot" }));
        Assert.True(ledger.Append(first with { Id = ModelSelectionLedger.NewId(), At = first.At.AddSeconds(2), TaskKey = "DEMO-2" }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var filtered = await client.GetFromJsonAsync<JsonElement>(
            "/api/model-selection/events?provider=codex&project=demo&consumer=remote-claim&rule=quota-cap&from=opus-5&to=gpt-6-sol");
        Assert.Equal(2, filtered.GetProperty("events").GetArrayLength());
        Assert.Equal(first.Id, filtered.GetProperty("events")[1].GetProperty("id").GetString());
        var linked = await client.GetFromJsonAsync<JsonElement>(
            $"/api/model-selection/events?taskKey=DEMO-2&eventId={ledger.Query(taskKey: "DEMO-2").Events[0].Id}");
        Assert.Equal("DEMO-2", Assert.Single(linked.GetProperty("events").EnumerateArray())
            .GetProperty("taskKey").GetString());
        var outsidePeriod = await client.GetFromJsonAsync<JsonElement>(
            $"/api/model-selection/events?since={Uri.EscapeDataString(first.At.AddDays(1).ToString("O"))}");
        Assert.Empty(outsidePeriod.GetProperty("events").EnumerateArray());
        var all = await client.GetFromJsonAsync<JsonElement>("/api/model-selection/events");
        Assert.Equal("DEMO-2", all.GetProperty("events")[0].GetProperty("taskKey").GetString());
    }

    [Fact]
    public async Task SelectionIngestionRejectsOperatorPrincipal()
    {
        Directory.CreateDirectory(_root);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, settings) => settings.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _root, ["Security:Profile"] = "networked",
                    ["AllowedHosts"] = "studio.test", ["Watcher:Enabled"] = "false",
                }));
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        security.Bootstrap(new BootstrapRequest("owner", "correct horse battery staple!", null));
        var login = security.Login("owner", "correct horse battery staple!", "selection|test");
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={login.SessionToken}");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", login.CsrfToken);
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        using var response = await client.PostAsJsonAsync("/api/model-selection/events", new ModelSelectionEvent
            { Kind = "waiting", Consumer = "test", Rule = "quota-cap", Reason = "test" });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        var runner = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("selection-host", [RunnerScopes.Events], null, null)).Code);
        using var hostClient = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        hostClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", runner.Secret);
        var entry = new ModelSelectionEvent
            { Kind = "waiting", Consumer = "remote-claim", Rule = "quota-cap", Reason = "test" };
        using var accepted = await hostClient.PostAsJsonAsync("/api/model-selection/events", entry);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.True((await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("added").GetBoolean());
        using var replay = await hostClient.PostAsJsonAsync("/api/model-selection/events", entry);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.False((await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("added").GetBoolean());
    }

    [Fact]
    public async Task One_put_moves_12_projects_and_3_pipeline_types_then_expiry_restores_all_review_routes()
    {
        Directory.CreateDirectory(_root);
        var clock = new MutableClock(new DateTime(2030, 11, 4, 12, 0, 0, DateTimeKind.Utc));
        var reset = clock.GetUtcNow().UtcDateTime.AddHours(1);
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
        new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance).Write([
            new QuotaSnapshot
            {
                CliType = CliTypes.Claude, FetchedAt = clock.GetUtcNow().UtcDateTime,
                Windows = [new QuotaWindow { Label = "Weekly", UsedPct = 20, ResetAt = reset }],
            },
        ]);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Test")
                .ConfigureAppConfiguration((_, settings) => settings.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _root,
                        ["PublicDemo:Enabled"] = "false",
                        [ReviewAspectModelPolicy.CliSetting] = CliTypes.Claude,
                        [ReviewAspectModelPolicy.ModelSetting] = ModelIds.ClaudeSonnet5,
                    }))
                .ConfigureTestServices(services => services.Replace(
                    ServiceDescriptor.Singleton<TimeProvider>(clock))));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var projectSettings = factory.Services.GetRequiredService<ProjectSettingsService>();
        var selection = factory.Services.GetRequiredService<ModelSelectionEffectiveService>();
        var projects = Enumerable.Range(1, 12).Select(index => $"review-{index}").ToArray();
        var types = new[] { PipelineTypes.Task, PipelineTypes.Bug, PipelineTypes.Feature };
        foreach (var project in projects)
        foreach (var type in types)
        {
            var setting = new PipelineStepSetting
            {
                CliType = CliTypes.Claude, Model = ModelIds.ClaudeSonnet5, ThinkingLevel = "high",
            };
            projectSettings.SetPipelineStep(project, type, "aspect-code-quality", setting);
            projectSettings.SetPipelineStep(project, type, PipelineCatalogue.CodeReviewGradeStepId, setting);
            projectSettings.SetPipelineStep(project, type, "post-deep-review", setting);
        }

        static EffectiveModelSelection[] ReviewRoutes(IReadOnlyList<EffectiveModelSelection> rows) =>
            rows.Where(row => row.StepId is "aspect-code-quality" or "post-code-review-grade" or "post-deep-review")
                .ToArray();
        foreach (var project in projects)
        foreach (var type in types)
            Assert.All(ReviewRoutes(selection.Get(project, type)), row => Assert.Equal(CliTypes.Claude, row.Effective?.CliType));

        var put = await client.PutAsJsonAsync("/api/cli/quota/fallback-preference",
            new { cliType = CliTypes.Claude, preferFallback = true });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        foreach (var project in projects)
        foreach (var type in types)
        {
            var rows = ReviewRoutes(selection.Get(project, type));
            Assert.Equal(3, rows.Length);
            Assert.All(rows, row =>
            {
                Assert.Equal(CliTypes.Claude, row.Configured.CliType);
                Assert.Equal(CliTypes.Codex, row.Effective?.CliType);
                Assert.Equal("operator-switch", row.Rule);
            });
        }
        using var response = JsonDocument.Parse(await client.GetStringAsync(
            "/api/model-selection/effective?project=review-1&pipelineType=task"));
        Assert.Contains(response.RootElement.GetProperty("routes").EnumerateArray(), row =>
            row.GetProperty("stepId").GetString() == "post-deep-review"
            && row.GetProperty("effective").GetProperty("cliType").GetString() == CliTypes.Codex);

        clock.Advance(TimeSpan.FromHours(2));
        foreach (var project in projects)
        foreach (var type in types)
            Assert.All(ReviewRoutes(selection.Get(project, type)), row => Assert.Equal(CliTypes.Claude, row.Effective?.CliType));
    }

    [Fact]
    public void Clean_project_preview_matches_the_frozen_review_step_and_admission()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "prompt.md"), "Review the delivered change.");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Test").ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root })));
        var services = factory.Services;
        var preview = services.GetRequiredService<ModelSelectionEffectiveService>().Get("clean-project", PipelineTypes.Task);
        var task = new TaskInfo { Id = "AGT-1", ProjectName = "clean-project", FolderPath = _root };
        var plan = services.GetRequiredService<RemoteReviewPlanBuilder>().Build(
            task, null, new ProjectSettings(), "develop", "0123456789abcdef", ["backend/Program.cs"]);
        var command = Assert.Single(plan.Commands, item => item.StepId == "aspect-code-quality");
        var row = Assert.Single(preview, item => item.StepId == command.StepId);
        var quota = services.GetRequiredService<QuotaAdmissionService>();
        var admitted = quota.Plan(new QuotaAdmissionRequest(
            command.CliType, command.Model, command.ThinkingLevel, task.ProjectName, 0,
            "remote-review-claim", SameClassOnly: true, StepId: command.StepId));
        Assert.True(admitted.ShouldLaunch, admitted.Reason);
        Assert.Null(command.FindingVerifier);
        Assert.Equal(new EffectiveModelRoute("codex", CodexCliRelease.Gpt62Sol, "medium"), row.Effective);
        Assert.Equal(row.Effective, new EffectiveModelRoute(admitted.CliType, admitted.Model, admitted.ThinkingLevel));
        Assert.Equal(row.Effective, new EffectiveModelRoute(command.CliType!, command.Model, command.ThinkingLevel));
        var grade = Assert.Single(preview, item => item.StepId == PipelineCatalogue.CodeReviewGradeStepId);
        Assert.Equal(new EffectiveModelRoute("codex", CodexCliRelease.Gpt62Sol, "medium"), grade.Effective);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class MutableClock(DateTime now) : TimeProvider
    {
        private DateTime _now = now;
        public override DateTimeOffset GetUtcNow() => new(_now);
        public void Advance(TimeSpan duration) => _now = _now.Add(duration);
    }

    private sealed class FailOnWrite(int failure) : IAtomicJsonFileWriter
    {
        private int _writes;

        public void Write(string path, string content)
        {
            if (++_writes == failure) throw new IOException("policy write interrupted");
            new AtomicJsonFileWriter().Write(path, content);
        }
    }

    private sealed class FailingSelectionLedger : IModelSelectionLedger
    {
        public void Record(SelectionLedgerEntry entry) => throw new IOException("ledger unavailable");
    }
}
