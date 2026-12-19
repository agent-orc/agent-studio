using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.Pipeline;
using AgentStudio.Deploy;
using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Secrets;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.AspNetCore.Http.HttpResults;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ProjectEnvironmentServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "deploy-env-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
    private readonly string _artifact = "registry.example/app@sha256:" + new string('a', 64);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void ParsesRepositoryDeclarations_AndNeverExposesSecretValues()
    {
        var (service, _, _) = Build();
        var declarations = service.Declarations("demo");
        Assert.NotNull(declarations);
        Assert.Equal(["stage", "production"], declarations!.Select(item => item.Id));
        Assert.Equal(["DATABASE_URL"], declarations[1].SecretRefs);
        Assert.DoesNotContain("sensitive-value", JsonSerializer.Serialize(service.Read("demo")));
    }

    [Fact]
    public void Host_claim_skips_installation_wide_deployment_ledgers()
    {
        var config = SecretConfig();
        var scanner = Scanner(config);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var service = new ProjectEnvironmentService(config, scanner, git, settings, _clock);
        var deployments = Directory.CreateDirectory(Path.Combine(config["TaskRepository"]!, "deployments")).FullName;
        File.WriteAllText(Path.Combine(deployments, DeployRecordStore.FileName), "[]");
        File.WriteAllText(Path.Combine(deployments, StudioReleasesService.ObservationFileName), "[]");

        Assert.Null(service.Claim("stage-host"));
    }

    [Fact]
    public void Read_does_not_create_or_rewrite_deployment_state()
    {
        var (service, _, _) = Build();
        var statePath = Path.Combine(_root, "workspace", "deployments", "demo.json");
        Assert.False(File.Exists(statePath));
        Assert.NotNull(service.Read("demo"));
        Assert.False(File.Exists(statePath));
    }

    [Fact]
    public void Read_projects_lost_host_without_changing_queue_across_restart()
    {
        var (service, repo, watch) = Build();
        var stage = service.Declarations("demo")!.Single(item => item.Id == "stage");
        Assert.NotNull(service.QueueDeployment("demo", stage, _artifact, "operator", rollback: false));
        var claimed = service.Claim("stage-host")!;
        var statePath = Path.Combine(_root, "workspace", "deployments", "demo.json");
        var persisted = File.ReadAllText(statePath);

        _clock.Advance(ProjectEnvironmentService.HostLostAfter);
        Assert.Equal("failed", Assert.Single(service.Read("demo")!.Jobs).Status);
        Assert.Equal(persisted, File.ReadAllText(statePath));

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["WatchPaths:0:Name"] = "demo", ["WatchPaths:0:Path"] = watch,
            ["WatchPaths:0:RootPath"] = repo, ["WatchPaths:0:RepositoryPath"] = repo,
        }).Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var restarted = new ProjectEnvironmentService(config, scanner,
            new GitService(NullLogger<GitService>.Instance, scanner, config),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config), _clock);
        Assert.Equal("failed", Assert.Single(restarted.Read("demo")!.Jobs).Status);
        Assert.Equal(persisted, File.ReadAllText(statePath));
        Assert.Null(restarted.Claim("stage-host"));
        var durable = JsonNode.Parse(File.ReadAllText(statePath))!;
        Assert.Equal("failed", durable["jobs"]![0]!["status"]!.GetValue<string>());
        Assert.Single(durable["history"]!.AsArray());
        Assert.Equal("failed", Assert.Single(restarted.Read("demo")!.Jobs).Status);
        Assert.Equal(claimed.Id, Assert.Single(restarted.Read("demo")!.Jobs).Id);
        Assert.Single(restarted.Read("demo")!.Environments.Single(item => item.Declaration.Id == "stage").History);
    }

    [Fact]
    public async Task ScheduledVolumeBackup_UsesInjectedClock_AndRestoreIsAudited()
    {
        var (environments, repo, _) = Build();
        File.WriteAllText(Path.Combine(repo, "docs", "deployments", "environments", "stage.json"),
            JsonSerializer.Serialize(new
            {
                id = "stage", name = "Stage", kind = "stage", targetHostId = "stage-host",
                address = "https://stage.example", template = "container", destination = "8081",
                healthUrl = "https://stage.example/health", approval = "person", secretRefs = Array.Empty<string>(),
                data = new { volumes = new[] { new { name = "uploads", mountPath = "/app/uploads" } } },
            }));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
        }).Build();
        var engine = new LocalHostedVolumeBackupEngine(Path.Combine(_root, "volumes"), Path.Combine(_root, "archives"));
        var key = new HostedVolumeKey("demo", "stage", "uploads");
        Directory.CreateDirectory(engine.VolumePath(key));
        File.WriteAllText(Path.Combine(engine.VolumePath(key), "data.txt"), "before");
        var backups = new HostedVolumeBackupService(config, environments, engine, _clock,
            NullLogger<HostedVolumeBackupService>.Instance);
        await backups.SetScheduleAsync("demo", "stage", "uploads", 13, "owner", CancellationToken.None);
        await backups.RunDueAsync(CancellationToken.None);
        Assert.Empty((await backups.ReadAsync("demo", CancellationToken.None))!.Schedules.Single().Backups);
        _clock.Advance(TimeSpan.FromHours(1));
        await backups.RunDueAsync(CancellationToken.None);
        var state = (await backups.ReadAsync("demo", CancellationToken.None))!;
        var backup = Assert.Single(Assert.Single(state.Schedules).Backups);
        File.WriteAllText(Path.Combine(engine.VolumePath(key), "data.txt"), "after");
        await backups.RestoreAsync("demo", "stage", "uploads", backup.Id, "owner", CancellationToken.None);
        Assert.Equal("before", File.ReadAllText(Path.Combine(engine.VolumePath(key), "data.txt")));
        state = (await backups.ReadAsync("demo", CancellationToken.None))!;
        Assert.Contains(state.Audit, entry => entry.Action == "backup" && entry.Outcome == "succeeded");
        Assert.Contains(state.Audit, entry => entry.Action == "restore" && entry.Actor == "owner"
            && entry.BackupId == backup.Id && entry.Outcome == "started");
        Assert.Contains(state.Audit, entry => entry.Action == "restore" && entry.Actor == "owner"
            && entry.BackupId == backup.Id && entry.Outcome == "succeeded");
    }

    [Fact]
    public async Task VolumeBackupRetentionBoundsMetadataAndArchives()
    {
        var (environments, config, key, path) = PrepareVolumeBackups();
        var engine = new LocalHostedVolumeBackupEngine(Path.Combine(_root, "volumes"),
            Path.Combine(_root, "archives"), clock: _clock);
        var service = new HostedVolumeBackupService(config, environments, engine, _clock,
            NullLogger<HostedVolumeBackupService>.Instance);
        var ids = new List<string>();
        for (var index = 0; index < HostedVolumeSchedulePolicy.MaxBackups + 2; index++)
        {
            File.WriteAllText(Path.Combine(path, "data.txt"), index.ToString(System.Globalization.CultureInfo.InvariantCulture));
            ids.Add((await service.BackupAsync(key.Project, key.Environment, key.Volume, "owner", CancellationToken.None)).Id);
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        var state = (await service.ReadAsync(key.Project, CancellationToken.None))!;
        var retained = Assert.Single(state.Schedules).Backups.Select(item => item.Id).ToArray();
        Assert.Equal(ids.Skip(2), retained);
        var archives = Directory.EnumerateFiles(Path.Combine(_root, "archives", "demo", "stage", "uploads"), "*.zip")
            .Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(retained.Order(StringComparer.Ordinal), archives);
    }

    [Fact]
    public async Task FailedPruneRemainsPendingAcrossRestartAndBlocksFurtherArchives()
    {
        var (environments, config, key, _) = PrepareVolumeBackups();
        var local = new LocalHostedVolumeBackupEngine(Path.Combine(_root, "volumes"),
            Path.Combine(_root, "archives"), clock: _clock);
        var engine = new FailingPruneEngine(local);
        var service = new HostedVolumeBackupService(config, environments, engine, _clock,
            NullLogger<HostedVolumeBackupService>.Instance);
        for (var index = 0; index < HostedVolumeSchedulePolicy.MaxBackups; index++)
            await service.BackupAsync(key.Project, key.Environment, key.Volume, "owner", CancellationToken.None);

        engine.FailPrune = true;
        await service.BackupAsync(key.Project, key.Environment, key.Volume, "owner", CancellationToken.None);
        var archivePath = Path.Combine(_root, "archives", "demo", "stage", "uploads");
        Assert.Equal(HostedVolumeSchedulePolicy.MaxBackups + 1,
            Directory.EnumerateFiles(archivePath, "*.zip").Count());
        var persisted = (await service.ReadAsync(key.Project, CancellationToken.None))!.Schedules.Single();
        Assert.True(persisted.CleanupPending);
        Assert.Contains("busy", persisted.LastError);

        service = new HostedVolumeBackupService(config, environments, engine, _clock,
            NullLogger<HostedVolumeBackupService>.Instance);
        var creations = engine.BackupCount;
        for (var index = 0; index < 3; index++)
            await Assert.ThrowsAsync<IOException>(() => service.BackupAsync(
                key.Project, key.Environment, key.Volume, "owner", CancellationToken.None));
        Assert.Equal(creations, engine.BackupCount);
        Assert.Equal(HostedVolumeSchedulePolicy.MaxBackups + 1,
            Directory.EnumerateFiles(archivePath, "*.zip").Count());

        engine.FailPrune = false;
        await service.BackupAsync(key.Project, key.Environment, key.Volume, "owner", CancellationToken.None);
        Assert.Equal(HostedVolumeSchedulePolicy.MaxBackups,
            Directory.EnumerateFiles(archivePath, "*.zip").Count());
        persisted = (await service.ReadAsync(key.Project, CancellationToken.None))!.Schedules.Single();
        Assert.False(persisted.CleanupPending);
        Assert.Null(persisted.LastError);
        Assert.Equal(HostedVolumeSchedulePolicy.MaxBackups, persisted.Backups.Count);
    }

    [Fact]
    public async Task CancelledBackupRemovesTemporaryArchive()
    {
        var (_, _, key, _) = PrepareVolumeBackups();
        var reader = new BlockingReadStream(_clock);
        var engine = new LocalHostedVolumeBackupEngine(Path.Combine(_root, "volumes"),
            Path.Combine(_root, "archives"), NullLogger<LocalHostedVolumeBackupEngine>.Instance,
            path => Directory.Delete(path, recursive: true), _clock, _ => reader);
        using var cancellation = new CancellationTokenSource();
        var backup = engine.BackupAsync(key, _clock.GetUtcNow(), cancellation.Token);
        await reader.Entered;
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backup);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "archives", "demo", "stage", "uploads")));
    }

    [Fact]
    public async Task TimedOutBackupDoesNotBlockOtherVolumeOperations()
    {
        var (environments, config, key, _) = PrepareVolumeBackups();
        var reader = new BlockingReadStream(_clock);
        var engine = new LocalHostedVolumeBackupEngine(Path.Combine(_root, "volumes"),
            Path.Combine(_root, "archives"), NullLogger<LocalHostedVolumeBackupEngine>.Instance,
            path => Directory.Delete(path, recursive: true), _clock,
            path => Path.GetFileName(Path.GetDirectoryName(path)) == key.Volume
                ? reader : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true));
        var service = new HostedVolumeBackupService(config, environments, engine, _clock,
            NullLogger<HostedVolumeBackupService>.Instance);
        var backup = service.BackupAsync(key.Project, key.Environment, key.Volume, "owner", CancellationToken.None);
        await reader.Entered;

        var other = await service.BackupAsync(key.Project, key.Environment, "logs", "owner", CancellationToken.None);
        Assert.Equal("logs", other.Volume.Volume);

        var schedule = service.SetScheduleAsync(key.Project, key.Environment, key.Volume, 8, "owner", CancellationToken.None);
        Assert.True(schedule.IsCompleted);
        await schedule;
        _clock.Advance(LocalHostedVolumeBackupEngine.BackupTimeout);
        await Assert.ThrowsAsync<TimeoutException>(() => backup);
        var state = (await service.ReadAsync(key.Project, CancellationToken.None))!;
        Assert.Contains("time limit", state.Schedules.Single(item => item.Volume == key.Volume).LastError);
        Assert.Single(state.Schedules.Single(item => item.Volume == "logs").Backups);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "archives", "demo", "stage", "uploads")));
    }

    [Fact]
    public async Task StalledRestoreDoesNotBlockOtherVolumeOrStateOperations()
    {
        var (environments, config, key, _) = PrepareVolumeBackups();
        var engine = new BlockingRestoreEngine();
        var service = new HostedVolumeBackupService(config, environments, engine, _clock,
            NullLogger<HostedVolumeBackupService>.Instance);
        var backup = await service.BackupAsync(key.Project, key.Environment, key.Volume, "owner", CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var restore = service.RestoreAsync(key.Project, key.Environment, key.Volume, backup.Id,
            "owner", cancellation.Token);
        await engine.RestoreEntered;

        Task<HostedVolumeBackup>? sameVolume = null;
        try
        {
            var otherVolume = service.BackupAsync(key.Project, key.Environment, "logs", "owner", CancellationToken.None);
            Assert.True(otherVolume.IsCompleted, "A stalled restore held the project state lock.");
            Assert.Equal("logs", (await otherVolume).Volume.Volume);

            var schedule = service.SetScheduleAsync(key.Project, key.Environment, key.Volume, 8,
                "owner", CancellationToken.None);
            Assert.True(schedule.IsCompleted, "A stalled restore blocked schedule changes.");
            await schedule;
            var state = service.ReadAsync(key.Project, CancellationToken.None);
            Assert.True(state.IsCompleted, "A stalled restore blocked state reads.");
            Assert.Contains((await state)!.Audit, entry => entry.Action == "restore" && entry.Outcome == "started");

            sameVolume = service.BackupAsync(key.Project, key.Environment, key.Volume, "owner", CancellationToken.None);
            Assert.False(sameVolume.IsCompleted, "A backup must wait for a restore of the same volume.");
        }
        finally { cancellation.Cancel(); }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restore);
        Assert.NotNull(sameVolume);
        await sameVolume;
        var completed = (await service.ReadAsync(key.Project, CancellationToken.None))!;
        Assert.Contains(completed.Audit, entry => entry.Action == "restore" && entry.Outcome == "cancelled");
        Assert.Single(completed.Schedules.Single(item => item.Volume == "logs").Backups);
    }

    [Fact]
    public void ConsecutiveDeployJobsRetainVolumeIdentityAndDatabaseBinding()
    {
        var (service, repo, _) = Build();
        File.WriteAllText(Path.Combine(repo, "docs", "deployments", "environments", "stage.json"),
            JsonSerializer.Serialize(new
            {
                id = "stage", name = "Stage", kind = "stage", targetHostId = "stage-host",
                address = "https://stage.example", template = "container", destination = "8081",
                healthUrl = "https://stage.example/health", approval = "person", secretRefs = Array.Empty<string>(),
                data = new
                {
                    database = new { secretRef = "secret://demo/stage/DATABASE_URL", environmentVariable = "DATABASE_URL" },
                    volumes = new[] { new { name = "uploads", mountPath = "/app/uploads" } },
                },
            }));
        Git(repo, "add", ".");
        Git(repo, "commit", "-m", "Declare hosted data");
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        var jobs = new List<DeployJob>();
        foreach (var marker in new[] { 'b', 'c' })
        {
            var artifact = "registry.example/app@sha256:" + new string(marker, 64);
            Assert.True(QueueGateRelease(service, artifact, commit));
            var stage = service.Claim("stage-host")!;
            jobs.Add(stage);
            Assert.Equal(["DATABASE_URL"], stage.SecretRefs);
            Assert.True(service.Report("demo", stage.Id, new(stage.LeaseToken!, true, "health-ok")));
            Assert.True(service.Decide("demo", artifact, true, "operator"));
            var production = service.Claim("prod-host")!;
            Assert.True(service.Report("demo", production.Id, new(production.LeaseToken!, true, "health-ok")));
        }
        Assert.Equal(jobs[0].Data.Database, jobs[1].Data.Database);
        Assert.Equal(jobs[0].Data.Volumes.Select(item => (item.Name, item.MountPath)),
            jobs[1].Data.Volumes.Select(item => (item.Name, item.MountPath)));
        Assert.Equal("uploads", Assert.Single(jobs[1].Data.Volumes).Name);
        Assert.Equal("/app/uploads", jobs[1].Data.Volumes[0].MountPath);
        Assert.Equal("secret://demo/stage/DATABASE_URL", jobs[1].Data.Database!.SecretRef);
    }

    [Fact]
    public async Task Bindings_require_production_approval_and_preflight_checks_inherited_and_revoked_values()
    {
        var (environments, _, _) = Build();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["Secrets:KeyFile"] = Path.Combine(_root, "keys", "secrets.kek"),
        }).Build();
        var provider = new SecretProvider(
            new BuiltInSecretStore(config, new ConfiguredKeyEncryptionKeySource(config, _ => null, _ => { })),
            new SecretAuditLog(config), new SecretValueScrubber(_clock), _clock,
            NullLogger<SecretProvider>.Instance);
        var bindings = new ProjectSecretBindings(config, provider, environments, _clock);
        var before = await bindings.CheckAsync("demo", "production");
        Assert.Equal("not-bound", Assert.Single(before.Missing).Reason);
        Assert.Throws<SecretAccessDeniedException>(() => bindings.Bind("demo", "production", "DATABASE_URL",
            "secret://demo/production/DATABASE_URL", "human:owner", null));
        Assert.Throws<SecretValidationException>(() => bindings.Bind("demo", "production", "DATABASE_URL",
            "secret://other/DATABASE_URL", "human:owner", "owner"));
        bindings.Bind("demo", "production", "DATABASE_URL", "secret://demo/production/DATABASE_URL",
            "human:owner", "owner");
        Assert.Equal("not-found", Assert.Single((await bindings.CheckAsync("demo", "production")).Missing).Reason);
        var value = "runtime-" + Guid.NewGuid().ToString("N");
        await provider.PutAsync(SecretScope.ForProject("demo"), "DATABASE_URL", value, SecretActor.Human("owner"));
        Assert.True((await bindings.CheckAsync("demo", "production")).Ready);
        Assert.DoesNotContain(value, File.ReadAllText(Directory.GetFiles(Path.Combine(_root, "workspace", ".security", "secret-bindings"))[0]));
        await provider.RevokeAsync(SecretScope.ForProject("demo"), "DATABASE_URL", null, SecretActor.Human("owner"));
        Assert.Equal("revoked", Assert.Single((await bindings.CheckAsync("demo", "production")).Missing).Reason);
    }

    /// <summary>
    /// AGT-3987 (F20 of AGT-3885): a new reference names the project id; a
    /// reference and a binding file written under the display name keep
    /// working; after a rename the project deploys with both.
    /// </summary>
    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rename_before_first_binding_read_keeps_the_legacy_deploy_secret(bool migrateAll)
    {
        var config = SecretConfig();
        var registry = new AgentStudio.Registry.ProjectRegistry(config,
            NullLogger<AgentStudio.Registry.ProjectRegistry>.Instance, clock: _clock);
        var record = registry.EnsureProjectForStorage(Path.Combine(_root, "workspace", "projects", "demo"),
            "demo", "ws-default", _clock);
        var (environments, _, _) = Build(registry: registry);
        var store = new BuiltInSecretStore(config, new ConfiguredKeyEncryptionKeySource(config, _ => null, _ => { }));
        var provider = new SecretProvider(store, new SecretAuditLog(config), new SecretValueScrubber(_clock), _clock,
            NullLogger<SecretProvider>.Instance, new SecretProjectKeys(registry));
        var value = "legacy-" + Guid.NewGuid().ToString("N");
        await provider.PutAsync(SecretScope.ForEnvironment("demo", "production"), "DATABASE_URL", value,
            SecretActor.Human("owner"));
        const string reference = "secret://demo/production/DATABASE_URL";
        new ProjectSecretBindings(config, provider, environments, _clock)
            .Bind("demo", "production", "DATABASE_URL", reference, "human:owner", "owner");
        var legacyFile = Assert.Single(Directory.GetFiles(Path.Combine(_root, "workspace", ".security", "secret-bindings")));
        registry.Rename(record.Id, "shop");
        // Restart both lookup services before the first read of the old binding.
        registry = new AgentStudio.Registry.ProjectRegistry(config,
            NullLogger<AgentStudio.Registry.ProjectRegistry>.Instance, clock: _clock);
        var bindings = new ProjectSecretBindings(config, provider, environments, _clock, new SecretProjectKeys(registry));
        Assert.True(File.Exists(legacyFile));
        if (migrateAll)
        {
            Assert.Equal(1, bindings.MigrateProjectKeys());
            Assert.Equal(0, bindings.MigrateProjectKeys());
        }
        var target = environments.Declarations("shop")!.Single(item => item.Id == "production");
        Assert.NotNull(environments.QueueDeployment("shop", target, _artifact, "owner", false));
        var job = environments.Claim("prod-host")!;
        Assert.True((await bindings.CheckAsync(job.Project, job.EnvironmentId)).Ready);
        Assert.False(File.Exists(legacyFile));
        var bound = bindings.ApprovedReferences(job.Project, job.EnvironmentId);
        var workload = new SecretWorkload(SecretWorkload.DeployJob, job.HostId, job.Project, job.EnvironmentId,
            job.SecretRefs, bound) { ProjectKeys = bindings.ProjectKeys(job.Project, bound) };
        Assert.Equal(value, (await provider.GetForWorkloadAsync(SecretReference.Parse(reference), workload, "deploy:production")).Value);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generated_telemetry_token_survives_rename_without_rotation(bool legacy)
    {
        var config = SecretConfig();
        var registry = new AgentStudio.Registry.ProjectRegistry(config,
            NullLogger<AgentStudio.Registry.ProjectRegistry>.Instance, clock: _clock);
        var project = registry.EnsureProjectForStorage(Path.Combine(_root, "workspace", "projects", "demo"),
            "demo", "ws-default", _clock);
        var (environments, _, _) = Build(registry: registry);
        var keys = new SecretProjectKeys(registry);
        var store = new BuiltInSecretStore(config, new ConfiguredKeyEncryptionKeySource(config, _ => null, _ => { }));
        var provider = new SecretProvider(store, new SecretAuditLog(config), new SecretValueScrubber(_clock), _clock,
            NullLogger<SecretProvider>.Instance, keys);
        var oldBindings = new ProjectSecretBindings(config, provider, environments, _clock, legacy ? null : keys);
        var security = new AccessSecurityStore(config, NullLogger<AccessSecurityStore>.Instance, _clock, projectKeys: legacy ? null : keys);
        var tokens = new AgentStudio.Telemetry.AccessStoreTelemetryIngestCredentials(security);
        var generator = new AgentStudio.Telemetry.DeployTelemetryCredentials(tokens, oldBindings, provider,
            new AgentStudio.Telemetry.TelemetryOptions(), _clock,
            NullLogger<AgentStudio.Telemetry.DeployTelemetryCredentials>.Instance);
        await generator.EnsureAsync("demo", "stage", CancellationToken.None);
        var name = DeployTelemetryVocabulary.SecretName;
        var original = Assert.Single((await provider.ListAsync()).Records);
        var token = Assert.Single(tokens.List("demo", "stage"));
        Assert.Equal(legacy ? "demo" : project.Id, token.Project);
        Assert.Equal(legacy ? "demo/stage" : project.Id + "/stage", original.Scope);
        registry.Rename(project.Id, "shop");
        var bindings = new ProjectSecretBindings(config, provider, environments, _clock, keys);
        security = new AccessSecurityStore(config, NullLogger<AccessSecurityStore>.Instance, _clock, projectKeys: keys);
        tokens = new AgentStudio.Telemetry.AccessStoreTelemetryIngestCredentials(security);
        generator = new AgentStudio.Telemetry.DeployTelemetryCredentials(tokens, bindings, provider,
            new AgentStudio.Telemetry.TelemetryOptions(), _clock,
            NullLogger<AgentStudio.Telemetry.DeployTelemetryCredentials>.Instance);
        await generator.EnsureAsync("shop", "stage", CancellationToken.None);
        var bound = bindings.ApprovedReferences("shop", "stage", [name], "stage");
        var workload = new SecretWorkload(SecretWorkload.DeployJob, "stage-host", "shop", "stage", [name], bound)
            { ProjectKeys = bindings.ProjectKeys("shop", bound) };
        var issued = await provider.GetForWorkloadAsync(SecretReference.Parse(bound[name]), workload, "deploy:stage");
        Assert.Equal("shop", tokens.Authenticate(issued.Value)!.Project);
        Assert.Equal(token.Id, Assert.Single(tokens.List("shop", "stage")).Id);
        Assert.Single((await provider.ListAsync()).Records);
        var applicationValue = "application-" + Guid.NewGuid().ToString("N");
        await provider.PutAsync(original.ParsedScope, "APPLICATION_SECRET", applicationValue, SecretActor.Human("owner"));
        var masker = new AgentStudio.Telemetry.CredentialTelemetryValueMasker(store, keys);
        var mask = await masker.ForEnvironmentAsync(new AgentStudio.Telemetry.TelemetryEnvironmentKey("shop", "stage"), CancellationToken.None);
        Assert.DoesNotContain(applicationValue, mask("application message " + applicationValue));
    }

    [Fact]
    public async Task Secret_references_use_the_project_id_and_a_renamed_project_still_deploys()
    {
        var config = SecretConfig();
        var registry = new AgentStudio.Registry.ProjectRegistry(config,
            NullLogger<AgentStudio.Registry.ProjectRegistry>.Instance, clock: _clock);
        var record = registry.EnsureProjectForStorage(Path.Combine(_root, "workspace", "projects", "demo"), "demo",
            "ws-default", _clock);
        var (environments, repo, _) = Build(registry: registry);
        var declaration = Path.Combine(repo, "docs", "deployments", "environments", "production.json");
        var production = JsonNode.Parse(File.ReadAllText(declaration))!;
        production["secretRefs"] = JsonSerializer.SerializeToNode(new[] { "DATABASE_URL", "API_KEY" });
        File.WriteAllText(declaration, production.ToJsonString());
        var keys = new SecretProjectKeys(registry);
        var provider = new SecretProvider(
            new BuiltInSecretStore(config, new ConfiguredKeyEncryptionKeySource(config, _ => null, _ => { })),
            new SecretAuditLog(config), new SecretValueScrubber(_clock), _clock,
            NullLogger<SecretProvider>.Instance, keys);

        // Before AGT-3987: the binding file and the reference name the display name.
        const string legacyReference = "secret://demo/production/DATABASE_URL";
        new ProjectSecretBindings(config, provider, environments, _clock)
            .Bind("demo", "production", "DATABASE_URL", legacyReference, "human:owner", "owner");
        var legacyValue = "legacy-" + Guid.NewGuid().ToString("N");
        await provider.PutAsync(SecretScope.ForEnvironment("demo", "production"), "DATABASE_URL", legacyValue,
            SecretActor.Human("owner"));
        var bindingFiles = Path.Combine(_root, "workspace", ".security", "secret-bindings");
        var legacyFile = Assert.Single(Directory.GetFiles(bindingFiles));

        var bindings = new ProjectSecretBindings(config, provider, environments, _clock, keys);
        var missing = Assert.Single((await bindings.CheckAsync("demo", "production")).Missing);
        Assert.Equal("API_KEY", missing.Name);
        var newReference = $"secret://{record.Id}/production/API_KEY";
        Assert.Equal(newReference, missing.Reference);
        Assert.False(File.Exists(legacyFile));
        Assert.Single(Directory.GetFiles(bindingFiles));
        var newValue = "current-" + Guid.NewGuid().ToString("N");
        await provider.PutAsync(SecretScope.ForEnvironment(record.Id, "production"), "API_KEY", newValue,
            SecretActor.Human("owner"));
        Assert.Equal(newReference, bindings.Bind("demo", "production", "API_KEY", missing.Reference,
            "human:owner", "owner").Reference);
        Assert.True((await bindings.CheckAsync("demo", "production")).Ready);

        registry.Rename(record.Id, "shop");

        var target = environments.Declarations("shop")!.Single(item => item.Id == "production");
        Assert.NotNull(environments.QueueDeployment("shop", target, _artifact, "owner", false));
        var job = environments.Claim("prod-host")!;
        Assert.Equal("shop", job.Project);
        Assert.True((await bindings.CheckAsync(job.Project, job.EnvironmentId, job.SecretRefs, job.EnvironmentKind!)).Ready);
        var leases = new SecretWorkloadLeases(environments,
            new RunLeaseService(NullLogger<RunLeaseService>.Instance, () => _clock.GetUtcNow().UtcDateTime),
            Scanner(config), bindings, new AccessSecurityStore(config, NullLogger<AccessSecurityStore>.Instance, _clock));
        var claimed = leases.FindClaimedDeployJob(job.Project, job.Id, job.LeaseToken!)!;
        Assert.Equal(legacyReference, claimed.SecretBindings!["DATABASE_URL"]);
        Assert.Equal(newReference, claimed.SecretBindings["API_KEY"]);
        var workload = new SecretWorkload(SecretWorkload.DeployJob, job.HostId, job.Project, job.EnvironmentId,
            claimed.SecretRefs, claimed.SecretBindings) { ProjectKeys = claimed.ProjectKeys };
        Assert.Equal(legacyValue, (await provider.GetForWorkloadAsync(SecretReference.Parse(legacyReference), workload,
            "deploy:production")).Value);
        Assert.Equal(newValue, (await provider.GetForWorkloadAsync(SecretReference.Parse(newReference), workload,
            "deploy:production")).Value);
        Assert.Equal("project-scope-denied", SecretAccessPolicy.ForWorkload(
            SecretReference.Parse("secret://other/production/API_KEY"), workload with
            {
                DeclaredReferences = new Dictionary<string, string> { ["API_KEY"] = "secret://other/production/API_KEY" },
            }, "deploy:production").Code);
    }

    [Fact]
    public async Task Production_binding_uses_declared_kind_when_environment_id_is_custom()
    {
        var (environments, repo, _) = Build();
        var declarations = Path.Combine(repo, "docs", "deployments", "environments");
        var original = Path.Combine(declarations, "production.json");
        var custom = Path.Combine(declarations, "live-eu.json");
        File.Move(original, custom);
        File.WriteAllText(custom, File.ReadAllText(custom).Replace("\"id\":\"production\"", "\"id\":\"live-eu\"", StringComparison.Ordinal));
        Assert.Equal("production", environments.Declarations("demo")!.Single(item => item.Id == "live-eu").Kind);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["Secrets:KeyFile"] = Path.Combine(_root, "keys", "secrets.kek"),
        }).Build();
        var provider = new SecretProvider(
            new BuiltInSecretStore(config, new ConfiguredKeyEncryptionKeySource(config, _ => null, _ => { })),
            new SecretAuditLog(config), new SecretValueScrubber(_clock), _clock,
            NullLogger<SecretProvider>.Instance);
        var bindings = new ProjectSecretBindings(config, provider, environments, _clock);
        const string reference = "secret://demo/live-eu/DATABASE_URL";

        Assert.Throws<SecretAccessDeniedException>(() => bindings.Bind("demo", "live-eu", "DATABASE_URL",
            reference, "human:owner", null));
        Assert.Equal("not-bound", Assert.Single((await bindings.CheckAsync("demo", "live-eu")).Missing).Reason);
        bindings.Bind("demo", "live-eu", "DATABASE_URL", reference, "human:owner", "owner");
        Assert.Equal(reference, bindings.ApprovedReferences("demo", "live-eu")["DATABASE_URL"]);
        Assert.Equal("not-found", Assert.Single((await bindings.CheckAsync("demo", "live-eu")).Missing).Reason);
    }

    [Fact]
    public async Task Claimed_job_uses_snapshot_names_and_kind_after_live_declaration_changes()
    {
        var (environments, repo, _) = Build();
        var config = SecretConfig();
        var provider = SecretProvider(config);
        var bindings = new ProjectSecretBindings(config, provider, environments, _clock);
        var target = environments.Declarations("demo")!.Single(item => item.Kind == "production");
        const string reference = "secret://demo/DATABASE_URL";
        bindings.Bind("demo", target.Id, "DATABASE_URL", reference, "human:owner", "owner");
        await provider.PutAsync(SecretScope.ForProject("demo"), "DATABASE_URL", "runtime-" + Guid.NewGuid().ToString("N"),
            SecretActor.Human("owner"));
        Assert.NotNull(environments.QueueDeployment("demo", target, _artifact, "owner", false));
        var job = environments.Claim("prod-host")!;
        Assert.Equal("production", job.EnvironmentKind);

        ChangeProductionDeclaration(repo, "stage", "NEW_KEY");
        Assert.Equal("not-bound", Assert.Single((await bindings.CheckAsync("demo", target.Id)).Missing).Reason);
        Assert.True((await bindings.CheckAsync(job.Project, job.EnvironmentId, job.SecretRefs, job.EnvironmentKind!)).Ready);

        var scanner = Scanner(config);
        var leases = new SecretWorkloadLeases(environments,
            new RunLeaseService(NullLogger<RunLeaseService>.Instance, () => _clock.GetUtcNow().UtcDateTime), scanner, bindings,
            new AccessSecurityStore(config, NullLogger<AccessSecurityStore>.Instance, _clock));
        var claimed = leases.FindClaimedDeployJob(job.Project, job.Id, job.LeaseToken!)!;
        Assert.Equal(["DATABASE_URL"], claimed.SecretRefs);
        Assert.Equal(reference, claimed.SecretBindings!["DATABASE_URL"]);
        Assert.False(claimed.SecretBindings.ContainsKey("NEW_KEY"));
        var workload = new SecretWorkload(SecretWorkload.DeployJob, job.HostId, job.Project, job.EnvironmentId,
            claimed.SecretRefs, claimed.SecretBindings);
        Assert.True(SecretAccessPolicy.ForWorkload(SecretReference.Parse(reference), workload, "deploy:production").Allowed);
        Assert.Equal("reference-not-declared", SecretAccessPolicy.ForWorkload(
            SecretReference.Parse("secret://demo/NEW_KEY"), workload, "deploy:production").Code);
    }

    [Fact]
    public async Task Legacy_production_job_keeps_approval_requirement_after_current_kind_changes()
    {
        var (environments, repo, _) = Build();
        var target = environments.Declarations("demo")!.Single(item => item.Kind == "production");
        Assert.NotNull(environments.QueueDeployment("demo", target, _artifact, "owner", false));
        var queueFile = Path.Combine(_root, "workspace", "deployments", "demo.json");
        var state = JsonNode.Parse(File.ReadAllText(queueFile))!;
        state["jobs"]![0]!.AsObject().Remove("environmentKind");
        File.WriteAllText(queueFile, state.ToJsonString());
        ChangeProductionDeclaration(repo, "stage", "DATABASE_URL");

        var config = SecretConfig();
        var bindings = new ProjectSecretBindings(config, SecretProvider(config), environments, _clock);
        bindings.Bind("demo", target.Id, "DATABASE_URL", "secret://demo/DATABASE_URL", "human:operator", null);
        var job = environments.Claim("prod-host")!;
        Assert.Equal("production", job.EnvironmentKind);
        Assert.Equal("production", environments.FindClaimedJob(job.Project, job.Id, job.LeaseToken!)!.EnvironmentKind);
        Assert.Equal("approval-required", Assert.Single((await bindings.CheckAsync(
            job.Project, job.EnvironmentId, job.SecretRefs, job.EnvironmentKind!)).Missing).Reason);
        Assert.Empty(bindings.ApprovedReferences(job.Project, job.EnvironmentId, job.SecretRefs, job.EnvironmentKind!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claimed_job_preflight_failure_returns_reportable_missing_references(bool providerFailure)
    {
        var (environments, _, _) = Build();
        var target = environments.Declarations("demo")!.Single(item => item.Kind == "production");
        Assert.NotNull(environments.QueueDeployment("demo", target, _artifact, "owner", false));
        var job = environments.Claim("prod-host")!;
        var config = providerFailure ? SecretConfig() : new ConfigurationBuilder().Build();
        ISecretProvider provider = providerFailure ? new FailingListingProvider() : SecretProvider(SecretConfig());
        var bindings = new ProjectSecretBindings(config, provider, environments, _clock);

        var result = await ProjectOperatorDashboardEndpoints.CompleteClaimAsync(job, _ => { }, bindings, CancellationToken.None);
        var returned = Assert.IsType<Ok<DeployJob>>(result).Value!;
        Assert.Equal(job.LeaseToken, returned.LeaseToken);
        Assert.Null(returned.SecretBindings);
        Assert.Equal("preflight-unavailable", Assert.Single(returned.MissingSecretRefs!).Reason);
        Assert.True(environments.Report(job.Project, job.Id, new DeployReportRequest(returned.LeaseToken!, false,
            "secret-reference-missing")));
    }

    [Fact]
    public async Task Health_only_retry_skips_secret_preflight()
    {
        var (environments, _, _) = Build();
        var target = environments.Declarations("demo")!.Single(item => item.Kind == "production");
        Assert.NotNull(environments.QueueDeployment("demo", target, _artifact, "owner", false, retryStep: "health"));
        var job = environments.Claim("prod-host")!;
        var bindings = new ProjectSecretBindings(SecretConfig(), new FailingListingProvider(), environments, _clock);

        var result = await ProjectOperatorDashboardEndpoints.CompleteClaimAsync(job, _ => { }, bindings, CancellationToken.None);
        var returned = Assert.IsType<Ok<DeployJob>>(result).Value!;
        Assert.Equal("health", returned.RetryStep);
        Assert.Null(returned.MissingSecretRefs);
        Assert.Null(returned.SecretBindings);
    }

    [Fact]
    public void PreviewDeclarationCanSpecifyItsOwnHostAndSecretReferences()
    {
        var (service, repo, _) = Build();
        var file = Path.Combine(repo, "docs", "deployments", "environments", "preview.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            id = "preview", name = "Preview", kind = "preview", targetHostId = "preview-host",
            address = "https://preview.internal", template = "static",
            destination = "/srv/agent-studio/previews", secretRefs = new[] { "TEST_DATA" },
        }));
        Git(repo, "add", "docs/deployments/environments/preview.json");
        Git(repo, "commit", "-m", "declare preview");
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        var preview = Assert.Single(service.DeclarationsAtCommit("demo", commit)!,
            declaration => declaration.Kind == "preview");
        Assert.Equal("preview-host", preview.TargetHostId);
        Assert.Equal(["TEST_DATA"], preview.SecretRefs);
        Assert.Equal("static", preview.Template);
    }

    [Fact]
    public async Task Preview_claim_leaves_secret_delivery_to_the_preview_run_zone()
    {
        var (service, repo, _) = Build();
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        var spec = new PreviewJobSpec("demo", "agt-3180", commit, "preview-host",
            "https://agt-3180.demo.preview.internal", "static", "/srv/agent-studio/previews/demo/agt-3180",
            ["npm run build"], ["TEST_DATA"], 8080)
        { SourceRepository = repo, SourceRef = commit, ArtifactPath = "dist" };
        service.QueuePreview(spec);
        var claimed = service.Claim("preview-host")!;
        var bindings = new ProjectSecretBindings(SecretConfig(), new FailingListingProvider(), service, _clock);

        var result = await ProjectOperatorDashboardEndpoints.CompleteClaimAsync(
            claimed, _ => { }, bindings, CancellationToken.None);
        var returned = Assert.IsType<Ok<DeployJob>>(result).Value!;
        Assert.Equal("preview", returned.EnvironmentKind);
        Assert.Equal(["TEST_DATA"], returned.SecretRefs);
        Assert.Null(returned.MissingSecretRefs);
    }

    [Fact]
    public void PreviewJobUsesTheNormalLeaseAndRequiresScreenshotAfterDeploy()
    {
        using var factory = QuotaFactory();
        var (quota, workspaceId) = QuotaFor(factory, new AgentStudio.Quota.QuotaLimits(null, null, 1));
        var (service, repo, _) = Build(quota: quota);
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        Assert.True(QueueGateRelease(service, _artifact, commit));
        var spec = new PreviewJobSpec("demo", "agt-3180", commit, "stage-host",
            "https://agt-3180.demo.preview.internal", "static", "/srv/agent-studio/previews/demo/agt-3180",
            ["npm run build"], ["TEST_DATA"], 8080)
        { SourceRepository = repo, SourceRef = commit, ArtifactPath = "dist" };
        var queued = service.QueuePreview(spec);
        Assert.Equal("preview", queued.Kind);
        Assert.Equal(commit, queued.SourceCommit);
        Assert.Equal(["TEST_DATA"], queued.SecretRefs);
        var claimed = service.Claim("stage-host", previewOnly: true)!;
        Assert.Equal(queued.Id, claimed.Id);
        Assert.False(service.Report("demo", claimed.Id, new DeployReportRequest(claimed.LeaseToken!, true, "health-ok")));
        Assert.False(service.Report("demo", claimed.Id, new DeployReportRequest(claimed.LeaseToken!, true, "health-ok",
            ScreenshotBase64: Convert.ToBase64String(PngFixture.Create(4097, 1)))));
        Assert.False(service.Report("demo", claimed.Id, new DeployReportRequest(claimed.LeaseToken!, true, "health-ok",
            ScreenshotBase64: Convert.ToBase64String(PngFixture.Create(1, 1)[..20]))));
        var png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4//8/AAX+Av4N70a4AAAAAElFTkSuQmCC";
        Assert.True(service.Report("demo", claimed.Id,
            new DeployReportRequest(claimed.LeaseToken!, true, "health-ok", ScreenshotBase64: png)));
        var ready = service.PreviewJob("demo", claimed.Id)!;
        Assert.Equal("healthy", ready.Status);
        Assert.NotNull(ready.ScreenshotUrl);
        Assert.NotNull(service.PreviewScreenshotPath("demo", "agt-3180"));
        Assert.Equal(1, quota.Snapshot(workspaceId).Usage.HostingSlots);
        _clock.Advance(TimeSpan.FromMinutes(1));
        service.ReconcileHostingSlots();
        Assert.Equal(1, quota.Snapshot(workspaceId).Usage.HostingSlots);
        var update = service.QueuePreview(spec);
        var updateClaim = service.Claim("stage-host", previewOnly: true)!;
        Assert.Equal(update.Id, updateClaim.Id);
        Assert.True(service.Report("demo", update.Id, new(updateClaim.LeaseToken!, true, "screenshot-unavailable")));
        var updated = service.PreviewJob("demo", update.Id)!;
        Assert.Equal("healthy", updated.Status);
        Assert.Equal("screenshot-unavailable", updated.Evidence);
        Assert.Null(updated.ScreenshotUrl);
        Assert.Null(service.PreviewScreenshotPath("demo", spec.CardKey));
        Assert.Null(service.Claim("stage-host", previewOnly: true));
        var removal = service.QueuePreviewRemoval(spec);
        Assert.Empty(removal.SecretRefs);
        var removalClaim = service.Claim("stage-host", previewOnly: true)!;
        Assert.Equal(removal.Id, removalClaim.Id);
        Assert.True(service.Report("demo", removal.Id,
            new DeployReportRequest(removalClaim.LeaseToken!, true, "health-ok")));
        Assert.Null(service.PreviewScreenshotPath("demo", "agt-3180"));
        Assert.Equal(0, quota.Snapshot(workspaceId).Usage.HostingSlots);
        Assert.Equal("standard", service.Claim("stage-host")!.Kind);
    }

    [Fact]
    public void PreviewRemovalReleasesItsHostingSlot()
    {
        using var factory = QuotaFactory();
        var (quota, workspaceId) = QuotaFor(factory, new AgentStudio.Quota.QuotaLimits(null, null, 1));
        var (service, repo, _) = Build(quota: quota);
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        var spec = new PreviewJobSpec("demo", "agt-3180", commit, "preview-host",
            "https://agt-3180.demo.preview.internal", "static", "/srv/agent-studio/previews/demo/agt-3180",
            [], [], 8080)
        { SourceRepository = repo, SourceRef = commit, ArtifactPath = "dist" };
        service.QueuePreview(spec);
        var deploy = service.Claim("preview-host")!;
        var png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4//8/AAX+Av4N70a4AAAAAElFTkSuQmCC";
        Assert.True(service.Report("demo", deploy.Id,
            new DeployReportRequest(deploy.LeaseToken!, true, "health-ok", ScreenshotBase64: png)));
        service.ReconcileHostingSlots();
        Assert.Equal(1, quota.Snapshot(workspaceId).Usage.HostingSlots);

        service.QueuePreviewRemoval(spec);
        var removal = service.Claim("preview-host")!;
        Assert.True(service.Report("demo", removal.Id,
            new DeployReportRequest(removal.LeaseToken!, true, "health-ok")));
        Assert.Null(service.PreviewScreenshotPath("demo", spec.CardKey));
        service.ReconcileHostingSlots();
        Assert.Equal(0, quota.Snapshot(workspaceId).Usage.HostingSlots);
    }

    [Fact]
    public void PreviewJobsCannotBeQueuedOrClaimedOnAProductionHost()
    {
        var (service, repo, _) = Build();
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        PreviewJobSpec Spec(string host) => new("demo", "agt-3180", commit, host,
            "https://agt-3180.demo.preview.internal", "static",
            "/srv/agent-studio/previews/demo/agt-3180", ["npm run build"], [], 8080)
        { SourceRepository = repo, SourceRef = commit, ArtifactPath = "dist" };

        Assert.Throws<InvalidOperationException>(() => service.QueuePreview(Spec("prod-host")));
        Assert.Throws<InvalidOperationException>(() => service.QueuePreviewRemoval(Spec("prod-host")));

        var queued = service.QueuePreview(Spec("preview-host"));
        var declaration = Path.Combine(repo, "docs", "deployments", "environments", "production.json");
        using var production = JsonDocument.Parse(File.ReadAllText(declaration));
        var values = production.RootElement.EnumerateObject()
            .ToDictionary(property => property.Name, property => (object?)property.Value.Clone());
        values["targetHostId"] = "preview-host";
        File.WriteAllText(declaration, JsonSerializer.Serialize(values));

        Assert.Null(service.Claim("preview-host"));
        Assert.Equal("queued", service.PreviewJob("demo", queued.Id)!.Status);
    }

    [Fact]
    public void ProjectNameWithSpaces_PersistsAndReadsEnvironmentState()
    {
        var (service, repo, _) = Build(project: "Operator Demo");
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        WriteReleaseEvidence("Operator Demo", _artifact, commit);
        Assert.True(service.RegisterGateArtifact("Operator Demo", _artifact, commit));
        Assert.True(service.QueueRelease("Operator Demo", _artifact, commit));
        Assert.Equal("stage", Assert.Single(service.Read("Operator Demo")!.Environments
            .Where(item => item.PendingArtifact is not null)).Declaration.Id);
        Assert.Equal("stage", service.Claim("stage-host")!.EnvironmentId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Federated_target_requires_runner_capability_and_keeps_its_mode_on_reclaim(bool schemaTwo)
    {
        var config = SecretConfig();
        const string prefix = "WorkloadIdentity:Targets:cluster:";
        config["WorkloadIdentity:IssuerUrl"] = "https://issuer.test/oidc";
        config[prefix + "CredentialMode"] = "federated";
        config[prefix + "Kind"] = "kubernetes";
        config[prefix + "Project"] = "demo";
        config[prefix + "Environment"] = "stage";
        config[prefix + "Audiences:0"] = "stage-deploy";
        config[prefix + "ClusterUrl"] = "https://cluster.test";
        config[prefix + "Namespace"] = "apps";
        config[prefix + "Deployment"] = "workload";
        config[prefix + "Container"] = "app";
        var scanner = Scanner(config);
        var service = new ProjectEnvironmentService(config, scanner,
            new GitService(NullLogger<GitService>.Instance, scanner, config),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config), _clock);
        var directory = Directory.CreateDirectory(Path.Combine(config["TaskRepository"]!, "deployments"));
        var job = new DeployJob("cloud-job", "demo", "stage", "stage-host", _artifact,
            schemaTwo ? "ssh-v2" : "container", "8181", null, [], 8080, null, "queued",
            _clock.GetUtcNow().UtcDateTime, EnvironmentKind: "stage")
        {
            SshSteps = schemaTwo
                ? [new ProjectDeployStep("container", "app", "stage-host", null, null, null, [], ["staging"])]
                : []
        };
        config["DeploySsh:Targets:stage-host:CredentialMode"] = "certificate";
        File.WriteAllText(Path.Combine(directory.FullName, "demo.json"),
            JsonSerializer.Serialize(new { jobs = new[] { job } }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Assert.Null(service.Claim(job.HostId));
        var first = service.Claim(job.HostId, federatedDeployCapability: FederatedDeployCredentials.Capability)!;
        Assert.Equal("federated", first.CredentialMode);
        Assert.Equal("short-lived", first.CredentialLifetime);
        Assert.Null(first.SshCredentialMode);
        Assert.Null(first.SshCredentialLifetime);
        Assert.Equal("stage-deploy", first.FederationTarget!.Audience);

        config[prefix + "CredentialMode"] = "stored-secret";
        _clock.Advance(ProjectEnvironmentService.LeaseDuration);
        Assert.Null(service.Claim(job.HostId));
        var reclaimed = service.Claim(job.HostId, federatedDeployCapability: FederatedDeployCredentials.Capability)!;
        Assert.Equal(first.FederationTarget, reclaimed.FederationTarget);
        Assert.NotEqual(first.LeaseToken, reclaimed.LeaseToken);
        Assert.False(service.Report("demo", job.Id, new(first.LeaseToken!, false, "federation-token-refused")));
        Assert.True(service.Report("demo", job.Id, new(reclaimed.LeaseToken!, false, "federation-token-refused")));
        using var persisted = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory.FullName, "demo.json")));
        var settled = Assert.Single(persisted.RootElement.GetProperty("jobs").EnumerateArray());
        Assert.Equal("federation-token-refused", settled.GetProperty("evidence").GetString());
    }

    [Fact]
    public void Certificate_target_requires_runner_capability_and_keeps_its_mode_on_reclaim()
    {
        var config = SecretConfig();
        config["DeploySsh:Targets:stage-host:CredentialMode"] = "certificate";
        var scanner = Scanner(config);
        var service = new ProjectEnvironmentService(config, scanner,
            new GitService(NullLogger<GitService>.Instance, scanner, config),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config), _clock);
        var directory = Directory.CreateDirectory(Path.Combine(config["TaskRepository"]!, "deployments"));
        var now = _clock.GetUtcNow().UtcDateTime;
        var job = new DeployJob("ssh-job", "demo", "stage", "stage-host", _artifact, "ssh-v2", "fixture", null,
            [], 0, null, "queued", now, EnvironmentKind: "stage")
        {
            SshSteps = [new ProjectDeployStep("container", "app", "stage-host", null, null, null, [], ["staging"])],
        };
        File.WriteAllText(Path.Combine(directory.FullName, "demo.json"),
            JsonSerializer.Serialize(new { jobs = new[] { job } }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Assert.Null(service.Claim(job.HostId));
        var first = service.Claim(job.HostId, sshCredentialCapability: SshDeployCredentials.CertificateCapability)!;
        Assert.Equal("certificate", first.SshCredentialMode);
        Assert.Equal("short-lived", first.SshCredentialLifetime);

        config["DeploySsh:Targets:stage-host:CredentialMode"] = "stored-key";
        _clock.Advance(ProjectEnvironmentService.LeaseDuration);
        Assert.Null(service.Claim(job.HostId));
        var reclaimed = service.Claim(job.HostId, sshCredentialCapability: SshDeployCredentials.CertificateCapability)!;
        Assert.Equal("certificate", reclaimed.SshCredentialMode);
        Assert.NotEqual(first.LeaseToken, reclaimed.LeaseToken);
    }

    [Fact]
    public void HostMove_RoutesClaimAndSshTargetToCurrentHostWithSnapshotPaths()
    {
        var (service, repo, _) = Build();
        var snapshot = service.Declarations("demo")!.Single(item => item.Id == "stage") with
        {
            SshSteps = [new ProjectDeployStep("container", "app", "stage-host", null, null, null,
                [], ["staging"]) { ComposeFile = "/srv/apps/web/compose.yml", Service = "web" }],
        };
        var declarationPath = Path.Combine(repo, "docs", "deployments", "environments", "stage.json");
        File.WriteAllText(declarationPath, File.ReadAllText(declarationPath)
            .Replace("stage-host", "new-host", StringComparison.Ordinal));

        var queued = service.QueueDeployment("demo", snapshot, _artifact, "operator", rollback: false);
        Assert.NotNull(queued);
        Assert.Equal("new-host", queued.HostId);
        // The executor runs a step only when its target is the claiming host (F8).
        Assert.Equal(("new-host", "/srv/apps/web/compose.yml", "web"),
            (Assert.Single(queued.SshSteps).Target, queued.SshSteps[0].ComposeFile, queued.SshSteps[0].Service));
        Assert.Null(service.Claim("stage-host"));
        var claimed = service.Claim("new-host");
        Assert.Equal("new-host", Assert.Single(claimed!.SshSteps).Target);
        Assert.Equal("stored-key", claimed.SshCredentialMode);
        Assert.Equal("long-lived", claimed.SshCredentialLifetime);
    }

    [Fact]
    public void Lease_renewal_keeps_claim_live_and_old_token_is_fenced_after_reclaim()
    {
        var (service, _, _) = Build();
        var stage = service.Declarations("demo")!.Single(item => item.Id == "stage") with
        {
            Template = "ssh-v2",
            SshSteps = [new ProjectDeployStep("container", "app", "stage-host", null, null, null,
                [], ["staging"]) { ComposeFile = "/srv/apps/web/compose.yml", Service = "web" }],
        };
        Assert.NotNull(service.QueueDeployment("demo", stage, _artifact, "operator", rollback: false));
        var first = service.Claim("stage-host")!;

        _clock.Advance(TimeSpan.FromMinutes(4));
        Assert.True(service.RenewClaim("demo", first.Id, first.LeaseToken!));
        _clock.Advance(TimeSpan.FromMinutes(4));
        Assert.NotNull(service.FindClaimedJob("demo", first.Id, first.LeaseToken!));
        Assert.Null(service.Claim("stage-host"));

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(service.RenewClaim("demo", first.Id, first.LeaseToken!));
        Assert.False(service.Report("demo", first.Id, new(first.LeaseToken!, true, "health-ok")));
        var restarted = service.Claim("stage-host")!;
        Assert.NotEqual(first.LeaseToken, restarted.LeaseToken);
        Assert.False(service.RenewClaim("demo", first.Id, first.LeaseToken!));
        Assert.True(service.RenewClaim("demo", restarted.Id, restarted.LeaseToken!));
    }

    [Fact]
    public void Legacy_runner_report_is_accepted_after_five_minutes_until_reclaim()
    {
        var (service, repo, _) = Build();
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        Assert.True(QueueGateRelease(service, _artifact, commit));
        var claimed = service.Claim("stage-host")!;
        Assert.Empty(claimed.SshSteps);
        _clock.Advance(TimeSpan.FromMinutes(6));

        Assert.True(service.Report("demo", claimed.Id, new(claimed.LeaseToken!, true, "health-ok")));
        Assert.Equal("healthy", service.Read("demo")!.Jobs.Single(item => item.Id == claimed.Id).Status);
    }

    [Fact]
    public void Reclaim_stops_after_three_claims()
    {
        var (service, repo, _) = Build();
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        Assert.True(QueueGateRelease(service, _artifact, commit));
        var first = service.Claim("stage-host")!;
        Assert.Equal(1, first.Claims);
        for (var expected = 2; expected <= 3; expected++)
        {
            _clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(expected, service.Claim("stage-host")!.Claims);
        }
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(service.Claim("stage-host"));
        var failed = service.Read("demo")!.Jobs.Single(item => item.Id == first.Id);
        Assert.Equal("failed", failed.Status);
        Assert.Equal("host-lost", failed.Evidence);
    }

    [Fact]
    public void ReleaseRequiresExactGateBuiltArtifactForCommit()
    {
        var (service, repo, _) = Build();
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        Assert.False(service.QueueRelease("demo", _artifact, commit));
        Assert.False(service.RegisterGateArtifact("demo", _artifact + "\n", commit));
        Assert.False(service.RegisterGateArtifact("demo", _artifact, commit));
        WriteReleaseEvidence("demo", _artifact, commit);
        Assert.True(service.RegisterGateArtifact("demo", _artifact, commit));
        Assert.False(service.QueueRelease("demo", "registry.example/other@sha256:" + new string('b', 64), commit));
        Assert.True(service.QueueRelease("demo", _artifact, commit));
    }

    [Fact]
    public void ReleaseCredentialCannotAttestImageWithoutIndependentBuildAndGateEvidence()
    {
        var (service, repo, _) = Build();
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        var directory = Path.Combine(_root, "release-evidence", commit);
        Assert.False(service.RegisterGateArtifact("demo", _artifact, commit));
        WriteReleaseEvidence("demo", _artifact, commit);
        File.WriteAllText(Path.Combine(directory, "full-gate.log"), "PROMOTION_FULL_GATE=failed\n");
        Assert.False(service.RegisterGateArtifact("demo", _artifact, commit));
        File.WriteAllText(Path.Combine(directory, "full-gate.log"), "PROMOTION_FULL_GATE=passed\n");
        File.WriteAllText(Path.Combine(directory, "release.tar.gz"), "different bytes");
        Assert.False(service.RegisterGateArtifact("demo", _artifact, commit));
        WriteReleaseEvidence("demo", _artifact, commit);
        Assert.True(service.RegisterGateArtifact("demo", _artifact, commit));
    }

    [Fact]
    public void GateRegistration_BindsDigestToProjectCommitRunTemplateAndBuilder()
    {
        var (service, repo, _) = Build();
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        WriteReleaseEvidence("demo", _artifact, commit);
        var registry = new ReleaseArtifactRegistry(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = Path.Combine(_root, "workspace"),
                ["Deploy:ReleaseEvidenceRoot"] = Path.Combine(_root, "release-evidence") }).Build());

        Assert.True(service.RegisterGateArtifact("demo", _artifact, commit, "build-runner"));
        var record = registry.Verified("demo", commit, _artifact, "container");
        Assert.NotNull(record);
        Assert.Equal(("release/test-gate", "build-runner", "external"),
            (record.GateRunId, record.BuilderIdentity, record.Location));
        Assert.Null(registry.Verified("other", commit, _artifact, "container"));
        Assert.Null(registry.Verified("demo", new string('b', 40), _artifact, "container"));
        Assert.Null(registry.Verified("demo", commit, _artifact, "static"));
        Assert.False(service.RegisterGateArtifact("demo", _artifact, commit, "different-builder"));
        Assert.True(service.CanQueueRelease("demo", _artifact, commit));

        var path = Directory.GetFiles(Path.Combine(_root, "workspace", "release-registry", "records"),
            "*.json", SearchOption.AllDirectories).Single();
        File.WriteAllText(path, File.ReadAllText(path).Replace("build-runner", "imposter", StringComparison.Ordinal));
        Assert.False(service.CanQueueRelease("demo", _artifact, commit));
    }

    [Fact]
    public void GateRegistration_RefusesEvidenceWithoutRunIdentity()
    {
        var (service, repo, _) = Build();
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        WriteReleaseEvidence("demo", _artifact, commit);
        var path = Path.Combine(_root, "release-evidence", commit, "promotion-record.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"gateRunId\":\"release/test-gate\",", "",
            StringComparison.Ordinal));
        Assert.False(service.RegisterGateArtifact("demo", _artifact, commit));
    }

    [Fact]
    public void BuiltInRegistry_StoresPackageByDigestAndRefusesChangedBytes()
    {
        var (service, repo, _) = Build();
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        var bytes = Encoding.UTF8.GetBytes("gate-built-release-for-" + commit);
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var artifact = "release-package@sha256:" + digest;
        WriteReleaseEvidence("demo", artifact, commit);
        Assert.True(service.RegisterGateArtifact("demo", artifact, commit, "build-runner"));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["TaskRepository"] = Path.Combine(_root, "workspace") }).Build();
        var registry = new ReleaseArtifactRegistry(config);
        var record = registry.Verified("demo", commit, artifact, "static");
        Assert.NotNull(record);
        var blob = registry.VerifiedBlob(record);
        Assert.NotNull(blob);
        Assert.Equal(bytes, File.ReadAllBytes(blob));
        Assert.False(service.QueueRelease("demo", artifact, commit)); // Both declared environments require a container.
        File.WriteAllText(blob, "changed");
        Assert.Null(registry.Verified("demo", commit, artifact, "static"));
        Assert.False(service.CanQueueRelease("demo", artifact, commit));
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    public async Task PromotionRoutes_AcceptRegistryDigestInRequestBody(string action)
    {
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskRepository"] = Path.Combine(_root, "workspace"),
                    ["Logging:BackendFile:LogDirectory"] = Path.Combine(_root, "logs"),
                    ["Security:Profile"] = "local",
                }));
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var password = $"test-{Guid.NewGuid():N}!";
        using var bootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap", new
        {
            username = "local.owner", password, displayName = "Local Owner",
        });
        bootstrap.EnsureSuccessStatusCode();
        var auth = await bootstrap.Content.ReadFromJsonAsync<AuthStatusResponse>();
        client.DefaultRequestHeaders.Add("X-CSRF-Token", auth!.CsrfToken);

        using var response = await client.PostAsJsonAsync(
            $"/api/projects/demo/environments/promotions/{action}",
            new PromotionDecisionRequest(_artifact));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("Promotion is not pending", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task GateReleaseRoute_RequiresDedicatedReleaseScope()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskRepository"] = Path.Combine(_root, "network-workspace"),
                    ["Security:Profile"] = "networked",
                    ["AllowedHosts"] = "studio.test",
                }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test") });
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var body = new GateArtifactRequest("demo", _artifact, new string('a', 40));
        var engineEnrollment = security.CreateEnrollment(new RunnerEnrollmentRequest("engine",
            [RunnerScopes.Orchestration], null, null));
        var engine = security.EnrollRunner(engineEnrollment.Code);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", engine.Secret);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/deploy/gate-releases", body)).StatusCode);
        var deployEnrollment = security.CreateEnrollment(new RunnerEnrollmentRequest("deploy",
            [RunnerScopes.Deploy], null, null));
        var deploy = security.EnrollRunner(deployEnrollment.Code);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", deploy.Secret);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/deploy/gate-releases", body)).StatusCode);
        var releaseEnrollment = security.CreateEnrollment(new RunnerEnrollmentRequest("release-gate",
            [RunnerScopes.Release], null, null));
        var release = security.EnrollRunner(releaseEnrollment.Code);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", release.Secret);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("/api/deploy/gate-releases", body)).StatusCode);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task GateReleaseRoute_LocalProfileAuthenticatesOnlyTheReleaseCredential()
    {
        const string project = "Operator Demo";
        var (_, repo, watch) = Build(project: project);
        WriteDeliveryOff(repo);
        Git(repo, "add", ".");
        Git(repo, "commit", "-m", "declarations");
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        WriteReleaseEvidence(project, _artifact, commit);
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
            builder.UseSetting("Deploy:ReleaseEvidenceRoot", Path.Combine(_root, "release-evidence"));
            builder.UseSetting("WatchPaths:0:Name", project);
            builder.UseSetting("WatchPaths:0:Path", watch);
            builder.UseSetting("WatchPaths:0:RootPath", repo);
            builder.UseSetting("WatchPaths:0:RepositoryPath", repo);
            builder.UseSetting("Security:Profile", "local");
            builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<AgentStudio.Integration.PostMergeRunStore>();
                services.AddSingleton(new AgentStudio.Integration.PostMergeRunStore(Path.Combine(_root, "post-merge")));
                services.RemoveAll<AgentStudio.Gates.TestQuarantineStore>();
                services.AddSingleton(new AgentStudio.Gates.TestQuarantineStore(Path.Combine(_root, "test-quarantines")));
            });
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var request = new GateArtifactRequest(project, _artifact, commit);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/deploy/gate-releases", request)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid-credential");
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/deploy/gate-releases", request)).StatusCode);
        var deploy = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest("deploy-only",
            [RunnerScopes.Deploy], null, null)).Code);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", deploy.Secret);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/deploy/gate-releases", request)).StatusCode);
        var builder = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest("release-builder",
            [RunnerScopes.Release], null, null)).Code);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", builder.Secret);
        using var accepted = await client.PostAsJsonAsync("/api/deploy/gate-releases", request);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var registered = factory.Services.GetRequiredService<ReleaseArtifactRegistry>()
            .Verified(project, commit, _artifact, "container");
        Assert.Equal(builder.Runner.Id, registered?.BuilderIdentity);
        Assert.Equal(project, factory.Services.GetRequiredService<ProjectEnvironmentService>()
            .Claim("stage-host", requireVerifiedRelease: true)?.Project);
    }

    [Theory]
    [InlineData(0, new[] { "dev", "stage", "production" })]
    [InlineData(150, new[] { "stage", "dev", "production" })]
    [InlineData(null, new[] { "stage", "production", "dev" })]
    public void DeclarationOrder_PlacesAnOtherEnvironmentInTheLifecycle(int? order, string[] expected)
    {
        var (service, repo, _) = Build();
        File.WriteAllText(Path.Combine(repo, "docs", "deployments", "environments", "dev.json"), JsonSerializer.Serialize(new
        {
            id = "dev", name = "Dev", kind = "other", order, targetHostId = "dev-host",
            address = "https://dev.example", template = "container", destination = "8083",
        }));
        var declarations = service.Declarations("demo")!;
        Assert.Equal(expected, declarations.Select(item => item.Id));
        Assert.Equal(order, declarations.Single(item => item.Id == "dev").Order);
        // Only an explicit order puts an other kind into the release lifecycle.
        Assert.Equal(expected.Where(id => id != "dev" || order is not null),
            DeployService.MapEnvironments("demo", declarations).Select(item => item.Id));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1001")]
    [InlineData("1.5")]
    [InlineData("\"first\"")]
    public void DeclarationOrder_MustBeAWholeNumberInRange(string order)
    {
        var (service, repo, _) = Build();
        File.WriteAllText(Path.Combine(repo, "docs", "deployments", "environments", "dev.json"),
            "{\"id\":\"dev\",\"name\":\"Dev\",\"kind\":\"other\",\"order\":" + order
            + ",\"targetHostId\":\"dev-host\",\"address\":\"https://dev.example\",\"template\":\"container\","
            + "\"destination\":\"8083\"}");
        Assert.Contains("order must be", Assert.Throws<JsonException>(() => service.Declarations("demo")).Message);
    }

    [Fact]
    public void StageDeclaration_RequiresHealthUrl()
    {
        var (service, repo, _) = Build();
        var stage = Path.Combine(repo, "docs", "deployments", "environments", "stage.json");
        File.WriteAllText(stage, JsonSerializer.Serialize(new
        {
            id = "stage", name = "Stage", kind = "stage", targetHostId = "stage-host",
            address = "https://stage.example", template = "container", destination = "8081",
        }));
        Assert.Contains("health URL", Assert.Throws<JsonException>(() => service.Declarations("demo")).Message);
    }

    [Fact]
    public void ClaimedJob_IsFoundForSecretIssuanceOnlyWithItsLeaseUntilReportedOrStale()
    {
        var (service, repo, _) = Build();
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        Assert.True(QueueGateRelease(service, _artifact, commit));
        var stage = service.Claim("stage-host")!;

        Assert.Equal(stage.Id, service.FindClaimedJob("demo", stage.Id, stage.LeaseToken!)!.Id);
        Assert.Null(service.FindClaimedJob("demo", stage.Id, "other-token"));
        Assert.Null(service.FindClaimedJob("../demo", stage.Id, stage.LeaseToken!));
        _clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Null(service.FindClaimedJob("demo", stage.Id, stage.LeaseToken!));

        var reclaimed = service.Claim("stage-host")!;
        Assert.True(service.Report("demo", reclaimed.Id, new(reclaimed.LeaseToken!, true, "health-ok")));
        Assert.Null(service.FindClaimedJob("demo", reclaimed.Id, reclaimed.LeaseToken!));
    }

    [Fact]
    public void BrokenDeclaration_IsAJsonError_AndDeclarationFilesKeepTheValidOnes()
    {
        var (service, repo, _) = Build();
        var stage = Path.Combine(repo, "docs", "deployments", "environments", "stage.json");
        foreach (var (broken, message) in new[]
        {
            (JsonSerializer.Serialize(new { id = "stage", kind = "stage" }), "requires targetHostId"),
            (JsonSerializer.Serialize(new { id = "stage", kind = "stage", targetHostId = "h", template = "container", destination = "8081", healthUrl = "https://stage.example/health", name = 5 }), "name must be a string"),
            (JsonSerializer.Serialize(new { id = "stage", kind = "stage", targetHostId = "h", template = "container", secretRefs = "X" }),
                "secretRefs must be an array"),
            ("[]", "must be a JSON object"),
        })
        {
            File.WriteAllText(stage, broken);
            Assert.Contains(message, Assert.Throws<JsonException>(() => service.Declarations("demo")).Message);
            var files = service.DeclarationFiles("demo")!;
            Assert.Equal(["production", "stage"], files.Select(item => item.EnvironmentId));
            Assert.NotNull(files[0].Declaration);
            Assert.Null(files[1].Declaration);
            Assert.Contains(message, files[1].Error);
        }
    }

    [Theory]
    [InlineData("DB-URL", "DB.URL")]
    [InlineData("Db_url", "DB_URL")]
    public void Colliding_secret_names_make_environment_declaration_unusable(string first, string second)
    {
        var (service, repo, _) = Build();
        var stage = Path.Combine(repo, "docs", "deployments", "environments", "stage.json");
        var declaration = JsonNode.Parse(File.ReadAllText(stage))!;
        declaration["secretRefs"] = JsonSerializer.SerializeToNode(new[] { first, second });
        File.WriteAllText(stage, declaration.ToJsonString());

        Assert.Contains("same container variable", Assert.Throws<JsonException>(() => service.Declarations("demo")).Message);
        Assert.Null(service.DeclarationFiles("demo")!.Single(item => item.EnvironmentId == "stage").Declaration);
    }

    [Fact]
    public void Release_Stages_ThenApprovesExactArtifact_AndCanRollBack()
    {
        var (service, repo, watch) = Build();
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        var folder = Path.Combine(watch, "completed", "card");
        IntegrationVerificationStore.Write(folder, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified, Sha = commit, IntegrationBranch = "develop",
            RecordedAtUtc = _clock.GetUtcNow(),
        });
        Assert.True(QueueGateRelease(service, _artifact, commit));
        Assert.False(service.QueueRelease("demo", _artifact, commit));
        var stage = service.Claim("stage-host");
        Assert.NotNull(stage);
        Assert.Equal("stage", stage!.EnvironmentId);
        Assert.True(service.Report("demo", stage.Id, new(stage.LeaseToken!, true, "health-ok")));
        Assert.Equal("pending", Assert.Single(service.Read("demo")!.Promotions).Status);
        Assert.True(service.Decide("demo", _artifact, true, "operator"));
        var production = service.Claim("prod-host");
        Assert.NotNull(production);
        Assert.Equal(_artifact, production!.Artifact);
        Assert.Equal(["DATABASE_URL"], production.SecretRefs);
        Assert.True(service.Report("demo", production.Id, new(production.LeaseToken!, true, "health-ok")));
        Assert.Equal(_artifact, service.Read("demo")!.Environments.Single(item => item.Declaration.Id == "production").DeployedArtifact);
        Assert.False(service.Rollback("demo", "production", "operator"));
    }

    [Fact]
    public void FailedProductionHealth_QueuesPreviousArtifact_AndRedactsHostEvidence()
    {
        var (service, repo, watch) = Build();
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        IntegrationVerificationStore.Write(Path.Combine(watch, "card"), new IntegrationVerificationRecord
        { State = IntegrationVerificationStates.Verified, Sha = commit, IntegrationBranch = "develop" });
        var first = "registry.example/app@sha256:" + new string('b', 64);
        Deploy(first);
        Deploy(_artifact, failProduction: true);
        var rollback = service.Claim("prod-host");
        Assert.NotNull(rollback);
        Assert.Equal(first, rollback!.Artifact);
        Assert.True(service.Report("demo", rollback.Id, new(rollback.LeaseToken!, true, "health-ok")));
        var response = JsonSerializer.Serialize(service.Read("demo"));
        Assert.DoesNotContain("sensitive-value", response);
        Assert.DoesNotContain("raw-host-secret", response);
        Assert.Contains("health-ok", response);

        void Deploy(string artifact, bool failProduction = false)
        {
            Assert.True(QueueGateRelease(service, artifact, commit));
            var stage = service.Claim("stage-host")!;
            Assert.True(service.Report("demo", stage.Id, new(stage.LeaseToken!, true, "health-ok")));
            Assert.True(service.Decide("demo", artifact, true, "operator"));
            var production = service.Claim("prod-host")!;
            Assert.True(service.Report("demo", production.Id,
                new(production.LeaseToken!, !failProduction, "raw-host-secret=sensitive-value")));
        }
    }

    [Fact]
    public void OlderGuidedFailure_DoesNotQueueRollbackAfterNewerManualRollbackCompleted()
    {
        var (service, _, _) = Build();
        var stage = service.Declarations("demo")!.Single(item => item.Id == "stage");
        var first = "registry.example/app@sha256:" + new string('b', 64);
        var initial = service.QueueDeployment("demo", stage, first, "owner", rollback: false)!;
        var initialClaim = service.Claim("stage-host")!;
        Assert.Equal(initial.Id, initialClaim.Id);
        Assert.True(service.Report("demo", initial.Id, new(initialClaim.LeaseToken!, true, "health-ok")));

        var failed = service.QueueDeployment("demo", stage with { GuidedFailure = true }, _artifact,
            "owner", rollback: false)!;
        var failedClaim = service.Claim("stage-host")!;
        Assert.True(service.Report("demo", failed.Id,
            new(failedClaim.LeaseToken!, false, "health-http-failed")));
        var manual = service.QueueDeployment("demo", stage, first, "owner", rollback: true)!;
        var manualClaim = service.Claim("stage-host")!;
        Assert.True(service.Report("demo", manual.Id, new(manualClaim.LeaseToken!, true, "health-ok")));

        Assert.True(service.RollbackFailedJob("demo", failed.Id));
        Assert.Null(service.Claim("stage-host"));
        var jobs = service.Read("demo")!.Environments.Single(item => item.Declaration.Id == "stage");
        Assert.Equal(first, jobs.DeployedArtifact);
        Assert.Null(jobs.PendingArtifact);
        Assert.Equal("rolled-back", jobs.History[0].Status);
    }

    [Fact]
    public void Reject_PreventsProductionClaim_AndManualRollbackUsesPreviousDigest()
    {
        var (service, repo, watch) = Build();
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        IntegrationVerificationStore.Write(Path.Combine(watch, "card"), new IntegrationVerificationRecord
        { State = IntegrationVerificationStates.Verified, Sha = commit, IntegrationBranch = "develop" });
        var first = "registry.example/app@sha256:" + new string('b', 64);
        var second = "registry.example/app@sha256:" + new string('c', 64);
        foreach (var artifact in new[] { first, second })
        {
            Assert.True(QueueGateRelease(service, artifact, commit));
            var stage = service.Claim("stage-host")!;
            Assert.True(service.Report("demo", stage.Id, new(stage.LeaseToken!, true, "health-ok")));
            Assert.True(service.Decide("demo", artifact, true, "operator"));
            var production = service.Claim("prod-host")!;
            Assert.True(service.Report("demo", production.Id, new(production.LeaseToken!, true, "health-ok")));
        }
        Assert.True(QueueGateRelease(service, _artifact, commit));
        var rejectedStage = service.Claim("stage-host")!;
        Assert.True(service.Report("demo", rejectedStage.Id, new(rejectedStage.LeaseToken!, true, "health-ok")));
        Assert.True(service.Decide("demo", _artifact, false, "operator"));
        Assert.Null(service.Claim("prod-host"));
        Assert.True(service.Rollback("demo", "production", "operator"));
        var rollback = service.Claim("prod-host")!;
        Assert.Equal(first, rollback.Artifact);
        Assert.True(rollback.IsRollback);
        Assert.Equal("operator", rollback.RequestedBy);
        Assert.True(service.Report("demo", rollback.Id, new(rollback.LeaseToken!, true, "health-ok")));
        Assert.Equal("rolled-back", service.Read("demo")!.Environments.Single(item => item.Declaration.Id == "production").History[0].Status);
    }

    [Fact]
    public void TimedApproval_NeverQueuesProductionWithoutAPerson()
    {
        var (service, repo, watch) = Build(timedApproval: true);
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        IntegrationVerificationStore.Write(Path.Combine(watch, "card"), new IntegrationVerificationRecord
        { State = IntegrationVerificationStates.Verified, Sha = commit, IntegrationBranch = "develop" });
        var first = "registry.example/app@sha256:" + new string('b', 64);
        Assert.True(QueueGateRelease(service, first, commit));
        var firstStage = service.Claim("stage-host")!;
        Assert.True(service.Report("demo", firstStage.Id, new(firstStage.LeaseToken!, true, "health-ok")));
        // First production promotion always needs a person.
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal("pending", service.Read("demo")!.Promotions.Last().Status);
        Assert.True(service.Decide("demo", first, true, "operator"));
        var firstProduction = service.Claim("prod-host")!;
        Assert.True(service.Report("demo", firstProduction.Id, new(firstProduction.LeaseToken!, true, "health-ok")));
        Assert.True(QueueGateRelease(service, _artifact, commit));
        var stage = service.Claim("stage-host")!;
        Assert.True(service.Report("demo", stage.Id, new(stage.LeaseToken!, true, "health-ok")));
        // BD-1: production always waits for a person, also under the timed rule.
        _clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal("pending", service.Read("demo")!.Promotions.Last().Status);
        Assert.Null(service.Claim("prod-host"));
        Assert.True(service.Decide("demo", _artifact, true, "operator"));
        Assert.Equal(_artifact, service.Claim("prod-host")!.Artifact);
    }

    [Fact]
    public void Hosting_slots_admit_deploys_meter_jobs_and_free_on_stop()
    {
        using var factory = QuotaFactory();
        var (quota, workspaceId) = QuotaFor(factory, new AgentStudio.Quota.QuotaLimits(null, null, 1));
        var (service, repo, watch) = Build(quota: quota);
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        IntegrationVerificationStore.Write(Path.Combine(watch, "card"), new IntegrationVerificationRecord
        { State = IntegrationVerificationStates.Verified, Sha = commit, IntegrationBranch = "develop" });

        Assert.True(QueueGateRelease(service, _artifact, commit));
        var stage = service.Claim("stage-host")!;
        Assert.True(stage.ReservedSlot);
        _clock.Advance(TimeSpan.FromMinutes(3));
        Assert.True(service.Report("demo", stage.Id, new(stage.LeaseToken!, true, "health-ok")));
        var running = quota.Snapshot(workspaceId);
        Assert.Equal(1, running.Usage.HostingSlots);
        Assert.Equal(0.05m, running.Usage.ComputeCoreHours);

        // Production is not running yet and the only slot is taken by stage.
        var refused = Assert.Throws<DeployQuotaRefusedException>(() => service.Decide("demo", _artifact, true, "operator"));
        Assert.Contains("All 1 hosting slots are in use", refused.Message, StringComparison.Ordinal);
        Assert.Equal("pending", Assert.Single(service.Read("demo")!.Promotions).Status);

        Assert.True(service.Stop("demo", "stage", "operator"));
        // The stop waits for the stage host; until it acknowledges, the environment keeps its slot.
        Assert.Equal(1, quota.Snapshot(workspaceId).Usage.HostingSlots);
        var stop = service.Claim("stage-host")!;
        Assert.True(stop.IsStop);
        Assert.True(service.Report("demo", stop.Id, new(stop.LeaseToken!, true, "stop-ok")));
        Assert.Equal(0, quota.Snapshot(workspaceId).Usage.HostingSlots);
        Assert.Equal("stopped", service.Read("demo")!.Environments.Single(item => item.Declaration.Id == "stage").Health);
        Assert.True(service.Decide("demo", _artifact, true, "operator"));
        var production = service.Claim("prod-host")!;
        Assert.True(service.Report("demo", production.Id, new(production.LeaseToken!, true, "health-ok")));
        Assert.Equal(1, quota.Snapshot(workspaceId).Usage.HostingSlots);
    }

    [Fact]
    public void Deploy_claim_waits_at_the_slot_boundary_and_a_failed_first_deploy_returns_its_slot()
    {
        using var factory = QuotaFactory();
        var (quota, workspaceId) = QuotaFor(factory, new AgentStudio.Quota.QuotaLimits(null, null, 1));
        var (service, repo, watch) = Build(quota: quota);
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        IntegrationVerificationStore.Write(Path.Combine(watch, "card"), new IntegrationVerificationRecord
        { State = IntegrationVerificationStates.Verified, Sha = commit, IntegrationBranch = "develop" });
        Assert.True(QueueGateRelease(service, _artifact, commit));
        // Another deploy takes the last slot between queueing and claiming.
        Assert.True(quota.ReserveProjectEnvironment("demo", "website"));

        Assert.Null(service.Claim("stage-host"));
        Assert.Equal("queued", Assert.Single(service.Read("demo")!.Jobs).Status);

        quota.SetProjectEnvironment("demo", "website", false);
        var stage = service.Claim("stage-host")!;
        Assert.True(service.Report("demo", stage.Id, new(stage.LeaseToken!, false, "health-http-failed")));
        Assert.Equal(0, quota.Snapshot(workspaceId).Usage.HostingSlots);
    }

    [Fact]
    public void Healthy_deploy_keeps_its_slot_through_the_minute_reconciliation()
    {
        using var factory = QuotaFactory();
        var (quota, workspaceId) = QuotaFor(factory, new AgentStudio.Quota.QuotaLimits(null, null, 1));
        var (service, repo, watch) = Build(quota: quota);
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        IntegrationVerificationStore.Write(Path.Combine(watch, "card"), new IntegrationVerificationRecord
        { State = IntegrationVerificationStates.Verified, Sha = commit, IntegrationBranch = "develop" });
        Assert.True(QueueGateRelease(service, _artifact, commit));
        var stage = service.Claim("stage-host")!;
        Assert.True(stage.ReservedSlot);
        Assert.True(service.Report("demo", stage.Id, new(stage.LeaseToken!, true, "health-ok")));

        // The report settled the reservation; the running environment now holds the slot.
        Assert.False(Assert.Single(service.Read("demo")!.Jobs).ReservedSlot);
        for (var minute = 0; minute < 10; minute++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            service.ReconcileHostingSlots();
        }
        Assert.Equal(1, quota.Snapshot(workspaceId).Usage.HostingSlots);
        Assert.Equal("healthy", service.Read("demo")!.Environments.Single(item => item.Declaration.Id == "stage").Health);
    }

    [Fact]
    public void Unconfirmed_stop_leaves_the_environment_running_and_its_slot_occupied()
    {
        using var factory = QuotaFactory();
        var (quota, workspaceId) = QuotaFor(factory, new AgentStudio.Quota.QuotaLimits(null, null, 1));
        var (service, repo, watch) = Build(quota: quota);
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        IntegrationVerificationStore.Write(Path.Combine(watch, "card"), new IntegrationVerificationRecord
        { State = IntegrationVerificationStates.Verified, Sha = commit, IntegrationBranch = "develop" });
        Assert.True(QueueGateRelease(service, _artifact, commit));
        var stage = service.Claim("stage-host")!;
        Assert.True(service.Report("demo", stage.Id, new(stage.LeaseToken!, true, "health-ok")));

        Assert.True(service.Stop("demo", "stage", "operator"));
        Assert.False(service.Stop("demo", "stage", "operator"));
        // Another host cannot claim the stop, and an unclaimed stop changes nothing.
        Assert.Null(service.Claim("prod-host"));
        service.ReconcileHostingSlots();
        Assert.Equal(1, quota.Snapshot(workspaceId).Usage.HostingSlots);
        Assert.Equal("healthy", service.Read("demo")!.Environments.Single(item => item.Declaration.Id == "stage").Health);

        // The host fails the stop: still running and counted.
        var failed = service.Claim("stage-host")!;
        Assert.True(service.Report("demo", failed.Id, new(failed.LeaseToken!, false, "stop-failed")));
        Assert.Equal(1, quota.Snapshot(workspaceId).Usage.HostingSlots);
        Assert.Equal("healthy", service.Read("demo")!.Environments.Single(item => item.Declaration.Id == "stage").Health);

        // A claimed stop whose host never reports is lost without stopping anything.
        Assert.True(service.Stop("demo", "stage", "operator"));
        Assert.True(service.Claim("stage-host")!.IsStop);
        _clock.Advance(ProjectEnvironmentService.HostLostAfter + TimeSpan.FromMinutes(1));
        service.ReconcileHostingSlots();
        Assert.Null(service.Claim("stage-host"));
        Assert.Equal(1, quota.Snapshot(workspaceId).Usage.HostingSlots);
        Assert.Equal("healthy", service.Read("demo")!.Environments.Single(item => item.Declaration.Id == "stage").Health);
    }

    [Fact]
    public void Stop_settles_an_abandoned_redeploy_before_the_host_claims_the_stop()
    {
        using var factory = QuotaFactory();
        var (quota, _) = QuotaFor(factory, new AgentStudio.Quota.QuotaLimits(null, null, 1));
        var (service, repo, watch) = Build(quota: quota);
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        IntegrationVerificationStore.Write(Path.Combine(watch, "card"), new IntegrationVerificationRecord
        { State = IntegrationVerificationStates.Verified, Sha = commit, IntegrationBranch = "develop" });
        Assert.True(QueueGateRelease(service, _artifact, commit));
        var first = service.Claim("stage-host")!;
        Assert.True(service.Report("demo", first.Id, new(first.LeaseToken!, true, "health-ok")));

        var stage = service.Declarations("demo")!.Single(item => item.Id == "stage");
        Assert.NotNull(service.QueueDeployment("demo", stage, _artifact, "operator", rollback: false));
        var redeploy = service.Claim("stage-host")!;
        _clock.Advance(ProjectEnvironmentService.HostLostAfter + TimeSpan.FromSeconds(1));

        Assert.True(service.Stop("demo", "stage", "operator"));
        var lost = service.Read("demo")!.Jobs.Single(job => job.Id == redeploy.Id);
        Assert.Equal("failed", lost.Status);
        Assert.Equal("host-lost", lost.Evidence);
        Assert.False(service.Report("demo", redeploy.Id, new(redeploy.LeaseToken!, true, "health-ok")));
        // The slot ledger is authoritative here. The usage snapshot may still have a
        // cached project inventory after the fake clock jumps across the host lease.
        Assert.Equal([ProjectEnvironmentService.SlotKey("stage")], quota.ProjectEnvironmentIds("demo"));

        var stop = service.Claim("stage-host")!;
        Assert.True(stop.IsStop);
        Assert.True(service.Report("demo", stop.Id, new(stop.LeaseToken!, true, "stop-ok")));
        Assert.Equal("stopped", service.Read("demo")!.Environments.Single(item => item.Declaration.Id == "stage").Health);
        Assert.Empty(quota.ProjectEnvironmentIds("demo"));
    }

    [Fact]
    public void Expired_unreported_deploy_claim_gives_its_slot_back_and_reading_changes_no_slot()
    {
        using var factory = QuotaFactory();
        var (quota, workspaceId) = QuotaFor(factory, new AgentStudio.Quota.QuotaLimits(null, null, 1));
        var (service, repo, watch) = Build(quota: quota);
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        IntegrationVerificationStore.Write(Path.Combine(watch, "card"), new IntegrationVerificationRecord
        { State = IntegrationVerificationStates.Verified, Sha = commit, IntegrationBranch = "develop" });
        Assert.True(QueueGateRelease(service, _artifact, commit));
        Assert.True(service.Claim("stage-host")!.ReservedSlot);
        // A slot of a declaration that no longer exists stays until the reconciliation, not the GET read.
        quota.SetProjectEnvironment("demo", ProjectEnvironmentService.SlotKey("retired"), true);

        service.Read("demo");
        Assert.Equal(2, quota.Snapshot(workspaceId).Usage.HostingSlots);
        service.ReconcileHostingSlots();
        Assert.Equal(1, quota.Snapshot(workspaceId).Usage.HostingSlots);

        // The deploy host never reports; after the five-minute lease the reservation is released.
        _clock.Advance(TimeSpan.FromMinutes(6));
        service.ReconcileHostingSlots();
        Assert.Equal(0, quota.Snapshot(workspaceId).Usage.HostingSlots);
        Assert.False(Assert.Single(service.Read("demo")!.Jobs).ReservedSlot);
        // A later claim of the same job reserves the slot again.
        Assert.True(service.Claim("stage-host")!.ReservedSlot);
        Assert.Equal(1, quota.Snapshot(workspaceId).Usage.HostingSlots);
    }

    [Fact]
    public void Upgrade_reconstructs_running_environment_slots_before_a_new_limit_admits_work()
    {
        using var factory = QuotaFactory();
        var (quota, workspaceId) = QuotaFor(factory, null);
        var (service, repo, watch) = Build(quota: quota);
        var commit = Git(repo, "rev-parse", "HEAD").Trim();
        IntegrationVerificationStore.Write(Path.Combine(watch, "card"), new IntegrationVerificationRecord
        { State = IntegrationVerificationStates.Verified, Sha = commit, IntegrationBranch = "develop" });
        Assert.True(QueueGateRelease(service, _artifact, commit));
        var deployments = Path.Combine(_root, "workspace", "deployments");
        var deployRecords = Path.Combine(deployments, "deploy-records.json");
        var releaseObservations = Path.Combine(deployments, "studio-release-observations.json");
        const string siblingState = "[]";
        File.WriteAllText(deployRecords, siblingState);
        File.WriteAllText(releaseObservations, siblingState);

        var stageJob = service.Claim("stage-host")!;
        Assert.True(service.Report("demo", stageJob.Id, new(stageJob.LeaseToken!, true, "health-ok")));
        Assert.True(service.Decide("demo", _artifact, true, "operator"));
        var production = service.Claim("prod-host")!;
        Assert.True(service.Report("demo", production.Id, new(production.LeaseToken!, true, "health-ok")));
        Assert.True(service.Stop("demo", "production", "operator"));
        var productionStop = service.Claim("prod-host")!;
        Assert.True(productionStop.IsStop);
        Assert.True(service.Report("demo", productionStop.Id,
            new(productionStop.LeaseToken!, true, "stop-ok")));
        // Before the upgrade no environment held a slot.
        quota.SetProjectEnvironment("demo", ProjectEnvironmentService.SlotKey("stage"), false);
        Assert.Equal(0, quota.Snapshot(workspaceId).Usage.HostingSlots);

        // The running stage gets its slot; the recorded stop of production is honored.
        service.ReconcileHostingSlots();
        Assert.Equal(siblingState, File.ReadAllText(deployRecords));
        Assert.Equal(siblingState, File.ReadAllText(releaseObservations));
        Assert.Equal([ProjectEnvironmentService.SlotKey("stage")], quota.ProjectEnvironmentIds("demo"));
        quota.SetLimits(workspaceId, null, new AgentStudio.Quota.QuotaLimits(null, null, 1));
        Assert.Throws<InvalidOperationException>(() => quota.ReserveProjectEnvironment("demo", "website"));

        // A redeploy that reserves the missing slot and fails keeps the live stage deployment's slot.
        quota.SetProjectEnvironment("demo", ProjectEnvironmentService.SlotKey("stage"), false);
        var stage = service.Declarations("demo")!.Single(item => item.Id == "stage");
        Assert.NotNull(service.QueueDeployment("demo", stage, "registry.example/app@sha256:" + new string('b', 64),
            "operator", rollback: false));
        var redeploy = service.Claim("stage-host")!;
        Assert.True(redeploy.ReservedSlot);
        Assert.True(service.Report("demo", redeploy.Id, new(redeploy.LeaseToken!, false, "health-http-failed")));
        Assert.Equal(1, quota.Snapshot(workspaceId).Usage.HostingSlots);
        service.ReconcileHostingSlots();
        Assert.Equal(1, quota.Snapshot(workspaceId).Usage.HostingSlots);

        Assert.True(service.Stop("demo", "stage", "operator"));
        Assert.Equal(1, quota.Snapshot(workspaceId).Usage.HostingSlots);
        var rollback = service.Claim("stage-host")!;
        Assert.True(rollback.IsRollback);
        Assert.True(service.Report("demo", rollback.Id, new(rollback.LeaseToken!, true, "health-ok")));
        var stageStop = service.Claim("stage-host")!;
        Assert.True(stageStop.IsStop);
        Assert.True(service.Report("demo", stageStop.Id, new(stageStop.LeaseToken!, true, "stop-ok")));
        service.ReconcileHostingSlots();
        Assert.Equal(0, quota.Snapshot(workspaceId).Usage.HostingSlots);
    }

    [Theory]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "failed" }, false)]
    [InlineData(new[] { "healthy" }, true)]
    [InlineData(new[] { "healthy", "failed" }, true)]
    [InlineData(new[] { "rolled-back", "failed", "failed" }, true)]
    [InlineData(new[] { "healthy", "stopped" }, false)]
    [InlineData(new[] { "healthy", "stopped", "failed" }, false)]
    [InlineData(new[] { "healthy", "stopped", "healthy" }, true)]
    public void Environment_runs_after_its_latest_successful_deploy_unless_a_stop_follows(string[] statuses,
        bool running)
    {
        var at = _clock.GetUtcNow().UtcDateTime;
        var history = statuses.Select(status => new ProjectEnvironmentService.EnvironmentHistoryRow("stage", at,
                new(at, status, _artifact, null, null)))
            .Append(new("production", at, new(at, "healthy", _artifact, null, null)));

        Assert.Equal(running, ProjectEnvironmentService.IsRunning(history, "stage"));
    }

    private WebApplicationFactory<Program> QuotaFactory() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Test");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "quota-workspace"), ["PublicDemo:Enabled"] = "false",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(_clock);
        });
    });

    private (AgentStudio.Quota.WorkspaceQuotaService Quota, string WorkspaceId) QuotaFor(
        WebApplicationFactory<Program> factory, AgentStudio.Quota.QuotaLimits? limits)
    {
        var services = factory.Services;
        var workspace = services.GetRequiredService<AgentStudio.Registry.WorkspaceRegistry>().EnsureDefaultWorkspace(_clock);
        var storage = Path.Combine(_root, "quota-workspace", "projects", "demo");
        Directory.CreateDirectory(storage);
        services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>()
            .EnsureProjectForStorage(storage, "demo", workspace.Id, _clock);
        var quota = services.GetRequiredService<AgentStudio.Quota.WorkspaceQuotaService>();
        quota.SetLimits(workspace.Id, null, limits);
        return (quota, workspace.Id);
    }

    private bool QueueGateRelease(ProjectEnvironmentService service, string artifact, string commit)
    {
        WriteReleaseEvidence("demo", artifact, commit);
        return service.RegisterGateArtifact("demo", artifact, commit) && service.QueueRelease("demo", artifact, commit);
    }

    private static void WriteDeliveryOff(string repo)
    {
        var directory = Path.Combine(repo, ".agent-studio");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "project.yml"),
            File.ReadAllText(Path.Combine(RepositoryRoot.Find(), ".agent-studio", "project.yml"))
            + "\ndelivery:\n  fullSuite: off\n");
    }

    private void WriteReleaseEvidence(string project, string artifact, string commit)
    {
        var directory = Path.Combine(_root, "release-evidence", commit);
        Directory.CreateDirectory(directory);
        var archive = Encoding.UTF8.GetBytes("gate-built-release-for-" + commit);
        File.WriteAllBytes(Path.Combine(directory, "release.tar.gz"), archive);
        var digest = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant();
        File.WriteAllText(Path.Combine(directory, "release.sha256"), digest + "\n");
        File.WriteAllText(Path.Combine(directory, "full-gate.log"), "PROMOTION_FULL_GATE=passed\n");
        File.WriteAllText(Path.Combine(directory, "promotion-record.json"), JsonSerializer.Serialize(new
        {
            status = "promoted", gate = "passed", gateRunId = "release/test-gate", candidateSha = commit, atomicPush = true,
            releasePackage = new { status = "written", sha256 = digest },
        }));
        File.WriteAllText(Path.Combine(directory, "deploy-artifact.json"), JsonSerializer.Serialize(new
        {
            project, commit, artifact, sourceSha256 = digest,
        }));
    }

    private (ProjectEnvironmentService Environments, IConfiguration Config, HostedVolumeKey Key, string Path) PrepareVolumeBackups()
    {
        var (environments, repo, _) = Build();
        File.WriteAllText(Path.Combine(repo, "docs", "deployments", "environments", "stage.json"),
            JsonSerializer.Serialize(new
            {
                id = "stage", name = "Stage", kind = "stage", targetHostId = "stage-host",
                address = "https://stage.example", template = "container", destination = "8081",
                healthUrl = "https://stage.example/health", approval = "person", secretRefs = Array.Empty<string>(),
                data = new { volumes = new[] { new { name = "uploads", mountPath = "/app/uploads" },
                    new { name = "logs", mountPath = "/app/logs" } } },
            }));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
        }).Build();
        var key = new HostedVolumeKey("demo", "stage", "uploads");
        var path = Path.Combine(_root, "volumes", key.Project, key.Environment, key.Volume);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "data.txt"), "initial");
        var logs = Path.Combine(_root, "volumes", key.Project, key.Environment, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "data.txt"), "other-volume");
        return (environments, config, key, path);
    }

    private sealed class BlockingReadStream : Stream
    {
        private readonly TimeProvider _clock;
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public BlockingReadStream(TimeProvider clock) => _clock = clock;
        public Task Entered => _entered.Task;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, _clock, cancellationToken);
            return 0;
        }
    }

    private sealed class BlockingRestoreEngine : IHostedVolumeBackupEngine
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _never = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task RestoreEntered => _entered.Task;

        public Task<HostedVolumeBackup> BackupAsync(HostedVolumeKey key, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HostedVolumeBackup(Guid.NewGuid().ToString("N"), key, now, "digest", 0));
        }

        public Task RestoreAsync(HostedVolumeBackup backup, CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            return _never.Task.WaitAsync(cancellationToken);
        }

        public Task PruneBackupsAsync(HostedVolumeKey key, IReadOnlySet<string> retainedIds,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FailingPruneEngine(IHostedVolumeBackupEngine inner) : IHostedVolumeBackupEngine
    {
        public bool FailPrune { get; set; }
        public int BackupCount { get; private set; }

        public async Task<HostedVolumeBackup> BackupAsync(HostedVolumeKey key, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            BackupCount++;
            return await inner.BackupAsync(key, now, cancellationToken);
        }

        public Task RestoreAsync(HostedVolumeBackup backup, CancellationToken cancellationToken)
            => inner.RestoreAsync(backup, cancellationToken);

        public Task PruneBackupsAsync(HostedVolumeKey key, IReadOnlySet<string> retainedIds,
            CancellationToken cancellationToken)
            => FailPrune ? Task.FromException(new IOException("Archive cleanup is busy."))
                : inner.PruneBackupsAsync(key, retainedIds, cancellationToken);
    }

    private IConfiguration SecretConfig() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["TaskRepository"] = Path.Combine(_root, "workspace"),
        ["Secrets:KeyFile"] = Path.Combine(_root, "keys", "secrets.kek"),
    }).Build();

    private SecretProvider SecretProvider(IConfiguration config) => new(
        new BuiltInSecretStore(config, new ConfiguredKeyEncryptionKeySource(config, _ => null, _ => { })),
        new SecretAuditLog(config), new SecretValueScrubber(_clock), _clock,
        NullLogger<SecretProvider>.Instance);

    private static TaskScannerService Scanner(IConfiguration config) => new(config,
        NullLogger<TaskScannerService>.Instance,
        new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));

    private static void ChangeProductionDeclaration(string repo, string kind, string name)
    {
        var path = Path.Combine(repo, "docs", "deployments", "environments", "production.json");
        var declaration = JsonNode.Parse(File.ReadAllText(path))!;
        declaration["kind"] = kind;
        declaration["secretRefs"] = JsonSerializer.SerializeToNode(new[] { name });
        File.WriteAllText(path, declaration.ToJsonString());
    }

    private sealed class FailingListingProvider : ISecretProvider
    {
        public Task<SecretListing> ListAsync(SecretScope? scope = null, CancellationToken ct = default)
            => throw new IOException("Injected provider failure.");
        public Task<SecretRecord> PutAsync(SecretScope scope, string name, string value, SecretActor actor,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SecretRecord> RotateAsync(SecretScope scope, string name, string value, SecretActor actor,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SecretRecord> RevokeAsync(SecretScope scope, string name, int? version, SecretActor actor,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(SecretScope scope, string name, SecretActor actor,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task EnsureWritableAsync(SecretScope scope, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<SecretAuditEntry>> ReadAuditAsync(SecretScope? scope, int limit,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ResolvedSecret> GetForPlatformAsync(SecretReference reference, string purpose, CancellationToken ct = default)
            => throw new IOException("Injected provider failure.");

        public Task<ResolvedSecret> GetForWorkloadAsync(SecretReference reference, SecretWorkload workload,
            string purpose, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private (ProjectEnvironmentService Service, string Repo, string Watch) Build(bool timedApproval = false,
        string project = "demo", AgentStudio.Quota.WorkspaceQuotaService? quota = null,
        AgentStudio.Registry.ProjectRegistry? registry = null)
    {
        var repo = Path.Combine(_root, "repo");
        var watch = Path.Combine(_root, "workspace", "projects", project);
        Directory.CreateDirectory(watch);
        // Built once per test process; each test starts from a copy (AGT-3419).
        GitRepositoryTemplate.CopyTo("project-environment:initial:v1", repo, seed =>
        {
            Git(seed, "init", "-b", "develop");
            Git(seed, "config", "user.email", "test@example.com");
            Git(seed, "config", "user.name", "Test User");
            File.WriteAllText(Path.Combine(seed, "initial"), "initial");
            Git(seed, "add", ".");
            Git(seed, "commit", "-m", "initial");
        });
        var declarations = Path.Combine(repo, "docs", "deployments", "environments");
        Directory.CreateDirectory(declarations);
        File.WriteAllText(Path.Combine(declarations, "stage.json"), JsonSerializer.Serialize(new
        {
            id = "stage", name = "Stage", kind = "stage", targetHostId = "stage-host",
            address = "https://stage.example", template = "container", destination = "8081",
            healthUrl = "https://stage.example/health", approval = "person", secretRefs = Array.Empty<string>(),
        }));
        File.WriteAllText(Path.Combine(declarations, "production.json"), JsonSerializer.Serialize(new
        {
            id = "production", name = "Production", kind = "production", targetHostId = "prod-host",
            address = "https://example", template = "container", destination = "8082",
            healthUrl = "https://example/health", approval = timedApproval ? "stage-healthy-10m" : "person",
            secretRefs = new[] { "DATABASE_URL" },
        }));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["Deploy:ReleaseEvidenceRoot"] = Path.Combine(_root, "release-evidence"),
            ["WatchPaths:0:Name"] = project, ["WatchPaths:0:Path"] = watch,
            ["WatchPaths:0:RootPath"] = repo, ["WatchPaths:0:RepositoryPath"] = repo,
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary,
            projectRegistry: registry);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        return (new(config, scanner, git, settings, _clock, quota: quota), repo, watch);
    }

    private string Git(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output;
    }
}
