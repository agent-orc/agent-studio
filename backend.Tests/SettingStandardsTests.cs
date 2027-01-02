using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Runner;
using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class SettingStandardsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("setting-standards-").FullName;
    private string Store => Path.Combine(_root, "project-settings.json");
    private IConfiguration Config => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["TaskRepository"] = _root }).Build();

    private ProjectSettingsService Open(IAtomicJsonFileWriter? writer = null) =>
        new(NullLogger<ProjectSettingsService>.Instance, Config, writer);

    private static SettingsMutation Patch(object values, string? project = null) =>
        new(project, JsonSerializer.SerializeToElement(values).EnumerateObject().ToDictionary(p => p.Name, p => p.Value));

    private static SettingPlan Apply(ProjectSettingsService settings, SettingsMutation mutation, bool preview = false)
        => settings.Process(mutation, preview ? null : settings.Version, "tester", ["alpha", "beta", "gamma"],
            (_, _) => { }, (_, _, _) => { }, _ => { }, _ => { })!;

    [Fact]
    public void Migration_preserves_the_whole_catalogue_and_workspace_pins_and_keeps_a_copy()
    {
        var registry = new ProjectRegistry(Config, NullLogger<ProjectRegistry>.Instance);
        var workspaces = new WorkspaceSettingsService(NullLogger<WorkspaceSettingsService>.Instance, Config);
        var projects = new Dictionary<string, ProjectSettings>
        {
            ["alpha"] = new() { AutonomyLevel = 2, MaxParallelism = 3, BriefCheck = new(false, Model: "custom") },
            ["beta"] = new() { CodingEmergencyLimitSeconds = 86400, Testing = new() { Strategy = TestingStrategies.Strict } },
            ["gamma"] = new(),
        };
        foreach (var name in projects.Keys)
            registry.EnsureProjectForStorage(Path.Combine(_root, "projects", name, "tasks"), name, DefaultWorkspace.Id);
        workspaces.SetAutonomyLevel(DefaultWorkspace.Id, 4);
        workspaces.SetCodingEmergencyLimit(DefaultWorkspace.Id, 120);
        var original = JsonSerializer.Serialize(projects);
        File.WriteAllText(Store, original);
        var directory = Directory.CreateDirectory(Path.Combine(_root, "deployments", "projects", "beta"));
        File.WriteAllText(Path.Combine(directory.FullName, "deploy-settings.json"),
            """{"deployClass":"K1","holdAutomatic":true,"quickChanges":"beta","changes":[]}""");
        ProjectSettingsService Start() => new(NullLogger<ProjectSettingsService>.Instance, Config,
            projects: registry, workspaces: workspaces);
        var migrated = Start();
        var store = new DeployStore(Config, migrated);
        foreach (var (name, project) in projects)
        {
            var previous = ProjectExecutionPolicy.Migrate(project with
            {
                AutonomyLevel = project.AutonomyLevel ?? 4,
                CodingEmergencyLimitSeconds = project.CodingEmergencyLimitSeconds ?? 120,
            });
            var priorDeploy = name == "beta" ? new DeploySettingsResponse("K1", true, "beta", "owner")
                : new DeploySettingsResponse("K2", false, "off", "owner");
            var deployed = JsonSerializer.SerializeToElement(priorDeploy, SettingCatalogue.Web);
            foreach (var definition in SettingCatalogue.All)
            {
                var oldValue = definition.IsDeploy ? deployed.GetProperty(definition.Id) : definition.Read!(previous);
                var actual = definition.IsDeploy
                    ? JsonSerializer.SerializeToElement(store.ReadSettings(name), SettingCatalogue.Web).GetProperty(definition.Id)
                    : definition.Read!(migrated.Get(name));
                Assert.True(SettingCatalogue.Equal(oldValue, actual), $"{name} {definition.Id}, {oldValue} to {actual}");
            }
            Assert.Equal(JsonSerializer.Serialize(migrated.Get(name)), JsonSerializer.Serialize(migrated.GetAll()[name]));
        }
        Assert.Equal(original, File.ReadAllText(Store + ".before-standards"));
        Assert.Equal("project", migrated.Effective("alpha").Settings.Single(s => s.Id == "autonomyLevel").Source);
        Assert.Equal("workspace", migrated.Effective("gamma").Settings.Single(s => s.Id == "autonomyLevel").Source);
        Assert.Equal("custom", migrated.Get("alpha").BriefCheck?.Model);
        Assert.Equal(86400, migrated.Get("beta").CodingEmergencyLimitSeconds);
        var version = migrated.Version;
        var reloaded = Start();
        Assert.Equal(version, reloaded.Version);
        Assert.Equal(2, reloaded.Get("alpha").AutonomyLevel);
        Assert.Equal(4, reloaded.Get("beta").AutonomyLevel);
        Assert.Equal("K1", new DeployStore(Config, reloaded).ReadSettings("beta").DeployClass);
        Assert.Empty(reloaded.Changes().Settings);
    }

    [Fact]
    public void Broken_deploy_import_keeps_readable_projects_and_blocks_publication_until_restart()
    {
        const string legacy = """{"alpha":{"MaxParallelism":9}}""";
        File.WriteAllText(Store, legacy);
        RestoreDeploy("alpha", "{");
        RestoreDeploy("beta", """{"deployClass":"K1","changes":[]}""");
        var settings = Open();
        Assert.Equal(9, settings.Get("alpha").MaxParallelism);
        Assert.Equal("K1", new DeployStore(Config, settings).ReadSettings("beta").DeployClass);
        Assert.Throws<ProjectPersistenceException>(() => settings.SetMaxParallelism("alpha", 1));
        Assert.Equal(legacy, File.ReadAllText(Store));
        RestoreDeploy("alpha", """{"deployClass":"K3","changes":[]}""");
        var restarted = Open();
        Assert.Equal(9, restarted.Get("alpha").MaxParallelism);
        Assert.Equal("K3", new DeployStore(Config, restarted).ReadSettings("alpha").DeployClass);
    }

    [Fact]
    public void Unreadable_deploy_settings_hold_only_their_project_until_the_file_is_repaired()
    {
        const string legacy = """{"alpha":{"MaxParallelism":9},"beta":{"MaxParallelism":3},"gamma":{"MaxParallelism":2}}""";
        File.WriteAllText(Store, legacy);
        RestoreDeploy("alpha", """{"deployClass":"K1","holdAutomatic":tr""");
        RestoreDeploy("beta", """{"deployClass":"K1","holdAutomatic":false,"quickChanges":"beta","betaReleaseBy":"release-manager","changes":[]}""");
        RestoreDeploy("gamma", """{"deployClass":"K1","holdAutomatic":true,"changes":[]}""");
        var settings = Open();
        var store = new DeployStore(Config, settings);

        Assert.Equal([9, 3, 2], new[] { "alpha", "beta", "gamma" }.Select(name => settings.Get(name).MaxParallelism));
        var held = store.ReadSettings("Alpha");
        Assert.True(held.HoldAutomatic);
        Assert.Equal((QuickChangeModes.Off, BetaReleaseModes.Owner), (held.QuickChanges, held.BetaReleaseBy));
        Assert.Contains("could not be read", held.HoldReason);
        Assert.True(settings.Effective("alpha").Settings.Single(s => s.Id == "holdAutomatic").Value.GetBoolean());
        var open = store.ReadSettings("beta");
        Assert.False(open.HoldAutomatic);
        Assert.Equal((QuickChangeModes.Beta, BetaReleaseModes.ReleaseManager), (open.QuickChanges, open.BetaReleaseBy));
        Assert.Null(open.HoldReason);
        Assert.True(store.ReadSettings("gamma").HoldAutomatic);
        Assert.Null(store.ReadSettings("gamma").HoldReason);
        Assert.Throws<ProjectPersistenceException>(() => settings.UpdateDeployment("alpha", new(null, false), "owner", null));
        Assert.True(store.ReadSettings("alpha").HoldAutomatic);
        Assert.Equal(legacy, File.ReadAllText(Store));

        RestoreDeploy("alpha", """{"deployClass":"K1","holdAutomatic":false,"quickChanges":"beta","changes":[]}""");
        var repaired = new DeployStore(Config, Open()).ReadSettings("alpha");
        Assert.Equal(("K1", false, QuickChangeModes.Beta), (repaired.DeployClass, repaired.HoldAutomatic, repaired.QuickChanges));
        Assert.Null(repaired.HoldReason);
    }

    [Fact]
    public void An_unreadable_deploy_folder_holds_every_project()
    {
        // The permission check does not apply to these accounts.
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        File.WriteAllText(Store, """{"alpha":{"MaxParallelism":9}}""");
        RestoreDeploy("alpha", """{"deployClass":"K1","holdAutomatic":true,"changes":[]}""");
        var folder = Path.Combine(_root, "deployments", "projects");
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.None);
        try
        {
            var settings = Open();
            Assert.Equal(9, settings.Get("alpha").MaxParallelism);
            foreach (var project in new[] { "alpha", "not-in-the-settings-file" })
            {
                Assert.True(settings.Deployment(project).HoldAutomatic);
                Assert.NotNull(settings.Deployment(project).HoldReason);
            }
        }
        finally { File.SetUnixFileMode(folder, mode); }
    }

    [Fact]
    public async Task Http_deploy_settings_name_the_reason_of_an_unreadable_file()
    {
        File.WriteAllText(Store, """{"alpha":{"MaxParallelism":9}}""");
        RestoreDeploy("alpha", "{");
        await using var host = Host();
        var owner = host.Services.GetRequiredService<AccessSecurityStore>().Bootstrap(new BootstrapRequest("first.owner", Password, null));
        using var client = Client(host, owner.SessionToken, owner.CsrfToken);
        var read = await client.GetFromJsonAsync<JsonElement>("/api/projects/alpha/deploy/settings");
        Assert.True(read.GetProperty("holdAutomatic").GetBoolean());
        Assert.Contains("could not be read", read.GetProperty("holdReason").GetString());
    }

    private void RestoreDeploy(string project, string json)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "deployments", "projects", project));
        File.WriteAllText(Path.Combine(directory.FullName, "deploy-settings.json"), json);
    }

    [Fact]
    public void Restored_deployment_publishes_once_and_invalidates_the_prior_preview()
    {
        var writer = new ControllableAtomicJsonFileWriter();
        var settings = Open(writer);
        settings.SetMaxParallelism("alpha", 3);
        var store = new DeployStore(Config, settings);
        var version = settings.Version;
        var mutation = Patch(new { deployClass = "K1" });
        Assert.Contains(Assert.Single(Apply(settings, mutation, preview: true).Changes).Projects, p => p.Project == "alpha");
        RestoreDeploy("alpha", """{"deployClass":"K1","changes":[]}""");
        writer.ShouldFail = (_, _) => true;
        Assert.Throws<ProjectPersistenceException>(() => store.ReadSettings("alpha"));
        Assert.Equal(version, settings.Version);
        Assert.Equal("K2", settings.Effective("alpha").Settings.Single(s => s.Id == "deployClass").Value.GetString());
        writer.ShouldFail = null;
        Assert.Equal("K1", store.ReadSettings("alpha").DeployClass);
        Assert.Equal(version + 1, settings.Version);
        Assert.DoesNotContain(Assert.Single(Apply(settings, mutation, preview: true).Changes).Projects, p => p.Project == "alpha");
        Assert.Null(settings.Process(mutation, version, "tester", ["alpha"], (_, _) => { }, (_, _, _) => { }, _ => { }, _ => { }));
        RestoreDeploy("alpha", """{"deployClass":"K3","changes":[]}""");
        var restarted = Open();
        Assert.Equal("K1", new DeployStore(Config, restarted).ReadSettings("alpha").DeployClass);
        Assert.Equal(settings.Version, restarted.Version);
    }

    [Fact]
    public void Failed_migration_reports_the_failure_and_retries_the_original_data_on_restart()
    {
        const string legacy = """{"alpha":{"MaxParallelism":9,"AutonomyLevel":2}}""";
        File.WriteAllText(Store, legacy);
        var writer = new ControllableAtomicJsonFileWriter { ShouldFail = (path, _) => path == Store };
        var settings = Open(writer);
        Assert.Equal(9, settings.Get("alpha").MaxParallelism);
        Assert.Throws<ProjectPersistenceException>(() => settings.SetMaxParallelism("alpha", 1));
        Assert.Equal(9, settings.Get("alpha").MaxParallelism);
        Assert.Equal(legacy, File.ReadAllText(Store));
        Assert.Equal(legacy, File.ReadAllText(Store + ".before-standards"));
        Assert.Equal(9, Open().Get("alpha").MaxParallelism);
    }

    [Fact]
    public void Preview_and_save_agree_and_an_explicit_default_survives_reload_until_reset()
    {
        var settings = Open();
        settings.SetMaxParallelism("beta", 1);
        var previous = File.ReadAllText(Store);
        var version = settings.Version;
        var patch = Patch(new { maxParallelism = 4, deployClass = "K1" });
        var preview = Apply(settings, patch, preview: true);
        Assert.Equal(previous, File.ReadAllText(Store));
        Assert.Equal(version, settings.Version);
        Assert.Equal(new[] { "alpha", "gamma" }, preview.Changes.Single(c => c.Id == "maxParallelism").Projects.Select(p => p.Project));
        var applied = Apply(settings, patch);
        Assert.True(settings.Version > version);
        Assert.Equal(JsonSerializer.Serialize(preview.Changes), JsonSerializer.Serialize(applied.Changes));
        var reload = Open();
        foreach (var change in preview.Changes)
            foreach (var affected in change.Projects)
            {
                var actual = reload.Effective(affected.Project).Settings.Single(s => s.Id == change.Id);
                Assert.True(JsonElement.DeepEquals(affected.NewValue, actual.Value));
            }
        Assert.Equal(4, reload.Get("alpha").MaxParallelism);
        Assert.Equal(1, reload.Get("beta").MaxParallelism);
        Assert.Equal("K1", new DeployStore(Config, reload).ReadSettings("beta").DeployClass);
        Apply(reload, Patch(new { maxParallelism = (int?)null }, "beta"));
        Assert.Equal(4, Open().Get("beta").MaxParallelism);
    }

    [Fact]
    public async Task Concurrent_saves_of_one_project_with_the_same_version_commit_exactly_once()
    {
        var settings = Open();
        var version = settings.Version;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<SettingPlan?> Save(int limit)
        {
            await start.Task;
            return settings.Process(Patch(new { maxParallelism = limit }, "alpha"), version, "tester", ["alpha"],
                (_, _) => { }, (_, _, _) => { }, _ => { }, _ => { });
        }

        var first = Save(3);
        var second = Save(5);
        start.SetResult();
        var plans = await Task.WhenAll(first, second);
        var winner = Assert.Single(plans, plan => plan is { Saved: true });
        Assert.Single(plans, plan => plan is null);
        var reloaded = Open();
        Assert.Equal(version + 1, reloaded.Version);
        var impact = Assert.Single(Assert.Single(winner!.Changes).Projects);
        Assert.Equal(impact.NewValue.GetInt32(), reloaded.Get("alpha").MaxParallelism);
    }

    [Fact]
    public void A_failed_write_rolls_back_both_layers_version_and_history()
    {
        var writer = new ControllableAtomicJsonFileWriter();
        var settings = Open(writer);
        settings.SetMaxParallelism("alpha", 6);
        var version = settings.Version;
        var previous = File.ReadAllText(Store);
        writer.ShouldFail = (_, _) => true;
        Assert.Throws<ProjectPersistenceException>(() => Apply(settings, Patch(new { maxParallelism = 7, deployClass = "K3" })));
        Assert.Throws<ProjectPersistenceException>(() => Apply(settings, Patch(new { maxParallelism = 9 }, "alpha")));
        Assert.Equal(6, settings.Get("alpha").MaxParallelism);
        Assert.Equal(1, settings.Get("beta").MaxParallelism);
        Assert.Equal("K2", new DeployStore(Config, settings).ReadSettings("beta").DeployClass);
        Assert.Equal(version, settings.Version);
        Assert.Single(settings.Changes().Settings);
        Assert.Equal(previous, File.ReadAllText(Store));
    }

    [Fact]
    public void Operator_mode_mirrors_do_not_pin_the_standard_and_a_legacy_user_write_does()
    {
        var settings = Open();
        Apply(settings, Patch(new { pickupMode = PickupModes.Auto }));
        settings.SetRunnerMode("alpha", PickupModes.ToRunnerMode(PickupModes.Auto), "system");
        Assert.Equal("standard", settings.Effective("alpha").Settings.Single(s => s.Id == "pickupMode").Source);
        settings.SetRunnerMode("beta", PickupModes.ToRunnerMode(PickupModes.Auto));
        Apply(settings, Patch(new { pickupMode = PickupModes.Paused }));
        var restarted = Open();
        Assert.Equal(PickupModes.Paused, restarted.Get("alpha").PickupMode);
        Assert.Equal(PickupModes.Auto, restarted.Get("beta").PickupMode);
        Apply(restarted, Patch(new { pickupMode = (string?)null }, "beta"));
        Assert.Equal(PickupModes.Paused, restarted.Get("beta").PickupMode);
        Apply(restarted, Patch(new { pickupMode = (string?)null }));
        Assert.Equal(PickupModes.Manual, Open().Get("beta").PickupMode);
    }

    [Fact]
    public void Clearing_a_location_drops_the_legacy_mirror_across_reload()
    {
        var settings = Open();
        settings.SetExecutionRunner("alpha", "runner-one");
        Apply(settings, Patch(new { executionLocation = "runner-two" }));
        Assert.Equal("runner-one", settings.Get("alpha").ExecutionRunner);
        Apply(settings, Patch(new { executionLocation = (string?)null }, "alpha"));
        Assert.Equal("runner-two", Open().Get("alpha").ExecutionRunner);
        Apply(settings, Patch(new { executionLocation = (string?)null }));
        Assert.Equal(ExecutionLocations.Local, Open().Get("alpha").ExecutionLocation);
    }

    [Fact]
    public void Limits_are_validated_together_against_every_project_override()
    {
        var settings = Open();
        Apply(settings, Patch(new { quickChangeHoldLine = 94 }, "alpha"));
        var prior = settings.Version;
        Assert.Throws<ArgumentException>(() => Apply(settings, Patch(new { quickChangeGoal = 93, maxParallelism = 4 })));
        Assert.Equal(prior, settings.Version);
        Assert.Equal(1, settings.Get("beta").MaxParallelism);
        var deploy = new DeployStore(Config, settings);
        Assert.Equal(95, deploy.ReadSettings("alpha").QuickChangeGoal);
        Apply(settings, Patch(new { quickChangeGoal = 97, quickChangeHoldLine = 96 }));
        Assert.Equal(94, deploy.ReadSettings("alpha").QuickChangeHoldLine);
        Assert.Equal(96, deploy.ReadSettings("beta").QuickChangeHoldLine);
        deploy.SaveSettings("beta", new("K2", null), "owner", DateTime.UnixEpoch);
        Apply(settings, Patch(new { deployClass = "K1", quickChangeGoal = 98 }));
        var reloaded = new DeployStore(Config, Open());
        Assert.Equal("K2", reloaded.ReadSettings("beta").DeployClass);
        Assert.Equal("K1", reloaded.ReadSettings("alpha").DeployClass);
        Assert.Equal(98, reloaded.ReadSettings("beta").QuickChangeGoal);
    }

    [Fact]
    public void Every_project_property_has_a_catalogue_entry_or_an_explicit_exclusion()
    {
        var excluded = new Dictionary<string, string>();
        void Except(string reason, params string[] properties)
        {
            foreach (var name in properties) excluded.Add(name, reason);
        }

        Except("Runner and location compatibility mirrors of pickupMode and executionLocation",
            nameof(ProjectSettings.RunnerMode), nameof(ProjectSettings.DesiredRunnerMode),
            nameof(ProjectSettings.ExecutionRunner), nameof(ProjectSettings.RemoteExecutionEnabled));
        Except("Model routing, prompts, pipeline definitions and route history",
            nameof(ProjectSettings.OrchestratorModel), nameof(ProjectSettings.OrchestratorThinkingLevel),
            nameof(ProjectSettings.BenchmarkCapabilityClass), nameof(ProjectSettings.ModelSelectionOverrides),
            nameof(ProjectSettings.PipelineSteps), nameof(ProjectSettings.PipelineStepOrder),
            nameof(ProjectSettings.PipelineStepsByType), nameof(ProjectSettings.PipelineStepOrderByType),
            nameof(ProjectSettings.ReviewRouteCanaries), nameof(ProjectSettings.ReviewRouteRevisions),
            nameof(ProjectSettings.ReviewRouteWrites), nameof(ProjectSettings.StepRouteChanges),
            nameof(ProjectSettings.CliModes), nameof(ProjectSettings.CliContextModes));
        Except("Repository, build, evidence and integration definitions",
            nameof(ProjectSettings.BranchSweep), nameof(ProjectSettings.BuildProfile),
            nameof(ProjectSettings.ExecutionDefinitionOverride), nameof(ProjectSettings.IntegrationBranch),
            nameof(ProjectSettings.IntegrationStrategy), nameof(ProjectSettings.RepositoryVisibility),
            nameof(ProjectSettings.TestExecution), nameof(ProjectSettings.EvidenceAssetPaths),
            nameof(ProjectSettings.RunTargetDomainSuffixes), nameof(ProjectSettings.PublishAutomation),
            nameof(ProjectSettings.CommitCoAuthor));
        Except("Local automation, classification, task ordering and operator schedules",
            nameof(ProjectSettings.AnalysisSchedules), nameof(ProjectSettings.Areas),
            nameof(ProjectSettings.AutoCommit), nameof(ProjectSettings.AutoTag),
            nameof(ProjectSettings.DispatchHubFiles), nameof(ProjectSettings.DispatchMode),
            nameof(ProjectSettings.DispatchOverlapStarvationMinutes), nameof(ProjectSettings.DispatchOverlapWindow),
            nameof(ProjectSettings.IntakeEnabled), nameof(ProjectSettings.LaneSortStrategyOverrides),
            nameof(ProjectSettings.OperatorSweepPauses), nameof(ProjectSettings.StackedIntegrationQueue),
            nameof(ProjectSettings.TaskSpawner));
        Except("Project-specific budgets, limits and command timing",
            nameof(ProjectSettings.BuildTestGateTimeoutSeconds), nameof(ProjectSettings.ResultArtifactMaxFileBytes),
            nameof(ProjectSettings.ResultArtifactMaxTotalBytes), nameof(ProjectSettings.StatusCommandIntervalSeconds));
        Except("Project identity, success measure, external registration and separate chat or review preferences",
            nameof(ProjectSettings.ChatMetadataEnabled), nameof(ProjectSettings.QualityStudio),
            nameof(ProjectSettings.QualityStudioRepositoryId), nameof(ProjectSettings.Review),
            nameof(ProjectSettings.SuccessMeasure));

        var included = SettingCatalogue.All.Where(s => !s.IsDeploy).Select(s => s.Property).ToArray();
        Assert.Empty(included.Intersect(excluded.Keys));
        Assert.Equal(typeof(ProjectSettings).GetProperties().Select(p => p.Name).Order(),
            included.Concat(excluded.Keys).Order());
    }

    private static HttpClient Client(WebApplicationFactory<Program> host, string? session = null, string? csrf = null)
    {
        var client = host.CreateClient(new() { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        if (session is null) return client;
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
        client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        return client;
    }

    private WebApplicationFactory<Program> Host()
    {
        Directory.CreateDirectory(Path.Combine(_root, "projects", "alpha"));
        return new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root, ["Security:Profile"] = "networked", ["AllowedHosts"] = "*",
                ["Secrets:KeyFile"] = Path.Combine(_root, "secrets.kek"),
                ["WatchPaths:0:Name"] = "alpha", ["WatchPaths:0:Path"] = Path.Combine(_root, "projects", "alpha"),
            }));
            builder.ConfigureTestServices(services => TestHostFactory.RemoveBackgroundHostedServices(services));
        });
    }

    private const string Password = "correct horse battery staple!";
    private const string StandardsRoute = "/api/settings/standards";
    private const string OwnRoute = "/api/projects/alpha/settings/own";
    private const string HistoryRoute = "/api/settings/changes";

    [Fact]
    public async Task Http_preview_atomic_validation_version_reset_and_revert_use_one_store()
    {
        await using var host = Host();
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        using var client = Client(host, owner.SessionToken, owner.CsrfToken);
        var settings = host.Services.GetRequiredService<ProjectSettingsService>();
        var snapshot = await client.GetFromJsonAsync<JsonElement>(StandardsRoute);
        var version = snapshot.GetProperty("version").GetInt64();
        var request = new { version, changes = new { maxParallelism = 4, crashRecoveryEnabled = false } };
        var original = File.Exists(Store) ? File.ReadAllText(Store) : null;
        var preview = await client.PostAsJsonAsync("/api/settings/preview", request);
        preview.EnsureSuccessStatusCode();
        var plan = await preview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("alpha", plan.GetProperty("changes")[0].GetProperty("projects").EnumerateArray()
            .Select(project => project.GetProperty("project").GetString()));
        Assert.Equal(original, File.Exists(Store) ? File.ReadAllText(Store) : null);
        var invalid = await client.PutAsJsonAsync(StandardsRoute, new { version, changes = new { maxParallelism = 6, autonomyLevel = 5 } });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(version, settings.Version);
        Assert.Equal(1, settings.Get("alpha").MaxParallelism);
        var saved = await client.PutAsJsonAsync(StandardsRoute, request);
        saved.EnsureSuccessStatusCode();
        var result = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(JsonElement.DeepEquals(plan.GetProperty("changes"), result.GetProperty("changes")));
        Assert.Equal(4, settings.Get("alpha").MaxParallelism);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(OwnRoute, request)).StatusCode);
        (await client.PutAsJsonAsync(OwnRoute, new { version = settings.Version, changes = new { maxParallelism = 1 } })).EnsureSuccessStatusCode();
        Assert.Equal(1, settings.Get("alpha").MaxParallelism);
        (await client.PutAsJsonAsync(OwnRoute, new { version = settings.Version, changes = new { maxParallelism = (int?)null } })).EnsureSuccessStatusCode();
        var read = await client.GetFromJsonAsync<JsonElement>("/api/projects/alpha/settings/effective");
        Assert.Equal(4, read.GetProperty("settings").EnumerateArray().Single(field =>
            field.GetProperty("id").GetString() == "maxParallelism").GetProperty("value").GetInt32());
        var change = settings.Changes().Settings.First();
        var revert = $"{HistoryRoute}/{change.Id}/revert";
        (await client.PostAsJsonAsync(revert, new { version = settings.Version })).EnsureSuccessStatusCode();
        Assert.Equal(1, settings.Get("alpha").MaxParallelism);
        var history = await client.GetFromJsonAsync<JsonElement>(HistoryRoute);
        Assert.Equal(change.Id, history.GetProperty("settings")[0].GetProperty("reverts").GetGuid());
        Assert.Equal(change.Id, history.GetProperty("settings")[1].GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(revert, new { version })).StatusCode);
        Assert.Equal(1, Open().Get("alpha").MaxParallelism);
    }

    [Fact]
    public async Task Standards_and_reverts_require_write_access_to_cached_projects_outside_the_watch_paths()
    {
        await using var host = Host();
        using var scope = host.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var subject = new IamSubject(IamPrincipalKind.User, "person", new HashSet<string>());
        var binding = new RoleBinding
        {
            Id = "binding", PrincipalKind = IamPrincipalKind.User, PrincipalId = "person", Role = IamRoles.Admin,
            Scope = IamScope.ForProject("alpha"), Source = "test",
        };
        context.Items[AccessSecurityMiddleware.RequestAccessItem] = new RequestAccess(subject, [binding],
            IamPermissions.ProjectSettingsWrite, (left, right) => left == right);
        var settings = host.Services.GetRequiredService<ProjectSettingsService>();
        var scanner = host.Services.GetRequiredService<TaskScannerService>();
        async Task<int?> Save(SettingsMutation mutation)
        {
            var result = await SettingStandardsEndpoints.Handle(mutation, settings.Version, context, settings, scanner);
            return Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode;
        }

        Assert.Equal(200, await Save(Patch(new { maxParallelism = 3 })));
        var undo = settings.Undo(settings.Changes().Settings.First().Id)!;
        settings.SetCrashRecoveryEnabled("unwatched", false);
        var version = settings.Version;
        Assert.Equal(403, await Save(Patch(new { maxParallelism = 4 })));
        Assert.Equal(403, await Save(undo));
        Assert.Equal(version, settings.Version);
        Assert.Equal(3, settings.Get("unwatched").MaxParallelism);
    }

    [Fact]
    public async Task A_failed_runtime_callback_does_not_skip_the_hold_or_lose_the_retry_on_a_no_op_write()
    {
        var breakerCalls = 0;
        await using var host = Host().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddTransient<CauseBreakerService>(provider =>
            {
                if (++breakerCalls == 1) throw new IOException("Breaker store unavailable");
                return ActivatorUtilities.CreateInstance<CauseBreakerService>(provider);
            });
        }));
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        using var client = Client(host, owner.SessionToken, owner.CsrfToken);
        var settings = host.Services.GetRequiredService<ProjectSettingsService>();
        var changes = new { causeBreakerEnabled = false, holdAutomatic = true };
        (await client.PutAsJsonAsync(OwnRoute, new { version = settings.Version, changes })).EnsureSuccessStatusCode();
        var published = settings.Version;
        Assert.Equal(1, breakerCalls);
        var restarted = Open();
        Assert.True(new DeployStore(Config, restarted).ReadSettings("alpha").HoldAutomatic);
        Assert.Equal(nameof(ProjectSettings.CauseBreakerEnabled), Assert.Single(restarted.PendingEffects()).Property);
        (await client.PutAsJsonAsync(OwnRoute, new { version = published, changes })).EnsureSuccessStatusCode();
        Assert.Equal(2, breakerCalls);
        Assert.Empty(Open().PendingEffects());
        Assert.Equal(published, settings.Version);
    }

    [Fact]
    public void Failed_acknowledgement_is_recoverable_after_restart_and_a_newer_choice_supersedes_it()
    {
        var writer = new ControllableAtomicJsonFileWriter();
        var settings = Open(writer);
        Apply(settings, Patch(new { causeBreakerEnabled = false }, "alpha"));
        var version = settings.Version;
        using var services = new ServiceCollection().BuildServiceProvider();
        settings.SetCauseBreaker("alpha", true, 3, 3, 24);
        writer.ShouldFail = (_, _) => true;
        settings.ApplyPendingEffects(services);
        Assert.Single(settings.PendingEffects());
        var restarted = Open();
        Assert.Single(restarted.PendingEffects());
        var latest = restarted.Version;
        Assert.True(latest > version);
        restarted.ApplyPendingEffects(services);
        Assert.Empty(Open().PendingEffects());
        Assert.Equal(latest, Open().Version);
    }

    [Fact]
    public async Task Owner_step_up_is_required_after_validation_even_in_a_mixed_patch()
    {
        await using var host = Host();
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        using var client = Client(host, owner.SessionToken, owner.CsrfToken);
        var settings = host.Services.GetRequiredService<ProjectSettingsService>();
        var body = new { version = settings.Version, changes = new { releaseAfterGreenDeploy = true, maxParallelism = 7 } };
        var preview = await client.PostAsJsonAsync("/api/settings/preview", body);
        preview.EnsureSuccessStatusCode();
        var plan = await preview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(plan.GetProperty("changes")[0].GetProperty("secondFactor").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(StandardsRoute, body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(OwnRoute, body)).StatusCode);
        Assert.Equal(1, settings.Get("alpha").MaxParallelism);
        Assert.False(settings.Get("alpha").ReleaseAfterGreenDeploy);
        Assert.Equal(body.version, settings.Version);
    }

    [Theory]
    [InlineData("acceptanceRailMayAccept", "true")]
    [InlineData("deployClass", "\"K1\"")]
    public async Task Member_cannot_write_protected_settings_or_revert_an_owner_change(string id, string json)
    {
        await using var host = Host();
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        var invite = security.InviteUser(new InviteUserRequest("maintainer", "maintainer", "", null,
            [new IamGrantRequest(IamRoles.Admin, IamScope.Workspace)]), owner.User.Id);
        var accepted = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, Password));
        using var member = Client(host, accepted.SessionToken, accepted.CsrfToken);
        using var signedIn = Client(host, owner.SessionToken, owner.CsrfToken);
        var settings = host.Services.GetRequiredService<ProjectSettingsService>();
        var body = new { version = settings.Version, changes = new Dictionary<string, JsonElement> { [id] = JsonSerializer.Deserialize<JsonElement>(json) } };
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PutAsJsonAsync(StandardsRoute, body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PutAsJsonAsync(OwnRoute, body)).StatusCode);
        (await signedIn.PutAsJsonAsync(StandardsRoute, body)).EnsureSuccessStatusCode();
        var latest = settings.Changes().Settings.First();
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsJsonAsync($"{HistoryRoute}/{latest.Id}/revert",
            new { version = settings.Version })).StatusCode);
        Assert.Equal(latest.Id, settings.Changes().Settings.First().Id);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
